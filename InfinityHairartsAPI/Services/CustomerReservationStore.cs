using System;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using Dapper;
using InfinityHairartsAPI.Modals;
using Microsoft.Extensions.Configuration;

namespace InfinityHairartsAPI.Services;

public sealed class CustomerReservationStore(IConfiguration configuration)
{
	private sealed class Booking
	{
		public Guid SeatBookingDetailsID { get; set; }

		public DateTime BookingDate { get; set; }

		public Guid? SalonMasterID { get; set; }

		public int SeatCount { get; set; }

		public long ReservationVersion { get; set; }

		public bool Confirmed { get; set; }
	}

	private const string LockResource = "Salonexa.TimeReservations.v1";

	private SqlConnection Open()
	{
		SqlConnection sqlConnection = new SqlConnection(configuration.GetConnectionString("dbconnection"));
		sqlConnection.Open();
		sqlConnection.Execute("SET XACT_ABORT ON");
		return sqlConnection;
	}

	private static void Lock(SqlConnection db, SqlTransaction tx, bool write)
	{
		int num = db.ExecuteScalar<int>("DECLARE @result int;\nEXEC @result=sys.sp_getapplock @Resource=@resource, @LockMode=@mode,\n    @LockOwner='Transaction', @LockTimeout=5000;\nSELECT @result;", new
		{
			resource = "Salonexa.TimeReservations.v1",
			mode = (write ? "Exclusive" : "Shared")
		}, tx);
		if (num < 0)
		{
			throw new InvalidOperationException("Reservation lock unavailable.");
		}
	}

	private static Booking? ReadBooking(SqlConnection db, SqlTransaction tx, Guid customer)
	{
		return db.QueryFirstOrDefault<Booking>("SELECT TOP(1) s.SeatBookingDetailsID,s.BookingDate,s.SalonMasterID,s.SeatCount,s.ReservationVersion,\n    CONVERT(bit,CASE WHEN s.BookingStatusMasterID=2 OR EXISTS\n        (SELECT 1 FROM dbo.HairCut_Item_Bill_Master b WHERE b.SeatBookingDetailsID=s.SeatBookingDetailsID\n         AND ISNULL(b.IsDeleted,0)=0) THEN 1 ELSE 0 END) Confirmed\nFROM dbo.SeatBookingDetails s WITH(HOLDLOCK)\nWHERE s.CustomerID=@customer ORDER BY s.CreatedOn DESC,s.SeatBookingDetailsID;", new { customer }, tx);
	}

	private static ReservationDraft? ReadDraft(SqlConnection db, SqlTransaction tx, Guid customer)
	{
		Booking booking = ReadBooking(db, tx, customer);
		if (booking == null)
		{
			return null;
		}
		ReservedTime[] selections = db.Query<ReservedTime>("SELECT c.TimeAllocationID Id,CONVERT(varchar(8),t.FullTiming,108) Time\nFROM dbo.CustomerTimeSelection c JOIN dbo.TimeAllocation t ON t.TimeAllocationID=c.TimeAllocationID\nWHERE c.CustomerID=@customer AND c.SeatBookingDetailsID=@id\n  AND (@confirmed=1 OR c.CreatedOn>=DATEADD(MINUTE,-10,GETDATE()))\nORDER BY t.FullTiming,c.TimeAllocationID;", new
		{
			customer = customer,
			id = booking.SeatBookingDetailsID,
			confirmed = booking.Confirmed
		}, tx).ToArray();
		return new ReservationDraft(booking.SeatBookingDetailsID, booking.BookingDate.ToString("yyyy-MM-dd"), booking.SalonMasterID, booking.ReservationVersion, booking.Confirmed, selections);
	}

	public ReservationDraft? GetDraft(Guid customer)
	{
		using SqlConnection sqlConnection = Open();
		using SqlTransaction sqlTransaction = sqlConnection.BeginTransaction(IsolationLevel.Serializable);
		Lock(sqlConnection, sqlTransaction, write: false);
		ReservationDraft result = ReadDraft(sqlConnection, sqlTransaction, customer);
		sqlTransaction.Commit();
		return result;
	}

	// The salon's times for the draft's own date (a date can have its own times); an unreadable date is not allowed.
	private static bool TimeAllowed(SqlConnection db, SqlTransaction tx, ReservationDraft draft, Guid slot) =>
		CustomerBookingRules.TryReadDate(draft.BookingDate, out var day) && SalonTimingAvailability.IsTimeAllowed(db, tx, draft.SalonMasterID, slot, day);

