using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Admin = SalonexaAdminAPI.Services;

// Sign-in limits and the Cloudflare visitor address. Needs no database and no settings file.
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}
var apps = new List<WebApplication>();

// A real request arrives from one machine, so the tests name the connecting address in a header.
async Task<HttpClient> Start(Action<WebApplicationBuilder> services, Action<WebApplication> endpoints)
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    services(builder);
    var app = builder.Build();
    app.Use(async (context, next) =>
    {
        if (IPAddress.TryParse(context.Request.Headers["X-Test-Peer"], out var peer)) context.Connection.RemoteIpAddress = peer;
        await next(context);
    });
    endpoints(app);
    await app.StartAsync();
    apps.Add(app);
    return new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
}

async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Call(HttpClient client, string path, string peer,
    string? visitor = null, object? body = null)
{
    var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
    request.Headers.Add("X-Test-Peer", peer);
    if (visitor != null) request.Headers.Add("CF-Connecting-IP", visitor);
    var response = await client.SendAsync(request);
    return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
}

async Task<int> Allowed(HttpClient client, string path, int tries, string peer, Func<int, string?>? visitor = null, object? body = null)
{
    var allowed = 0;
    for (var i = 0; i < tries; i++)
        if ((await Call(client, path, peer, visitor?.Invoke(i), body)).Status != HttpStatusCode.TooManyRequests) allowed++;
    return allowed;
}

void Echo(WebApplication app, string path, string policy) =>
    app.MapPost(path, (HttpContext context) => context.Connection.RemoteIpAddress?.ToString()).RequireRateLimiting(policy);

Task<HttpClient> CustomerHost(Dictionary<string, string?>? settings = null) => Start(
    builder =>
    {
        if (settings != null) builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSignInRateLimits();
    },
    app =>
    {
        app.UseCloudflareVisitorAddress();
        app.UseRouting();
        app.UseRateLimiter();
        Echo(app, "/customer", RequestLimits.CustomerSignIn);
        Echo(app, "/owner", RequestLimits.OwnerSignIn);
    });

Task<HttpClient> AdminHost() => Start(
    builder => Admin.RequestLimits.AddSignInRateLimits(builder.Services),
    app =>
    {
        Admin.RequestLimits.UseCloudflareVisitorAddress(app);
        app.UseRouting();
        app.UseRateLimiter();
        Echo(app, "/owner", Admin.RequestLimits.OwnerSignIn);
    });

const string cloudflare = "162.158.10.20";
try
{
    foreach (var (name, host) in new[] { ("Customer API", await CustomerHost()), ("Admin API", await AdminHost()) })
    {
        Check((await Call(host, "/owner", cloudflare, "203.0.113.5")).Body == "203.0.113.5", name + ": the visitor's address is read from Cloudflare");
        Check((await Call(host, "/owner", "::ffff:162.158.10.20", "203.0.113.6")).Body == "203.0.113.6", name + ": also when Cloudflare is seen as an IPv4-mapped address");
        Check((await Call(host, "/owner", "2606:4700::1", "203.0.113.7")).Body == "203.0.113.7", name + ": also from Cloudflare over IPv6");
        Check((await Call(host, "/owner", "198.51.100.7", "203.0.113.8")).Body == "198.51.100.7", name + ": an address claimed by anyone else is ignored");
        Check((await Call(host, "/owner", "127.0.0.1", "203.0.113.9")).Body == "203.0.113.9", name + ": the visitor's address is read when the Cloudflare Tunnel on this machine passes it on");
        Check((await Call(host, "/owner", "::1", "203.0.113.10")).Body == "203.0.113.10", name + ": also from the IPv6 loopback address");
        Check((await Call(host, "/owner", "192.168.1.60", "203.0.113.11")).Body == "192.168.1.60", name + ": another machine on the network cannot claim an address");

        Check(await Allowed(host, "/owner", 12, cloudflare, _ => "203.0.113.20") == 10, name + ": an owner sign-in allows 10 tries");
        var refused = await Call(host, "/owner", cloudflare, "203.0.113.20");
        Check(refused.Status == HttpStatusCode.TooManyRequests && refused.Body.Contains("Too many attempts") && refused.Response.Headers.RetryAfter != null,
            name + ": a refused try says why and when to come back");
        Check((await Call(host, "/owner", cloudflare, "203.0.113.21")).Status == HttpStatusCode.OK, name + ": another visitor behind the same Cloudflare address is not affected");
        Check(await Allowed(host, "/owner", 12, "198.51.100.30", i => "203.0.113." + (100 + i)) == 10, name + ": inventing addresses does not get past the limit");
        Check(await Allowed(host, "/owner", 12, cloudflare, i => "2001:db8:1:1::" + (i + 1)) == 10, name + ": one IPv6 connection is counted as one visitor");
        Check((await Call(host, "/owner", cloudflare, "2001:db8:1:2::1")).Status == HttpStatusCode.OK, name + ": a different IPv6 connection is counted separately");
    }

    var customer = await CustomerHost();
    Check(await Allowed(customer, "/customer", 32, cloudflare, _ => "203.0.113.40") == 30, "A customer sign-in allows 30 tries");
    Check((await Call(customer, "/owner", cloudflare, "203.0.113.40")).Status == HttpStatusCode.OK, "The customer and owner limits are counted apart");

    var configured = await CustomerHost(new() { ["RateLimits:CustomerSignInPer10Minutes"] = "3", ["RateLimits:OwnerSignInPer5Minutes"] = "0" });
    Check(await Allowed(configured, "/customer", 5, "198.51.100.50") == 3, "The limit can be changed in the server settings");
    Check(await Allowed(configured, "/owner", 12, "198.51.100.50") == 10, "A setting of zero keeps the normal limit");

    // The real customer routes: an invalid number is refused before any database work.
    var real = await Start(
        builder =>
        {
            builder.Services.AddSignInRateLimits();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<CustomerSessionRegistry>();
            builder.Services.AddScoped<LoginService>();
            builder.Services.AddControllers().ConfigureApplicationPartManager(manager => manager.ApplicationParts.Clear())
                .AddApplicationPart(typeof(LoginController).Assembly);
        },
        app => { app.UseRouting(); app.UseRateLimiter(); app.MapControllers(); });
    var invalid = new { MobileNo = "1" };
    Check((await Call(real, "/api/Login/customerLoginButtomClick", "198.51.100.60", body: invalid)).Status == HttpStatusCode.BadRequest,
        "The real customer sign-in still answers normally");
    Check(await Allowed(real, "/api/Login/customerLoginButtomClick", 31, "198.51.100.60", body: invalid) == 29, "The real customer sign-in is limited");
    Check((await Call(real, "/api/Login/CheckUserLogin?MobileNo=1", "198.51.100.60")).Status == HttpStatusCode.TooManyRequests,
        "The old check-login route shares that limit");

    static string? Policy(Type controller, string method) =>
        controller.GetMethod(method)?.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName;
    Check(Policy(typeof(AdminController), "Login") == RequestLimits.OwnerSignIn, "The customer API's owner sign-in is limited");
    Check(Policy(typeof(SalonexaAdminAPI.Controllers.AdminController), "Login") == Admin.RequestLimits.OwnerSignIn, "The admin API's owner sign-in is limited");

    Console.WriteLine($"{checks} checks passed.");
}
finally
{
    foreach (var app in apps) await app.DisposeAsync();
}
