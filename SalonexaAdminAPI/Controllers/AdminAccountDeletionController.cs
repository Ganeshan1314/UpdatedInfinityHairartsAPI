using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SalonexaAdminAPI.Services;

namespace SalonexaAdminAPI.Controllers;

/// <summary>
/// A signed-in owner's own account deletion. The route stays under <c>api/Admin</c>, where the
/// owner session is restored and checked, and the identity never comes from the request.
/// </summary>
[ApiController]
[Route("api/Admin/account-deletion")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AdminAccountDeletionController(SalonOwnerAccountDeletion deletions,
    ILogger<AdminAccountDeletionController> logger) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> Status(CancellationToken cancellationToken) =>
        ForOwnAccount(id => deletions.GetAsync(id, cancellationToken),
            due => Ok(new { deleteAfterUtc = due }));

    [HttpPost]
    public Task<IActionResult> RequestDeletion(CancellationToken cancellationToken) =>
        FromApplication(id => deletions.RequestAsync(id, cancellationToken),
            due => due.HasValue
                ? Ok(new { deleteAfterUtc = due })
                : StatusCode(503, new { message = "Your request could not be saved. Please try again." }));

    [HttpPost("cancel")]
    public Task<IActionResult> Cancel(CancellationToken cancellationToken) =>
        FromApplication(id => deletions.CancelAsync(id, cancellationToken),
            due => due.HasValue
                ? Conflict(new { message = "The waiting period has ended, so deletion can no longer be cancelled." })
                : Ok(new { deleteAfterUtc = (DateTime?)null }));

    // Another website cannot add this header, so it cannot change the account with the owner's cookie.
    private Task<IActionResult> FromApplication(Func<Guid, Task<DateTime?>> step, Func<DateTime?, IActionResult> respond) =>
        Request.Headers["X-Salonexa-Request"] != "1"
            ? Task.FromResult<IActionResult>(BadRequest(new { message = "Use the Salonexa Admin app to change your account." }))
            : ForOwnAccount(step, respond);

    private async Task<IActionResult> ForOwnAccount(Func<Guid, Task<DateTime?>> step, Func<DateTime?, IActionResult> respond)
    {
        if (!Guid.TryParse(HttpContext.Session.GetString("SalonOwnerID"), out var ownerId))
            return Unauthorized(new { message = "The salon-owner session has expired." });
        try
        {
            return respond(await step(ownerId));
        }
        catch (SqlException ex)
        {
            logger.LogError("Salon-owner account deletion request failed: SqlErrorNumber={SqlErrorNumber}", ex.Number);
            return StatusCode(503, new { message = "Account deletion is not available right now. Please try again later." });
        }
    }
}