	// A time chosen just before it began must not be confirmed afterwards.
	private static bool HasStarted(SqlConnection db, SqlTransaction tx, ReservationDraft draft, Guid slot)
	{
		var now = CustomerBookingRules.Now;
		if (!CustomerBookingRules.TryReadDate(draft.BookingDate, out var day) || day > now.Date) return false;
		if (day < now.Date) return true;
		var value = db.ExecuteScalar<object>("SELECT FullTiming FROM dbo.TimeAllocation WHERE TimeAllocationID=@slot", new { slot }, tx);
		return CustomerBookingRules.TryReadSlotTime(value, out var startsAt) && CustomerBookingRules.HasPassed(startsAt, now.TimeOfDay);
	}

	// A booked or held time belongs to its salon. A booking with no salon recorded could be at any of
	// them, so it counts everywhere, and nobody can have two confirmed appointments at the same time.
	private static bool Conflicts(SqlConnection db, SqlTransaction tx, ReservationDraft draft, Guid customer, Guid slot)
	{
		return db.ExecuteScalar<int>("""
			SELECT COUNT(*) FROM dbo.CustomerTimeSelection c
			JOIN dbo.SeatBookingDetails s ON s.SeatBookingDetailsID=c.SeatBookingDetailsID
			CROSS APPLY (SELECT CASE WHEN s.BookingStatusMasterID=2 OR EXISTS
			    (SELECT 1 FROM dbo.HairCut_Item_Bill_Master b WHERE b.SeatBookingDetailsID=s.SeatBookingDetailsID
			     AND ISNULL(b.IsDeleted,0)=0) THEN 1 ELSE 0 END AS Confirmed) booking
			WHERE c.TimeAllocationID=@slot AND s.BookingDate=@date AND s.SeatBookingDetailsID<>@id
			  AND (booking.Confirmed=1 OR c.CreatedOn>=DATEADD(MINUTE,-10,GETDATE()))
			  AND (s.SalonMasterID=@salon OR s.SalonMasterID IS NULL OR @salon IS NULL
			       OR (s.CustomerID=@customer AND booking.Confirmed=1));
			""", new
		{
			slot,
			date = draft.BookingDate,
			id = draft.SeatBookingDetailsID,
			salon = draft.SalonMasterID,
			customer
		}, tx) > 0;
	}

