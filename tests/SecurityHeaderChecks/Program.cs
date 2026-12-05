using System.Net;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Admin = SalonexaAdminAPI.Services;

// Security headers on normal, missing and failed replies. Needs no database and no settings file.
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}

static string? Header(HttpResponseMessage response, string name) =>
    response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

var apis = new (string Name, Action<WebApplication> Use)[]
{
    ("Customer API", app => { app.UseSecurityHeaders(); app.UseMiddleware<GlobalExceptionLoggingMiddleware>(); }),
    ("Admin API", app => { Admin.SecurityHeaders.UseSecurityHeaders(app); app.UseMiddleware<Admin.GlobalExceptionLoggingMiddleware>(); })
};

foreach (var (name, use) in apis)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();
    // Stands in for the HTTPS connection a published API receives.
    app.Use(async (context, next) =>
    {
        if (context.Request.Headers.ContainsKey("X-Test-Https")) context.Request.Scheme = "https";
        await next(context);
    });
    use(app);
    app.MapGet("/ok", () => "ok");
    app.MapGet("/fail", string () => throw new InvalidOperationException("test failure"));
    await app.StartAsync();
    using var client = new HttpClient
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };

    async Task<HttpResponseMessage> Get(string path, string? host = null, bool https = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        if (https) request.Headers.Add("X-Test-Https", "1");
        return await client.SendAsync(request);
    }

    foreach (var (path, status) in new[] { ("/ok", HttpStatusCode.OK), ("/missing", HttpStatusCode.NotFound), ("/fail", HttpStatusCode.InternalServerError) })
    {
        using var response = await Get(path, "api.example.com");
        Check(response.StatusCode == status
            && Header(response, "X-Content-Type-Options") == "nosniff"
            && Header(response, "X-Frame-Options") == "DENY"
            && Header(response, "Referrer-Policy") == "no-referrer"
            && Header(response, "Strict-Transport-Security") == "max-age=2592000",
            $"{name}: a {(int)status} reply has all four headers");
    }
    using (var local = await Get("/ok", "localhost"))
        Check(Header(local, "Strict-Transport-Security") == null && Header(local, "X-Frame-Options") == "DENY",
            name + ": a developer's own computer is not forced to use HTTPS");
    using (var plain = await Get("/ok", "api.example.com", https: false))
        Check(Header(plain, "Strict-Transport-Security") == null, name + ": the HTTPS rule is only sent over HTTPS");
}
// Swagger: on for a developer, off once published unless the server's settings allow it.
var swagger = new (string Name, Func<WebApplication, WebApplication> Use)[]
{
    ("Customer API", app => app.UseProtectedSwagger()),
    ("Admin API", app => Admin.SecurityHeaders.UseProtectedSwagger(app))
};
foreach (var (name, use) in swagger)
    foreach (var (environment, setting, open) in new (string, string?, bool)[]
        { ("Production", null, false), ("Production", "false", false), ("Production", "true", true), ("Development", null, true) })
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Swagger:Enabled"] = setting;
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();
        await using var app = builder.Build();
        use(app);
        app.MapGet("/ok", () => "ok");
        await app.StartAsync();
        using var client = new HttpClient
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
        };
        var expected = open ? HttpStatusCode.OK : HttpStatusCode.NotFound;
        var page = (await client.GetAsync("/swagger/index.html")).StatusCode;
        var list = (await client.GetAsync("/swagger/v1/swagger.json")).StatusCode;
        Check(page == expected && list == expected,
            $"{name}: Swagger is {(open ? "on" : "off")} in {environment} with the setting {setting ?? "absent"}");
    }
Console.WriteLine($"{checks} checks passed.");
