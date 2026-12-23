using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace InfinityHairartsAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[SessionTimeout]
public class AppoinmentController : ControllerBase
{
	private readonly AppoinmentService _appoinmentService;

	public AppoinmentController(IHttpContextAccessor httpContextAccessor, IConfiguration configuration)
	{
		_appoinmentService = new AppoinmentService(httpContextAccessor, configuration);
	}

	[HttpPost("getSeatTimeAllocation")]
	public ActionResult getSeatTimeAllocation([FromQuery] DateTime? bookingDate = null, [FromQuery] Guid? salonMasterID = null)
	{
		if (bookingDate.HasValue && !CustomerBookingRules.IsAvailableDate(bookingDate.Value, CustomerBookingRules.Today))
		{
			return BadRequest(new
			{
				message = "Please choose an available booking date."
			});
		}
		// The saved draft is independent of the availability queries. Read the
		// customer from the session here, then fetch the draft on its own
		// connection while the availability queries run.
		Guid customerId = _appoinmentService.CustomerID();
		Task<ReservationDraft?> draftTask = Task.Run(() => _appoinmentService.ReservationStore().GetDraft(customerId));
		Tuple<string, List<Dictionary<string, object>>, int, List<Dictionary<string, object>>, List<Dictionary<string, object>>> seatTimeAllocation = _appoinmentService.getSeatTimeAllocation(bookingDate, salonMasterID);
		if (seatTimeAllocation.Item1 != "Success")
		{
			_ = draftTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
			return new JsonResult(seatTimeAllocation);
		}
		try
		{
			return new JsonResult(new
			{
				Item1 = seatTimeAllocation.Item1,
				Item2 = seatTimeAllocation.Item2,
				Item3 = seatTimeAllocation.Item3,
				Item4 = seatTimeAllocation.Item4,
				Item5 = seatTimeAllocation.Item5,
				OccupiedTimesComplete = true,
				Draft = draftTask.GetAwaiter().GetResult()
			});
		}
		catch
		{
			return StatusCode(503, new
			{
				message = "Appointment times could not be confirmed."
			});
		}
	}

	[HttpGet("time-selection")]
	public ActionResult GetTimeSelection()
	{
		try
		{
			return Ok(new
			{
				item1 = "Success",
				Draft = _appoinmentService.ReservationStore().GetDraft(_appoinmentService.CustomerID())
			});
		}
		catch
		{
			return StatusCode(503, new
			{
				message = "Your saved time could not be confirmed."
			});
		}
	}

	[HttpPost("goNextSeatSelection")]
	public ActionResult goNextSeatSelection([FromBody] AppoinmentModal.ReviewTimeSelectionRequest request)
	{
		if (request.TimeAllocationIDs.Any((Guid id) => id == Guid.Empty))
		{
			return BadRequest();
		}
		try
		{
			ReservationReply reservationReply = _appoinmentService.ReservationStore().Review(_appoinmentService.CustomerID(), request);
			return new JsonResult(new
			{
				Item1 = reservationReply.Item1,
				Item2 = reservationReply.Item3,
				Item3 = 1,
				Draft = reservationReply.Draft
			});
		}
		catch
		{
			return StatusCode(503, new
			{
				message = "Your selected time could not be checked."
			});
		}
	}

	[HttpPost("insertupdateSeatBookingDetails")]
	public ActionResult insertupdateSeatBookingDetails([FromBody] AppoinmentModal.insertupdateSeatBookingDetails seatBookingModal)
	{
		if (seatBookingModal.SeatCount < 1 || seatBookingModal.SeatCount > CustomerBookingRules.MaxSeats)
		{
			return BadRequest(new
			{
				message = "Book one or two people at a time."
			});
		}
		if (seatBookingModal.SalonMasterID == Guid.Empty)
		{
			return BadRequest(new
			{
				message = "Select a valid salon."
			});
		}
		if (!CustomerBookingRules.TryReadDate(seatBookingModal.BookingDate, out var date) || !CustomerBookingRules.IsAvailableDate(date, CustomerBookingRules.Today))
		{
			return BadRequest(new
			{
				message = "Please choose an available booking date."
			});
		}
		var result = _appoinmentService.insertupdateSeatBookingDetails(seatBookingModal.SeatCount, date, seatBookingModal.SalonMasterID!.Value);
		if (result.Item1 != "Success") return new JsonResult(result);
		try
		{
			// Return the saved version so the first time selection can proceed
			// directly to the conflict-checked mutation without another times read.
			return new JsonResult(new
			{
				result.Item1, result.Item2, result.Item3, result.Item4,
				Draft = _appoinmentService.ReservationStore().GetDraft(_appoinmentService.CustomerID())
			});
		}
		catch
		{
			return StatusCode(503, new { message = "Your prepared booking could not be confirmed. Please try again." });
		}
	}