	public ReservationReply Change(Guid customer, AppoinmentModal.insertCustomerTimeSelection request, bool remove)
	{
		SqlConnection db = Open();
		SqlTransaction tx;
		try
		{
			tx = db.BeginTransaction(IsolationLevel.Serializable);
			try
			{
				Lock(db, tx, write: true);
				ReservationDraft reservationDraft = ReadDraft(db, tx, customer);
				if ((object)reservationDraft == null)
				{
					return Finish("Booking Required");
				}
				if (request.SeatBookingDetailsID.HasValue)
				{
					Guid? seatBookingDetailsID = request.SeatBookingDetailsID;
					Guid seatBookingDetailsID2 = reservationDraft.SeatBookingDetailsID;
					if (!seatBookingDetailsID.HasValue || seatBookingDetailsID.GetValueOrDefault() != seatBookingDetailsID2 || request.BookingDate != reservationDraft.BookingDate || request.SalonMasterID != reservationDraft.SalonMasterID)
					{
						return Finish("Selection Changed");
					}
				}
				if (reservationDraft.Confirmed)
				{
					return Finish("Booking Confirmed");
				}
				if (!remove && CustomerBookingRules.TryReadDate(reservationDraft.BookingDate, out _) && !TimeAllowed(db, tx, reservationDraft, request.TimeAllocationID))
					return Finish("Invalid Time");
				if (request.ExpectedVersion.HasValue && request.ExpectedVersion != reservationDraft.Version)
				{
					bool flag = (remove ? reservationDraft.Selections.All((ReservedTime s) => s.Id != request.TimeAllocationID) : (reservationDraft.Selections.Count == 1 && reservationDraft.Selections[0].Id == request.TimeAllocationID));
					return Finish(flag ? "Success" : "Selection Changed");
				}
				if (!CustomerBookingRules.TryReadDate(reservationDraft.BookingDate, out var date) || !CustomerBookingRules.IsAvailableDate(date, CustomerBookingRules.Today))
				{
					return Finish("Invalid Date");
				}
				Booking booking = ReadBooking(db, tx, customer);
				if (booking.SeatCount < 1 || booking.SeatCount > CustomerBookingRules.MaxSeats)
				{
					return Finish("Invalid Seat Count");
				}
				db.Execute("UPDATE dbo.SeatBookingDetails SET ReservationVersion=ReservationVersion+1 WHERE SeatBookingDetailsID=@id", new
				{
					id = reservationDraft.SeatBookingDetailsID
				}, tx);
				if (!remove)
				{
					var slotTime = db.ExecuteScalar<object>("SELECT FullTiming FROM dbo.TimeAllocation WHERE TimeAllocationID=@id AND ISNULL(IsDeleted,0)=0 AND BookingAvailableStatus=1", new
					{
						id = request.TimeAllocationID
					}, tx);
					var now = CustomerBookingRules.Now;
					if (!CustomerBookingRules.TryReadSlotTime(slotTime, out var startsAt)
						|| (date.Date == now.Date && CustomerBookingRules.HasPassed(startsAt, now.TimeOfDay)))
					{
						return Finish("Invalid Time");
					}
					if (Conflicts(db, tx, reservationDraft, customer, request.TimeAllocationID))
					{
						return Finish("Booked");
					}
				}
				db.Execute("DELETE dbo.CustomerTimeSelection WHERE CustomerID=@customer AND SeatBookingDetailsID=@id\n  AND (@remove=0 OR TimeAllocationID=@slot);", new
				{
					customer = customer,
					id = reservationDraft.SeatBookingDetailsID,
					remove = remove,
					slot = request.TimeAllocationID
				}, tx);
				if (!remove)
				{
					SqlConnection cnn = db;
					var param = new
					{
						TimeSelectionID = Guid.NewGuid(),
						SeatBookingDetailsID = reservationDraft.SeatBookingDetailsID,
						CustomerID = customer,
						TimeAllocationID = request.TimeAllocationID
					};
					SqlTransaction transaction = tx;
					CommandType? commandType = CommandType.StoredProcedure;
					cnn.Execute("dbo.insertCustomerTimeSelection", param, transaction, null, commandType);
				}
				return Finish("Success", (!remove && reservationDraft.Selections.Count > 0) ? "Replace" : "");
			}
			finally
			{
				if (tx != null)
				{
					((IDisposable)tx).Dispose();
				}
			}
		}
		finally
		{
			if (db != null)
			{
				((IDisposable)db).Dispose();
			}
		}
		ReservationReply Finish(string message, string kind = "")
		{
			ReservationReply result = new ReservationReply(message, request.TimeAllocationID, kind, ReadDraft(db, tx, customer));
			tx.Commit();
			return result;
		}
	}

	private static bool Matches(ReservationDraft? draft, AppoinmentModal.ReviewTimeSelectionRequest request, bool ignoreVersion = false)
	{
		if ((object)draft != null && draft.SeatBookingDetailsID == request.SeatBookingDetailsID && draft.BookingDate == request.BookingDate && (ignoreVersion || draft.Version == request.Version))
		{
			Guid[] timeAllocationIDs = request.TimeAllocationIDs;
			if (timeAllocationIDs != null && timeAllocationIDs.Length == 1 && draft.Selections.Count == 1)
			{
				return draft.Selections[0].Id == request.TimeAllocationIDs[0];
			}
		}
		return false;
	}

	public ReservationReply Review(Guid customer, AppoinmentModal.ReviewTimeSelectionRequest request)
	{
		using SqlConnection sqlConnection = Open();
		using SqlTransaction sqlTransaction = sqlConnection.BeginTransaction(IsolationLevel.Serializable);
		Lock(sqlConnection, sqlTransaction, write: false);
		ReservationDraft reservationDraft = ReadDraft(sqlConnection, sqlTransaction, customer);
		string text = ((Matches(reservationDraft, request) && !reservationDraft.Confirmed) ? "Success" : "Selection Changed");
		if (text == "Success" && !TimeAllowed(sqlConnection, sqlTransaction, reservationDraft, reservationDraft.Selections[0].Id)) text = "Time Slot Unavailable";
		sqlTransaction.Commit();
		return new ReservationReply(text, Guid.Empty, (text == "Success") ? "Completed" : "", reservationDraft);
	}

	public IReadOnlyList<CustomerBookingOffer> BookingOffersFor(Guid customer)
	{
		using SqlConnection db = Open();
		return BookingOffers.ForCustomer(db, customer);
	}

