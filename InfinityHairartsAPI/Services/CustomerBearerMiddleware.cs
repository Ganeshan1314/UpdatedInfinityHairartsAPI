using Microsoft.Data.SqlClient;

namespace InfinityHairartsAPI.Services;

// Applied after UseSession and before CustomerApiSessionMiddleware. A request with "Authorization: Bearer <access token>"
// is signed in as the token's customer, even if the server has restarted or the session has timed out. Requests without
// one keep using the cookie session, as installed apps do. Booking steps are still kept in the session in both cases.
public sealed class CustomerBearerMiddleware(RequestDelegate next, ILogger<CustomerBearerMiddleware> logger)
{
    private const string Prefix = "Bearer ";

    public async Task InvokeAsync(HttpContext context, CustomerTokenService tokens, CustomerSessionRegistry registry)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var path = context.Request.Path;
        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !tokens.IsConfigured
            || !(CustomerApiSessionMiddleware.IsPrivateRoute(path) || path.StartsWithSegments("/api/Notifications")))
        {
            await next(context);
            return;
        }

        var identity = await tokens.ReadAccessTokenAsync(header[Prefix.Length..].Trim());
        if (identity is null || registry.IsDeleted(identity.CustomerID))
        {
            await Reject(context);
            return;
        }

        var session = context.Session;
        await session.LoadAsync(context.RequestAborted);
        var alreadySignedIn = session.GetString("CustomerID") == identity.CustomerID.ToString()
            && session.GetString(CustomerSession.TokenIdKey) == identity.TokenID.ToString()
            && registry.IsActive(session, identity.CustomerID);
        if (!alreadySignedIn)
        {
            try
            {
                if (!await tokens.IsLiveAsync(identity, context.RequestAborted))
                {
                    await Reject(context);
                    return;
                }
            }
            catch (SqlException error)
            {
                // Not a 401: the app must not treat a database problem as being signed out.
                logger.LogError("Customer token check failed: SqlErrorNumber={SqlErrorNumber}", error.Number);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(new { message = "Sign-in is temporarily unavailable." });
                return;
            }
            registry.Revoke(session);
            CustomerSession.SignIn(session, identity.CustomerID);
            session.SetString("CustomerAuthToken", registry.Create(identity.CustomerID));
            session.SetString(CustomerSession.TokenIdKey, identity.TokenID.ToString());
        }
        await next(context);
    }

    private static Task Reject(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new { item1 = "Session Expired" });
    }
}