	[HttpPost("insertCustomerTimeSelection")]
	public ActionResult insertCustomerTimeSelection([FromBody] AppoinmentModal.insertCustomerTimeSelection TimeAllocationModal)
	{
		Guid timeAllocationID = TimeAllocationModal.TimeAllocationID;
		if (timeAllocationID == Guid.Empty)
		{
			return BadRequest(new
			{
				message = "Select a valid time slot."
			});
		}
		// First time choice: the app has no booking draft yet. Prepare it here, with the same
		// procedure as insertupdateSeatBookingDetails, so one request does both steps.
		var prepareFirst = !TimeAllocationModal.SeatBookingDetailsID.HasValue && !TimeAllocationModal.ExpectedVersion.HasValue;
		if (prepareFirst)
		{
			if (!TimeAllocationModal.SalonMasterID.HasValue || TimeAllocationModal.SalonMasterID == Guid.Empty)
			{
				return BadRequest(new
				{
					message = "Select a valid salon."
				});
			}
			if (!CustomerBookingRules.TryReadDate(TimeAllocationModal.BookingDate, out var bookingDate) || !CustomerBookingRules.IsAvailableDate(bookingDate, CustomerBookingRules.Today))
			{
				return BadRequest(new
				{
					message = "Please choose an available booking date."
				});
			}
			var prepared = _appoinmentService.insertupdateSeatBookingDetails(TimeAllocationModal.SeatCount ?? 1, bookingDate, TimeAllocationModal.SalonMasterID.Value);
			if (prepared.Item1 != "Success")
			{
				return new JsonResult(new ReservationReply(prepared.Item1, timeAllocationID, "", null));
			}
			try
			{
				var draft = _appoinmentService.ReservationStore().GetDraft(_appoinmentService.CustomerID());
				if (draft == null) return StatusCode(503, new { message = "Your prepared booking could not be confirmed. Please try again." });
				TimeAllocationModal.SeatBookingDetailsID = draft.SeatBookingDetailsID;
				TimeAllocationModal.ExpectedVersion = draft.Version;
				TimeAllocationModal.BookingDate = draft.BookingDate;
				TimeAllocationModal.SalonMasterID = draft.SalonMasterID;
			}
			catch
			{
				return StatusCode(503, new { message = "Your prepared booking could not be confirmed. Please try again." });
			}
		}
		else if (!TimeAllocationModal.SeatBookingDetailsID.HasValue || !TimeAllocationModal.ExpectedVersion.HasValue || !CustomerBookingRules.TryReadDate(TimeAllocationModal.BookingDate, out var _))
		{
			return BadRequest(new
			{
				message = "Refresh your booking before changing its time."
			});
		}
		try
		{
			return new JsonResult(_appoinmentService.ReservationStore().Change(_appoinmentService.CustomerID(), TimeAllocationModal, remove: false));
		}
		catch
		{
			return StatusCode(503, new
			{
				message = "Your selected time could not be confirmed. Retry the same request."
			});
		}
	}

	[HttpPost("deleteCustomerTimeSelection")]
	public ActionResult deleteCustomerTimeSelection([FromBody] AppoinmentModal.insertCustomerTimeSelection TimeAllocationModal)
	{
		Guid timeAllocationID = TimeAllocationModal.TimeAllocationID;
		if (timeAllocationID == Guid.Empty)
		{
			return BadRequest(new
			{
				message = "Select a valid time slot."
			});
		}
		if (!TimeAllocationModal.SeatBookingDetailsID.HasValue || !TimeAllocationModal.ExpectedVersion.HasValue || !CustomerBookingRules.TryReadDate(TimeAllocationModal.BookingDate, out var _))
		{
			return BadRequest(new
			{
				message = "Refresh your booking before changing its time."
			});
		}
		try
		{
			return new JsonResult(_appoinmentService.ReservationStore().Change(_appoinmentService.CustomerID(), TimeAllocationModal, remove: true));
		}
		catch
		{
			return StatusCode(503, new
			{
				message = "Your selected time could not be confirmed. Retry the same request."
			});
		}
	}

