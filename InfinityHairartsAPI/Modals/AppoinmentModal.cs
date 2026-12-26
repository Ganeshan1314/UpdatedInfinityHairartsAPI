using System;
using System.ComponentModel.DataAnnotations;

namespace InfinityHairartsAPI.Modals;

public class AppoinmentModal
{
	public class insertupdateSeatBookingDetails
	{
		[Range(1, 2, ErrorMessage = "Book one or two people at a time.")]
		public int SeatCount { get; set; }

		[Required]
		[StringLength(10)]
		public string BookingDate { get; set; } = string.Empty;

		[Required]
		[NonEmptyGuid]
		public Guid? SalonMasterID { get; set; }
	}

	public class insertCustomerTimeSelection
	{
		[NonEmptyGuid]
		public Guid TimeAllocationID { get; set; }

		[NonEmptyGuid]
		public Guid? SeatBookingDetailsID { get; set; }

		[Range(0.0, 9.223372036854776E+18)]
		public long? ExpectedVersion { get; set; }

		[StringLength(10)]
		public string? BookingDate { get; set; }

		[NonEmptyGuid]
		public Guid? SalonMasterID { get; set; }

		// Only read on a first choice (no booking yet): how many people the booking is for. Older apps omit it (one).
		[Range(1, 2)]
		public int? SeatCount { get; set; }
	}

	public class ReviewTimeSelectionRequest
	{
		[NonEmptyGuid]
		public Guid SeatBookingDetailsID { get; set; }

		[Required]
		[Range(0.0, 9.223372036854776E+18)]
		public long? Version { get; set; }

		[Required]
		[RegularExpression("^[0-9]{4}-[0-9]{2}-[0-9]{2}$")]
		public string BookingDate { get; set; } = string.Empty;

		[Required]
		[MinLength(1)]
		[MaxLength(1)]
		public Guid[] TimeAllocationIDs { get; set; } = Array.Empty<Guid>();

		/// <summary>
		/// The first-booking discount the app showed the customer. Older apps do not send it and
		/// book at the normal price.
		/// </summary>
		[Range(typeof(decimal), "0.01", "100000")]
		public decimal? OfferDiscount { get; set; }
	}

	public class HairCutItemGroupMasterModal
	{
		public Guid HairCutItemGroupMaster_ID { get; set; }
	}

	public class AddtoCartModal
	{
		[NonEmptyGuid]
		public Guid HairCut_Item_ID { get; set; }

		[Range(0, 2)]
		public int seatCount { get; set; }
	}
}
