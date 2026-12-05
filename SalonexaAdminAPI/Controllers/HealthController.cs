using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace SalonexaAdminAPI.Controllers;

/// <summary>For an uptime monitor and for checking a publish. See docs/monitoring.md.</summary>
[ApiController, AllowAnonymous, Route("api/health")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HealthController : ControllerBase
{
    // A changing instance id or a small uptime between calls shows the process restarting.
    private static readonly string InstanceId = Guid.NewGuid().ToString("N")[..8];
    private static readonly DateTime StartedAtUtc = DateTime.UtcNow;

    // Many monitors ask with HEAD.
    [HttpGet, HttpHead]
    public IActionResult Get() => Ok(new
    {
        status = "ok",
        instance = InstanceId,
        uptimeSeconds = (int)(DateTime.UtcNow - StartedAtUtc).TotalSeconds,
        // The caller's own address as the sign-in limits see it; used to check the Cloudflare handling.
        clientAddress = HttpContext.Connection.RemoteIpAddress?.ToString()
    });
}
