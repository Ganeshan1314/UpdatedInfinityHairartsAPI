using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Mvc;

namespace InfinityHairartsAPI.Controllers;

/// <summary>
/// Called by the iPhone app itself when a countdown has just started. iOS wakes the app in the
/// background for this, with no signed-in web view, so the phone's secret start token is the proof.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public sealed class LiveActivityController : ControllerBase
{
    private readonly NotificationRepository _repository;

    public LiveActivityController(NotificationRepository repository)
    {
        _repository = repository;
    }

    [HttpPost("update-token")]
    public async Task<IActionResult> SaveUpdateToken(
        [FromBody] LiveActivityTokenRequest request,
        CancellationToken cancellationToken)
    {
        var saved = await _repository.SaveLiveActivityAsync(
            request.StartToken.Trim(),
            request.BookingId,
            request.ActivityToken.Trim(),
            cancellationToken);
        return saved ? Ok(new { item1 = "Success" }) : NotFound();
    }
}