	// The price of the services about to be confirmed, from the saved lines (not from the phone).
	private static decimal BillAmount(SqlConnection db, SqlTransaction tx, Guid customer, Guid bill) =>
		db.ExecuteScalar<decimal>("SELECT CAST(ISNULL(SUM(HairCut_Item_Total),0) AS decimal(10,2)) FROM dbo.HairCut_Item_Customer_Bill_Primary\nWHERE UniqueBillID=@bill AND Created_By=@customer;", new { bill, customer }, tx);

	/// <summary>
	/// What the offer would be right now. With <paramref name="forCurrentBooking"/> it prices the booking
	/// waiting for confirmation; otherwise it answers for the chosen salon, or for the customer in general.
	/// </summary>
	public BookingOfferQuote QuoteOffer(Guid customer, Guid bill, Guid? salon, bool forCurrentBooking, string? deviceId = null)
	{
		using SqlConnection db = Open();
		var secret = configuration[BookingOffers.NumberKeySetting];
		if (!BookingOffers.IsInstalled(db))
		{
			return BookingOfferQuote.Unavailable;
		}
		if (!forCurrentBooking)
		{
			return BookingOffers.Quote(db, null, secret, customer, salon, null, null, deviceId).Quote;
		}
		using SqlTransaction tx = db.BeginTransaction(IsolationLevel.ReadCommitted);
		ReservationDraft? draft = ReadDraft(db, tx, customer);
		if (draft is null || draft.Confirmed || draft.SalonMasterID is null)
		{
			return BookingOfferQuote.Unavailable;
		}
		if (bill == Guid.Empty)
		{
			bill = db.QueryFirstOrDefault<Guid>("SELECT TOP(1) UniqueBillID FROM dbo.HairCut_Item_Bill_Master_Primary\nWHERE CreatedBy=@customer AND SeatBookingDetailsID=@id ORDER BY CreatedDate DESC;", new
			{
				customer = customer,
				id = draft.SeatBookingDetailsID
			}, tx);
		}
		BookingOfferQuote quote = BookingOffers.Quote(db, tx, secret, customer, draft.SalonMasterID, draft.BookingDate,
			BillAmount(db, tx, customer, bill), deviceId).Quote;
		tx.Commit();
		return quote;
	}

