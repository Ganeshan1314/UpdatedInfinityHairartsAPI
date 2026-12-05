using System.Net;
using System.Text.Json;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// The addresses an uptime monitor calls. Needs no database and no settings file.
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}

var apis = new (string Name, Type Controller, string Path)[]
{
    ("Customer API", typeof(LoginController), "/api/Login/health"),
    ("Admin API", typeof(SalonexaAdminAPI.Controllers.HealthController), "/api/health")
};

foreach (var (name, controller, path) in apis)
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<LoginService>();
    builder.Services.AddControllers().ConfigureApplicationPartManager(manager => manager.ApplicationParts.Clear())
        .AddApplicationPart(controller.Assembly);
    await using var app = builder.Build();
    app.MapControllers();
    await app.StartAsync();
    using var client = new HttpClient
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };

    using var response = await client.GetAsync(path);
    var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    Check(response.StatusCode == HttpStatusCode.OK && body.GetProperty("status").GetString() == "ok",
        name + ": health answers without signing in");
    Check(body.GetProperty("uptimeSeconds").GetInt32() >= 0 && body.GetProperty("instance").GetString()!.Length == 8
        && body.GetProperty("clientAddress").GetString() == "127.0.0.1", name + ": health shows the instance, uptime and caller address");
    Check(response.Headers.CacheControl?.NoStore == true, name + ": the reply is not kept in a cache");
    using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
    Check(head.StatusCode == HttpStatusCode.OK, name + ": a HEAD request from a monitor is accepted");
}
Console.WriteLine($"{checks} checks passed.");
