using InfinityHairartsAPI.Services;
using InfinityHairartsAPI.Modals;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using static InfinityHairartsAPI.Modals.LoginModal;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace InfinityHairartsAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class LoginController : ControllerBase
    {
        private readonly LoginService _loginservice;
        private readonly ILogger<LoginController> _logger;

        public LoginController(LoginService loginservice, ILogger<LoginController>? logger = null)
        {
            _loginservice = loginservice;
            _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LoginController>.Instance;
        }

        [HttpPost("insertUserRegistration")]
        public ActionResult InsertUserRegistration()
        {
            return Ok("");
        }

        [HttpPost("CheckUserLogin")]
        [EnableRateLimiting(RequestLimits.CustomerSignIn)]
        public ActionResult CheckUserLogin(string MobileNo)
        {
            return Ok(_loginservice.CheckUserLogin(MobileNo));
        }

        [HttpPost("checkCustomerMobileNumberExist")]
        public ActionResult CheckCustomerMobileNumberExist([FromBody] getaddressModal modal)
        {
            return Ok(_loginservice.checkCustomerMobileNumberExist(modal));
        }

	[HttpPost("customerLoginButtomClick")]
	[EnableRateLimiting(RequestLimits.CustomerSignIn)]
	public async Task<IActionResult> CustomerLoginButtomClick([FromBody] LoginModal.CustomerLoginRequest modal, [FromServices] CustomerSessionRegistry registry, CancellationToken token)
	{
		string text = modal.MobileNo?.Trim() ?? "";
		if (!CustomerMobileNumber.IsValid(text))
		{
			return BadRequest(new
			{
				message = "Enter a valid mobile number."
			});
		}
		var clock = Stopwatch.StartNew();
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(8));
		var sessionLoaded = false;
		var authenticated = false;
		var outcome = "failed";
		try
		{
			await HttpContext.Session.LoadAsync(deadline.Token);
			sessionLoaded = true;
			registry.Revoke(HttpContext.Session);
			CustomerSession.Clear(HttpContext.Session);
			Tuple<string, List<Dictionary<string, object>>> result = await _loginservice.CustomerLoginAsync(new LoginModal.CustomerLoginRequest
			{
				MobileNo = text,
				Address = modal.Address?.Trim(),
				RestoreOnly = modal.RestoreOnly
			}, deadline.Token);
			if (result.Item1 == "Account Not Found")
			{
				outcome = "no-account";
				return Ok(new { item1 = result.Item1 });
			}
			if (result.Item1 != "Success" || !Guid.TryParse(base.HttpContext.Session.GetString("CustomerID"), out var result2) || result2 == Guid.Empty)
			{
				CustomerSession.Clear(base.HttpContext.Session);
				return StatusCode(503, new
				{
					message = "Sign-in is temporarily unavailable."
				});
			}
			base.HttpContext.Session.SetString("CustomerAuthToken", registry.Create(result2));
			await base.HttpContext.Session.CommitAsync(deadline.Token);
			deadline.Token.ThrowIfCancellationRequested();
			authenticated = true;
			outcome = "success";
			return Ok(result);
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
			outcome = "timeout";
			return StatusCode(503, new { message = "Sign-in is taking too long. Please try again." });
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			outcome = ex is SqlException { Number: -2 } ? "sql-timeout" : "failed";
			_logger.LogWarning("Customer login failed: ErrorType={ErrorType} SqlErrorNumber={SqlErrorNumber} TraceId={TraceId}",
				ex.GetType().Name, (ex as SqlException)?.Number, HttpContext.TraceIdentifier);
			return StatusCode(503, new
			{
				message = "Sign-in is temporarily unavailable."
			});
		}
		finally
		{
			if (sessionLoaded && !authenticated)
			{
				registry.Revoke(HttpContext.Session);
				CustomerSession.Clear(HttpContext.Session);
			}
			var elapsedMs = clock.Elapsed.TotalMilliseconds;
			Response.Headers["Server-Timing"] = "customer-login;dur=" + elapsedMs.ToString("F1", CultureInfo.InvariantCulture);
			_logger.LogInformation("Customer login API timing: Outcome={Outcome} TotalMs={TotalMs:F1} TraceId={TraceId}",
				outcome, elapsedMs, HttpContext.TraceIdentifier);
		}
	}

        [HttpPost("uploadCustomerImage")]
        [SessionTimeout]
        public async Task<ActionResult> UploadCustomerImage(IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest("No file uploaded");
            }

            var result = await _loginservice.uploadCustomerImage(file);
            return Ok(new { fileName = result });
        }

        [HttpPost("updateCustomerRegistration")]
        [SessionTimeout]
        public ActionResult UpdateCustomerRegistration([FromBody] UpdateCustomerProfileRequest modal)
        {
            if (!CustomerEmailAddress.IsValid(modal.EmailAddress))
            {
                return BadRequest(new { message = "Enter a valid Gmail address ending in @gmail.com." });
            }
            return Ok(_loginservice.updateCustomerRegistration(modal));
        }

	// Customers manage only their own deletion request: the identity comes from the
	// session, never from the request. CustomerApiSessionMiddleware requires a live one.
	// Nothing is erased here; CustomerAccountDeletionWorker does that when it is due.
	[HttpGet("accountDeletion")]
	[SessionTimeout]
	public Task<IActionResult> AccountDeletion(CancellationToken token) =>
		ForOwnAccount(id => _loginservice.GetAccountDeletionAsync(id, token),
			due => Ok(new { item1 = "Success", deleteAfterUtc = due }));

	[HttpPost("requestAccountDeletion")]
	[SessionTimeout]
	public Task<IActionResult> RequestAccountDeletion(CancellationToken token) =>
		ForOwnAccount(id => _loginservice.RequestAccountDeletionAsync(id, token),
			due => due.HasValue
				? Ok(new { item1 = "Success", deleteAfterUtc = due })
				: StatusCode(503, new { message = "Your request could not be saved. Please try again." }));

	[HttpPost("cancelAccountDeletion")]
	[SessionTimeout]
	public Task<IActionResult> CancelAccountDeletion(CancellationToken token) =>
		ForOwnAccount(id => _loginservice.CancelAccountDeletionAsync(id, token),
			due => due.HasValue
				? Conflict(new { message = "The waiting period has ended, so deletion can no longer be cancelled." })
				: Ok(new { item1 = "Success" }));

	private async Task<IActionResult> ForOwnAccount(Func<Guid, Task<DateTime?>> step, Func<DateTime?, IActionResult> respond)
	{
		if (!Guid.TryParse(HttpContext.Session.GetString("CustomerID"), out var customerId) || customerId == Guid.Empty)
		{
			return Unauthorized(new { item1 = "Session Expired" });
		}

		try
		{
			return respond(await step(customerId));
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger.LogError("Account deletion request failed: ErrorType={ErrorType} SqlErrorNumber={SqlErrorNumber} TraceId={TraceId}",
				ex.GetType().Name, (ex as SqlException)?.Number, HttpContext.TraceIdentifier);
			return StatusCode(503, new { message = "Account deletion is unavailable right now. Please try again." });
		}
	}

	[HttpPost("logout")]
	[HttpPost("clearSessionValues")]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public async Task<ActionResult> ClearSessionValues([FromServices] CustomerSessionRegistry registry, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (base.Request.Headers["X-Salonexa-Request"] != "1")
		{
			return BadRequest(new
			{
				message = "Sign out using the application."
			});
		}
		await RevokeSessionTokenAsync(cancellationToken);
		registry.Revoke(base.HttpContext.Session);
		CustomerSession.Clear(base.HttpContext.Session);
		await base.HttpContext.Session.CommitAsync(cancellationToken);
		return new JsonResult("Success");
	}

	// ----- JWT sign-in (see CustomerTokenService). Installed apps do not use these. -----

	// Exchanges a signed-in session for tokens. A session that a token itself signed in cannot, so a stolen
	// access token cannot be turned into a long-lived one.
	[HttpPost("token")]
	[SessionTimeout]
	public Task<IActionResult> IssueToken([FromServices] CustomerTokenService tokens, CancellationToken cancellationToken)
	{
		if (!Guid.TryParse(HttpContext.Session.GetString("CustomerID"), out var customerId) || customerId == Guid.Empty
			|| HttpContext.Session.GetString(CustomerSession.TokenIdKey) != null)
		{
			return Task.FromResult<IActionResult>(StatusCode(403, new { message = "Sign in again to get a new token." }));
		}
		return WithTokens(tokens, () => tokens.IssueAsync(customerId, cancellationToken));
	}

	[HttpPost("token/refresh")]
	public Task<IActionResult> RefreshToken([FromBody] CustomerRefreshRequest request,
		[FromServices] CustomerTokenService tokens, CancellationToken cancellationToken) =>
		WithTokens(tokens, () => tokens.RefreshAsync(request.RefreshToken, cancellationToken));

	[HttpPost("token/revoke")]
	public async Task<IActionResult> RevokeToken([FromBody] CustomerRefreshRequest request,
		[FromServices] CustomerTokenService tokens, CancellationToken cancellationToken)
	{
		try
		{
			await tokens.RevokeAsync(request.RefreshToken, cancellationToken);
			return Ok(new { item1 = "Success" });
		}
		catch (SqlException ex)
		{
			_logger.LogError("Customer token revoke failed: SqlErrorNumber={SqlErrorNumber} TraceId={TraceId}", ex.Number, HttpContext.TraceIdentifier);
			return StatusCode(503, new { message = "Sign-out could not be completed. Please try again." });
		}
	}

	private async Task<IActionResult> WithTokens(CustomerTokenService tokens, Func<Task<CustomerTokenPair?>> step)
	{
		if (!tokens.IsConfigured)
		{
			return StatusCode(503, new { message = "Token sign-in is not set up on this server." });
		}
		try
		{
			var pair = await step();
			return pair is null ? Unauthorized(new { item1 = "Session Expired" }) : Ok(pair);
		}
		catch (SqlException ex)
		{
			_logger.LogError("Customer token request failed: SqlErrorNumber={SqlErrorNumber} TraceId={TraceId}", ex.Number, HttpContext.TraceIdentifier);
			return StatusCode(503, new { message = "Sign-in is temporarily unavailable." });
		}
	}

	// Signing out also ends the token sign-in this session came from. Sign-out never fails because of it.
	private async Task RevokeSessionTokenAsync(CancellationToken cancellationToken)
	{
		if (!Guid.TryParse(HttpContext.Session.GetString(CustomerSession.TokenIdKey), out var tokenId)) return;
		var tokens = HttpContext.RequestServices.GetService<CustomerTokenService>();
		if (tokens is null) return;
		try { await tokens.RevokeAsync(tokenId, cancellationToken); }
		catch (SqlException ex)
		{
			_logger.LogError("Customer token revoke failed: SqlErrorNumber={SqlErrorNumber} TraceId={TraceId}", ex.Number, HttpContext.TraceIdentifier);
		}
	}

        [HttpGet("session")]
        public IActionResult SessionStatus() => Ok(new { item1 = "Success" });

        [HttpPost("getEmployeeDetails")]
        [SessionTimeout]
        public ActionResult GetEmployeeDetails()
        {
            return Ok(_loginservice.getEmployeeDetails());
        }

        // Identifies this running copy of the API. A changing instance id or a small
        // uptime between calls shows the process restarting; several ids at once show
        // more than one worker process answering.
        private static readonly string InstanceId = Guid.NewGuid().ToString("N")[..8];
        private static readonly DateTime StartedAtUtc = DateTime.UtcNow;

        [HttpGet("health")]
        [HttpHead("health")] // Many uptime monitors ask with HEAD.
        public IActionResult Health()
        {
            return Ok(new
            {
                status = "ok", apiContract = "mobile-login-reservations-v1", build = "updated-api-20261106-log-fixes",
                instance = InstanceId, uptimeSeconds = (int)(DateTime.UtcNow - StartedAtUtc).TotalSeconds,
                // The caller's own address as the sign-in limits see it; used to check the Cloudflare handling.
                clientAddress = HttpContext?.Connection.RemoteIpAddress?.ToString()
            });
        }
    }
}
