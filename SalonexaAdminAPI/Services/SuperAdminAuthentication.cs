using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace SalonexaAdminAPI.Services;

public sealed record SuperAdminSession(Guid SuperAdminID, string UserName, string DisplayName)
{
    public string Role => SuperAdminAuthentication.Role;
}
public sealed class SuperAdminLogin
{
    [Required, StringLength(100)] public string UserName { get; set; } = "";
    [Required, StringLength(256)] public string Password { get; set; } = "";
}

// Same length rule as the tools that create super admin accounts.
public sealed class SuperAdminPasswordChange
{
    [Required, StringLength(256)] public string CurrentPassword { get; set; } = "";
    [Required, StringLength(256, MinimumLength = 12, ErrorMessage = "Use 12 to 256 characters for the new password.")]
    public string NewPassword { get; set; } = "";
    [Required, Compare(nameof(NewPassword), ErrorMessage = "The new passwords do not match.")]
    public string ConfirmPassword { get; set; } = "";
}

public enum SuperAdminPasswordResult { Changed, IncorrectPassword, Unchanged, AccountChanged }

public sealed record SuperAdminSignIn(SuperAdminSession Session, string Stamp);

// Accounts live only in dbo.SuperAdmin. Salon registration never grants this role.
public sealed class SuperAdminAuthentication(ISuperAdminAccountStore accounts)
{
    public const string Scheme = "SalonexaSuperAdmin";
    public const string Role = "SuperAdmin";
    public const string CookieName = "Salonexa.SuperAdmin";
    public const string StampClaim = "salonexa:super-admin-version";
    private static readonly object SessionKey = new();
    public static string StampFor(SuperAdminAccount account) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{account.SuperAdminID}:{account.UserName}:{account.Role}:{account.PasswordHash}")));
    private static bool CanSignIn(SuperAdminAccount? account) => account is { IsActive: true, Role: Role };
    private static SuperAdminSession SessionFor(SuperAdminAccount account) => new(account.SuperAdminID, account.UserName, account.DisplayName);
    public static SuperAdminSession? CurrentSession(HttpContext context) => context.Items[SessionKey] as SuperAdminSession;

    public async Task<SuperAdminSignIn?> AuthenticateAsync(SuperAdminLogin request, CancellationToken cancellationToken)
    {
        var account = await accounts.FindByUserNameAsync(request.UserName.Trim(), cancellationToken);
        if (!CanSignIn(account)) return null;
        if (!Verify(account!, request.Password)) return null;
        if (!await accounts.MarkLoginAsync(account!, cancellationToken)) return null;
        return new(SessionFor(account!), StampFor(account!));
    }

    private static bool Verify(SuperAdminAccount account, string password)
    {
        try
        {
            return new PasswordHasher<string>().VerifyHashedPassword(account.UserName, account.PasswordHash, password)
                != PasswordVerificationResult.Failed;
        }
        catch (FormatException) { return false; }
    }

    // The new hash changes the sign-in stamp, so every ticket issued before it stops working.
    public async Task<SuperAdminPasswordResult> ChangePasswordAsync(Guid superAdminId, SuperAdminPasswordChange request,
        CancellationToken cancellationToken)
    {
        var account = await accounts.FindByIdAsync(superAdminId, cancellationToken);
        if (!CanSignIn(account)) return SuperAdminPasswordResult.AccountChanged;
        if (!Verify(account!, request.CurrentPassword)) return SuperAdminPasswordResult.IncorrectPassword;
        if (string.IsNullOrWhiteSpace(request.NewPassword)
            || string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
            return SuperAdminPasswordResult.Unchanged;
        var passwordHash = new PasswordHasher<string>().HashPassword(account!.UserName, request.NewPassword);
        return await accounts.ChangePasswordAsync(account, passwordHash, cancellationToken)
            ? SuperAdminPasswordResult.Changed : SuperAdminPasswordResult.AccountChanged;
    }

    public async Task<SuperAdminSession?> ValidateAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken)
    {
        if (principal?.IsInRole(Role) != true
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return null;
        var account = await accounts.FindByIdAsync(id, cancellationToken);
        return CanSignIn(account) && principal.FindFirstValue(StampClaim) == StampFor(account!)
            && principal.FindFirstValue(ClaimTypes.Name) == account!.UserName ? SessionFor(account!) : null;
    }

    public static IServiceCollection Register(IServiceCollection services)
    {
        services.AddScoped<SuperAdminAuthentication>();
        services.AddScoped<ISuperAdminAccountStore, SuperAdminAccountStore>();
        services.AddScoped<ISuperAdminDashboard, SuperAdminDashboardService>();
        services.AddAuthorization();
        services.AddAuthentication().AddCookie(Scheme, options =>
        {
            options.Cookie.Name = CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.None;
            options.Cookie.Path = "/";
            // The application owner stays signed in until signing out. Use renews the ticket. Every request still
            // rechecks the account, so changing the password or deactivating the account ends all sessions.
            options.ExpireTimeSpan = TimeSpan.FromDays(365);
            options.SlidingExpiration = true;
            options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
            options.Events.OnValidatePrincipal = async context =>
            {
                var auth = context.HttpContext.RequestServices.GetRequiredService<SuperAdminAuthentication>();
                var session = await auth.ValidateAsync(context.Principal, context.HttpContext.RequestAborted);
                if (session is null)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutSuperAdminAsync();
                }
                else context.HttpContext.Items[SessionKey] = session;
            };
        });
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("super-admin-login", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Separate from sign-in, so mistyping here does not block signing in again afterwards.
            options.AddPolicy("super-admin-password", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }
}

public static class SuperAdminCookieExtensions
{
    public static Task SignOutSuperAdminAsync(this HttpContext context) =>
        Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.SignOutAsync(context, SuperAdminAuthentication.Scheme);
}

public sealed class SuperAdminRequestMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/api/SuperAdmin", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store";
            // Non-simple header forces browser preflight; CORS admits only the configured application origins.
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
                && !HttpMethods.IsOptions(context.Request.Method) && context.Request.Headers["X-Salonexa-Request"] != "1")
            {
                context.Response.StatusCode = 403;
                await context.Response.WriteAsJsonAsync(new { message = "Refresh the application and try again." });
                return;
            }
        }
        await next(context);
    }
}
