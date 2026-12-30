using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace InfinityHairartsAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[SessionTimeout]
public sealed class NotificationsController : ControllerBase
{
    private readonly NotificationRepository _repository;

    public NotificationsController(NotificationRepository repository)
    {
        _repository = repository;
    }

    [HttpPost("register-device")]
    public async Task<IActionResult> RegisterDevice(
        [FromBody] RegisterDeviceRequest request,
        CancellationToken cancellationToken,
        [FromServices] CustomerSessionRegistry registry,
        [FromServices] ILogger<NotificationsController> logger)
    {
        var customerIdValue = HttpContext.Session.GetString("CustomerID");
        // Another device's session must not register a token for a deleted account.
        if (!Guid.TryParse(customerIdValue, out var customerId) || registry.IsDeleted(customerId))
        {
            return Unauthorized(new { item1 = "Session Expired" });
        }

        await _repository.RegisterDeviceAsync(
            customerId,
            request.Token.Trim(),
            request.Platform.Trim().ToLowerInvariant(),
            cancellationToken);

        if (request.LiveActivityToken is { } startToken)
        {
            try
            {
                await _repository.SetLiveActivityStartTokenAsync(
                    customerId,
                    request.Token.Trim(),
                    string.IsNullOrWhiteSpace(startToken) ? null : startToken.Trim(),
                    cancellationToken);
            }
            catch (SqlException exception)
            {
                // The phone is registered for reminders either way.
                logger.LogWarning(exception, "The iPhone countdown token was not saved. Has ReminderLiveActivity.sql been run?");
            }
        }

        return Ok(new { item1 = "Success" });
    }
}