	public ReservationReply Checkout(Guid customer, Guid bill, AppoinmentModal.ReviewTimeSelectionRequest? request,
		string? deviceId = null)
	{
		SqlConnection db = Open();
		SqlTransaction tx;
		try
		{
			tx = db.BeginTransaction(IsolationLevel.Serializable);
			try
			{
				Lock(db, tx, write: true);
				ReservationDraft reservationDraft = ReadDraft(db, tx, customer);
				if ((object)reservationDraft == null)
				{
					return Finish("Booking Required");
				}
				if (bill == Guid.Empty)
				{
					bill = db.QueryFirstOrDefault<Guid>("SELECT TOP(1) UniqueBillID FROM dbo.HairCut_Item_Bill_Master_Primary\nWHERE CreatedBy=@customer AND SeatBookingDetailsID=@id ORDER BY CreatedDate DESC;", new
					{
						customer = customer,
						id = reservationDraft.SeatBookingDetailsID
					}, tx);
				}
				if (reservationDraft.Confirmed)
				{
					return Finish((db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Bill_Master WHERE UniqueBillID=@bill AND CreatedBy=@customer AND SeatBookingDetailsID=@id AND ISNULL(IsDeleted,0)=0", new
					{
						bill = bill,
						customer = customer,
						id = reservationDraft.SeatBookingDetailsID
					}, tx) > 0 && (request == null || Matches(reservationDraft, request, ignoreVersion: true))) ? "Success" : "Selection Changed");
				}
				if (request != null && !Matches(reservationDraft, request))
				{
					return Finish("Selection Changed");
				}
				if (reservationDraft.Selections.Count != 1
					|| !TimeAllowed(db, tx, reservationDraft, reservationDraft.Selections[0].Id)
					|| HasStarted(db, tx, reservationDraft, reservationDraft.Selections[0].Id)
					|| Conflicts(db, tx, reservationDraft, customer, reservationDraft.Selections[0].Id))
				{
					return Finish("Time Slot Unavailable");
				}
				if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Bill_Master_Primary b\nWHERE b.UniqueBillID=@bill AND b.CreatedBy=@customer AND b.SeatBookingDetailsID=@id\n  AND EXISTS(SELECT 1 FROM dbo.HairCut_Item_Customer_Bill_Primary i WHERE i.UniqueBillID=b.UniqueBillID AND i.Created_By=@customer);", new
				{
					bill = bill,
					customer = customer,
					id = reservationDraft.SeatBookingDetailsID
				}, tx) != 1)
				{
					return Finish("Cart Empty");
				}
				// A booking for two people needs a service for each of them.
				int seats = ReadBooking(db, tx, customer).SeatCount;
				if (seats > 1
					&& db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary WHERE UniqueBillID=@bill AND Created_By=@customer;", new { bill, customer }, tx) != seats)
				{
					return Finish("Cart Incomplete");
				}
				// A salon whose owner has asked to delete the account takes no new bookings.
				if (SalonServiceRules.IsClosing(db, tx, reservationDraft.SalonMasterID))
				{
					return Finish(SalonServiceRules.ServiceUnavailable);
				}
				// Every service must still be offered by the salon being booked.
				if (SalonServiceRules.IsInstalled(db, tx)
					&& SalonServiceRules.HasUnavailableService(db, tx, bill, customer, reservationDraft.SalonMasterID))
				{
					return Finish(SalonServiceRules.ServiceUnavailable);
				}
				// First-booking offer: only for an app that showed one. It is checked before anything is
				// written, under the same exclusive lock as the confirmation, so two bookings cannot both
				// take the last of the budget. If it no longer matches, nothing is confirmed.
				decimal offerAmount = 0;
				BookingOfferQuote? offer = null;
				byte[]? offerKey = null;
				if (request?.OfferDiscount is decimal shownDiscount)
				{
					offerAmount = BillAmount(db, tx, customer, bill);
					(offer, offerKey) = BookingOffers.Quote(db, tx, configuration[BookingOffers.NumberKeySetting], customer,
						reservationDraft.SalonMasterID, reservationDraft.BookingDate, offerAmount, deviceId);
					if (reservationDraft.SalonMasterID is null || !offer.IsAvailable || offer.Discount != shownDiscount)
					{
						return Finish("Offer Changed");
					}
				}
				SqlConnection cnn = db;
				var param = new
				{
					UniqueBillID = bill
				};
				SqlTransaction transaction = tx;
				CommandType? commandType = CommandType.StoredProcedure;
				cnn.Execute("dbo.SelectInsertPrimaryToConstant", param, transaction, null, commandType);
				SqlConnection cnn2 = db;
				var param2 = new
				{
					SeatBookingDetailsID = reservationDraft.SeatBookingDetailsID,
					CustomerID = customer,
					BookingStatusMasterID = 2
				};
				SqlTransaction transaction2 = tx;
				commandType = CommandType.StoredProcedure;
				cnn2.Execute("dbo.updateBookingStatus", param2, transaction2, null, commandType);
				if (offer is not null)
				{
					// Saved with the confirmation: both are kept, or neither.
					db.Execute("INSERT dbo.BookingOffer(SeatBookingDetailsID,CustomerID,CustomerKey,SalonMasterID,BookingDate,OriginalAmount,DiscountAmount)\nVALUES(@id,@customer,@key,@salon,@date,@amount,@discount);", new
					{
						id = reservationDraft.SeatBookingDetailsID,
						customer = customer,
						key = offerKey,
						salon = reservationDraft.SalonMasterID,
						date = reservationDraft.BookingDate,
						amount = offerAmount,
						discount = offer.Discount
					}, tx);
				}
				// A booking at the normal price counts too: after the visit, this phone has had its first booking.
				if (BookingOffers.DeviceKey(configuration[BookingOffers.NumberKeySetting], deviceId) is { } deviceKey
					&& BookingOffers.IsDeviceRuleInstalled(db, tx))
				{
					BookingOffers.RememberDevice(db, tx, deviceKey, customer);
				}
				// Preserve this project's cart cleanup, within the confirmation transaction.
				db.Execute("dbo.deleteClientSideCartItemsByBill", new
				{
					UniqueBillID = bill,
					CustomerID = customer
				}, tx, commandType: CommandType.StoredProcedure);
				return Finish("Success");
			}
			finally
			{
				if (tx != null)
				{
					((IDisposable)tx).Dispose();
				}
			}
		}
		finally
		{
			if (db != null)
			{
				((IDisposable)db).Dispose();
			}
		}
		ReservationReply Finish(string message)
		{
			ReservationReply result = new ReservationReply(message, Guid.Empty, "", ReadDraft(db, tx, customer));
			tx.Commit();
			return result;
		}
	}
}
