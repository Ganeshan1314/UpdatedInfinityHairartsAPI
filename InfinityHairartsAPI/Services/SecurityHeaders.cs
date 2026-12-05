namespace InfinityHairartsAPI.Services;

/// <summary>Safety rules for browsers, sent with every reply. See docs/security-headers.md.</summary>
public static class SecurityHeaders
{
    // 30 days to begin with: browsers remember this, so HTTPS has to keep working for that long.
    private const string HttpsOnly = "max-age=2592000";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        // Added as the reply starts, so that error handling which clears the reply cannot remove them.
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            // Never for a developer's own computer, where it would force HTTPS on other local projects.
            if (context.Request.IsHttps && context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
                headers.StrictTransportSecurity = HttpsOnly;
            return Task.CompletedTask;
        });
        return next(context);
    });

    /// <summary>
    /// Swagger lists every route and lets anyone try them, so a published API keeps it off unless the
    /// server's settings say "Swagger": { "Enabled": true }.
    /// </summary>
    public static WebApplication UseProtectedSwagger(this WebApplication app)
    {
        if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }
        return app;
    }
}