	// Public service catalog by category: shown before sign-in, no customer session needed.
	[Microsoft.AspNetCore.Authorization.AllowAnonymous]
	[HttpPost("filterHariCutItemGroupMaster")]
	public ActionResult filterHariCutItemGroupMaster([FromBody] AppoinmentModal.HairCutItemGroupMasterModal modal)
	{
		Guid hairCutItemGroupMaster_ID = modal.HairCutItemGroupMaster_ID;
		return new JsonResult(_appoinmentService.filterHariCutItemGroupMaster(hairCutItemGroupMaster_ID));
	}

	[HttpPost("AddtoCartHairCutItem")]
	public ActionResult AddtoCartHairCutItem([FromBody] AppoinmentModal.AddtoCartModal modal)
	{
		Guid hairCut_Item_ID = modal.HairCut_Item_ID;
		if (hairCut_Item_ID == Guid.Empty)
		{
			return BadRequest(new
			{
				message = "Select a valid service."
			});
		}
		return new JsonResult(_appoinmentService.AddtoCartHairCutItem(modal));
	}

	[HttpPost("removeClientSideCartItem")]
	public ActionResult removeClientSideCartItem([FromBody] AppoinmentModal.AddtoCartModal modal)
	{
		if (modal.HairCut_Item_ID == Guid.Empty)
		{
			return BadRequest(new
			{
				message = "Select a valid service."
			});
		}
		return new JsonResult(_appoinmentService.removeClientSideCartItem(modal));
	}

	[HttpPost("checkSeatCountCartItems")]
	public ActionResult checkSeatCountCartItems()
	{
		return new JsonResult(_appoinmentService.checkSeatCountCartItems());
	}

	[HttpPost("getCustomerCart")]
	public ActionResult getCustomerCart()
	{
		return new JsonResult(_appoinmentService.getCustomerCart());
	}

	public sealed record CancelBookingRequest(Guid BookingId);

	// A customer cancels their own upcoming booking; the time is freed and the owner is told.
	[HttpPost("cancelCustomerBooking")]
	public ActionResult cancelCustomerBooking([FromBody] CancelBookingRequest request)
	{
		var status = _appoinmentService.cancelCustomerBooking(request?.BookingId ?? Guid.Empty);
		return new JsonResult(new { status });
	}

	[HttpPost("getCustomerBookingDetails")]
	public ActionResult getCustomerBookingDetails()
	{
		return new JsonResult(_appoinmentService.getCustomerBookingDetails());
	}

	// What this customer gets from the first-booking offer. With review=true it prices the booking
	// waiting for confirmation; otherwise it answers for the chosen salon, or in general.
	[HttpGet("firstBookingOffer")]
	public ActionResult FirstBookingOffer([FromQuery] Guid? salonMasterID = null, [FromQuery] bool review = false)
	{
		var quote = _appoinmentService.getFirstBookingOffer(salonMasterID, review);
		return quote is null
			? Unauthorized(new { item1 = "Session Expired" })
			: new JsonResult(new { item1 = "Success", item2 = quote });
	}

	[HttpGet("firstBookingOfferBookings")]
	public ActionResult FirstBookingOfferBookings()
	{
		var offers = _appoinmentService.getFirstBookingOfferBookings();
		return offers is null
			? Unauthorized(new { item1 = "Session Expired" })
			: new JsonResult(new { item1 = "Success", item2 = offers });
	}

	[HttpPost("SendOTPCustomer")]
	public ActionResult SendOTPCustomer([FromBody] AppoinmentModal.ReviewTimeSelectionRequest request)
	{
		if (request.TimeAllocationIDs.Any((Guid id) => id == Guid.Empty))
		{
			return BadRequest();
		}
		return new JsonResult(_appoinmentService.clientSideCheckoutCartItem(request));
	}
}
