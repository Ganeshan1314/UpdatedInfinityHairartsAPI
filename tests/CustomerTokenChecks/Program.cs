using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

// Customer JWT sign-in against a disposable database on local SQL Server. Connection settings are not printed.
var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln")))
    root = Directory.GetParent(root)?.FullName ?? throw new Exception("Run from the API repository.");
var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(root, "InfinityHairartsAPI", "appsettings.json")).Build();
var settings = new SqlConnectionStringBuilder(config.GetConnectionString("dbconnection"));
if (!new[] { ".", "localhost", "127.0.0.1", "(local)", "(localdb)", Environment.MachineName }
    .Contains(settings.DataSource.Split('\\', ',')[0], StringComparer.OrdinalIgnoreCase))
    throw new Exception("Token checks only connect to local SQL Server.");
settings.InitialCatalog = "master";
settings.ConnectTimeout = 5;
await using var master = new SqlConnection(settings.ConnectionString);
await master.OpenAsync();
var database = "SalonexaTokenChecks_" + Guid.NewGuid().ToString("N");
await master.ExecuteAsync($"CREATE DATABASE [{database}]");
// The live server is SQL Server 2016: refuse any syntax newer than its level.
await master.ExecuteAsync($"ALTER DATABASE [{database}] SET COMPATIBILITY_LEVEL = 130");
settings.InitialCatalog = database;
await using var db = new SqlConnection(settings.ConnectionString);
var apps = new List<WebApplication>();
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}
const string key = "test-only-signing-key-0123456789-abcdefghij";
try
{
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE dbo.CustomerRegistration(
            CustomerID uniqueidentifier NOT NULL PRIMARY KEY,
            MobileNo nvarchar(25), FirstName nvarchar(100), EmailAddress nvarchar(254),
            GeneralAddress nvarchar(max), ImageName nvarchar(300),
            CreatedOn datetime, CreatedBy uniqueidentifier, IsDeleted bit NULL);
        """);
    await db.ExecuteAsync("""
        CREATE PROCEDURE dbo.customerLoginButtomClick
            @CustomerID uniqueidentifier, @MobileNo nvarchar(25), @GeneralAddress nvarchar(max)
        AS
        INSERT dbo.CustomerRegistration(CustomerID,MobileNo,GeneralAddress,CreatedOn,CreatedBy)
        VALUES(@CustomerID,@MobileNo,@GeneralAddress,GETDATE(),@CustomerID);
        """);
    var script = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "CustomerRefreshTokens.sql"));
    for (var repeat = 0; repeat < 2; repeat++)
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(batch);
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'CustomerRefreshToken'") == 1,
        "The token table script can be run twice on a SQL Server 2016 compatibility database");

    // Each start is a fresh server: sessions and the in-memory sign-in list are empty.
    async Task<Uri> Start(string? signingKey)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:dbconnection"] = settings.ConnectionString,
            ["Jwt:SigningKey"] = signingKey
        });
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager => manager.ApplicationParts.Clear())
            .AddApplicationPart(typeof(LoginController).Assembly);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<LoginService>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<CustomerSessionRegistry>();
        builder.Services.AddSingleton<CustomerTokenService>();
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSession(options => options.Cookie.Name = ".CustomerTokenChecks");
        var app = builder.Build();
        app.UseRouting();
        app.UseSession();
        app.UseMiddleware<CustomerBearerMiddleware>();
        app.UseMiddleware<CustomerApiSessionMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        apps.Add(app);
        return new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }
    static HttpClient Client(Uri address)
    {
        var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-Salonexa-Request", "1");
        return client;
    }
    static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
    static async Task<HttpStatusCode> Get(HttpClient client, string path, string? accessToken = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        if (accessToken is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(message);
        return response.StatusCode;
    }
    const string status = "/api/Login/session";
    static async Task<(HttpStatusCode Status, string Access, string Refresh)> Tokens(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, "", "");
        var json = await Body(response);
        return (response.StatusCode, json.GetProperty("accessToken").GetString()!, json.GetProperty("refreshToken").GetString()!);
    }
    static async Task SignIn(HttpClient client, string mobile)
    {
        using var response = await client.PostAsJsonAsync("/api/Login/customerLoginButtomClick", new { MobileNo = mobile });
        response.EnsureSuccessStatusCode();
    }

    var address = await Start(key);
    using var phone = Client(address);
    Check((await Tokens(phone, "/api/Login/token", new { })).Status == HttpStatusCode.Unauthorized,
        "Tokens are not given to someone who has not signed in");
    await SignIn(phone, "9876543210");
    var first = await Tokens(phone, "/api/Login/token", new { });
    var customer = await db.ExecuteScalarAsync<Guid>("SELECT CustomerID FROM dbo.CustomerRegistration");
    var jwt = new JsonWebTokenHandler().ReadJsonWebToken(first.Access);
    Check(first.Status == HttpStatusCode.OK && first.Refresh.Length >= 40 && jwt.Subject == customer.ToString()
        && jwt.Alg == "HS256" && (jwt.ValidTo - DateTime.UtcNow).TotalMinutes is > 28 and <= 31,
        "A signed-in customer receives a 30-minute access token and a refresh token");
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.CustomerRefreshToken WHERE DATALENGTH(TokenHash) = 32 AND TokenHash <> CAST(@t AS varbinary(100))",
        new { t = first.Refresh }) == 1, "Only a hash of the refresh token is stored");

    // ----- A restarted server has forgotten every session. -----
    var restarted = await Start(key);
    using var fresh = Client(restarted);
    Check(await Get(fresh, status) == HttpStatusCode.Unauthorized, "Without a token or a session the request is refused");
    Check(await Get(fresh, status, first.Access) == HttpStatusCode.OK, "The access token signs the customer in after a restart");
    Check(await Get(fresh, status) == HttpStatusCode.OK, "The session it started carries the following requests");
    Check((await Tokens(fresh, "/api/Login/token", new { })).Status == HttpStatusCode.Forbidden,
        "A session started by a token cannot be exchanged for new long-lived tokens");
    using (var deviceRequest = new HttpRequestMessage(HttpMethod.Get, "/api/Login/accountDeletion"))
    {
        deviceRequest.Headers.Authorization = new("Bearer", first.Access);
        using var noCookie = new HttpClient { BaseAddress = restarted };
        using var response = await noCookie.SendAsync(deviceRequest);
        Check(response.StatusCode != HttpStatusCode.Unauthorized, "A private route accepts the token without any cookie");
    }

    string Forge(string signingKey, DateTime expires, string audience = "salonexa-customer-app") =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "salonexa-customer-api", Audience = audience, IssuedAt = expires.AddMinutes(-30), NotBefore = expires.AddMinutes(-30),
            Expires = expires, Claims = new Dictionary<string, object> { ["sub"] = customer.ToString(), ["sid"] = jwt.GetClaim("sid").Value },
            SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256)
        });
    var unsigned = string.Join('.', first.Access.Split('.').Take(2)) + ".";
    foreach (var (label, token) in new[]
    {
        ("signed with another key", Forge("another-signing-key-0123456789-abcdefghijklm", DateTime.UtcNow.AddMinutes(10))),
        ("expired", Forge(key, DateTime.UtcNow.AddMinutes(-5))),
        ("for another audience", Forge(key, DateTime.UtcNow.AddMinutes(10), "other")),
        ("without a signature", unsigned),
        ("that is not a token", "abc")
    })
    {
        using var stranger = Client(restarted);
        Check(await Get(stranger, status, token) == HttpStatusCode.Unauthorized, "Refuses a token " + label);
    }

    var renewed = await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = first.Refresh });
    Check(renewed.Status == HttpStatusCode.OK && renewed.Refresh == first.Refresh
        && await Get(Client(restarted), status, renewed.Access) == HttpStatusCode.OK,
        "The refresh token gets a new access token without a cookie");
    Check((await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = new string('x', 43) })).Status == HttpStatusCode.Unauthorized,
        "An unknown refresh token is refused");

    // ----- Signing out ends access at once. -----
    using (var response = await Client(restarted).PostAsJsonAsync("/api/Login/token/revoke", new { refreshToken = first.Refresh }))
        Check(response.IsSuccessStatusCode, "A device can end its own token sign-in");
    Check((await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = first.Refresh })).Status == HttpStatusCode.Unauthorized
        && await Get(Client(restarted), status, renewed.Access) == HttpStatusCode.Unauthorized,
        "After sign-out neither the refresh token nor an unexpired access token works");

    await SignIn(phone, "9876543210");
    var second = await Tokens(phone, "/api/Login/token", new { });
    using var signedByToken = Client(restarted);
    Check(await Get(signedByToken, status, second.Access) == HttpStatusCode.OK, "A new sign-in works again");
    using (var response = await signedByToken.PostAsJsonAsync("/api/Login/logout", new { })) response.EnsureSuccessStatusCode();
    Check((await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = second.Refresh })).Status == HttpStatusCode.Unauthorized,
        "The existing sign-out also ends the token sign-in its session came from");

    // ----- Expiry, device limit and account deletion. -----
    await SignIn(phone, "9876543210");
    var old = await Tokens(phone, "/api/Login/token", new { });
    await db.ExecuteAsync("UPDATE dbo.CustomerRefreshToken SET ExpiresUtc = DATEADD(day, -1, SYSUTCDATETIME())");
    Check((await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = old.Refresh })).Status == HttpStatusCode.Unauthorized
        && await Get(Client(restarted), status, old.Access) == HttpStatusCode.Unauthorized, "An expired sign-in is refused");
    for (var device = 0; device < 12; device++) await Tokens(phone, "/api/Login/token", new { });
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.CustomerRefreshToken") == 10,
        "Expired rows are cleared and one customer keeps at most ten signed-in devices");
    var last = await Tokens(phone, "/api/Login/token", new { });
    await db.ExecuteAsync("UPDATE dbo.CustomerRegistration SET IsDeleted = 1");
    Check((await Tokens(Client(restarted), "/api/Login/token/refresh", new { refreshToken = last.Refresh })).Status == HttpStatusCode.Unauthorized
        && await Get(Client(restarted), status, last.Access) == HttpStatusCode.Unauthorized,
        "A deleted account's tokens stop working");
    await db.ExecuteAsync("UPDATE dbo.CustomerRegistration SET IsDeleted = 0");

    // ----- Without a key, or without the table, the cookie sign-in is unaffected. -----
    var off = await Start(null);
    using var oldApp = Client(off);
    await SignIn(oldApp, "9876543210");
    Check(await Get(oldApp, status) == HttpStatusCode.OK && await Get(oldApp, status, "abc") == HttpStatusCode.OK
        && (await Tokens(oldApp, "/api/Login/token", new { })).Status == HttpStatusCode.ServiceUnavailable,
        "With no signing key, cookie sign-in works as before and tokens are off");
    Check((await Start("too-short") is var weak) && await Get(Client(weak), status, last.Access) == HttpStatusCode.Unauthorized
        && (await Tokens(Client(weak), "/api/Login/token/refresh", new { refreshToken = last.Refresh })).Status == HttpStatusCode.ServiceUnavailable,
        "A key shorter than 32 characters is not used");

    await db.ExecuteAsync("DROP TABLE dbo.CustomerRefreshToken");
    using var noTable = Client(address);
    await SignIn(noTable, "9876543210");
    Check(await Get(noTable, status) == HttpStatusCode.OK
        && (await Tokens(noTable, "/api/Login/token", new { })).Status == HttpStatusCode.ServiceUnavailable
        && await Get(Client(address), status, last.Access) == HttpStatusCode.ServiceUnavailable,
        "If the script has not run, cookie sign-in still works and token requests say unavailable, not signed out");
    using (var response = await noTable.PostAsJsonAsync("/api/Login/logout", new { }))
        Check(response.IsSuccessStatusCode, "Sign-out still works");

    Console.WriteLine($"PASS: {checks} customer token checks.");
}
finally
{
    foreach (var app in apps) { await app.StopAsync(); await app.DisposeAsync(); }
    await db.CloseAsync();
    SqlConnection.ClearAllPools();
    await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
}
