using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SalonexaAdminAPI.Controllers;
using SalonexaAdminAPI.Services;

// Runs only against a disposable LocalDB database; no application settings are read.
var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln")))
    root = Directory.GetParent(root)?.FullName ?? throw new Exception("Run from the API repository.");
var settings = new SqlConnectionStringBuilder(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=30")
{
    InitialCatalog = "master"
};
await using var master = new SqlConnection(settings.ConnectionString);
await master.OpenAsync();
var database = "SalonexaOwnerDeletionChecks_" + Guid.NewGuid().ToString("N");
await master.ExecuteAsync($"CREATE DATABASE [{database}]");
// The live server is SQL Server 2016: refuse any syntax newer than its level.
await master.ExecuteAsync($"ALTER DATABASE [{database}] SET COMPATIBILITY_LEVEL = 130");
settings.InitialCatalog = database;
await using var db = new SqlConnection(settings.ConnectionString);
var content = Directory.CreateTempSubdirectory("salonexa-owner-deletion-").FullName;
var salonPhotos = Directory.CreateDirectory(Path.Combine(content, "SalonImages")).FullName;
var servicePhotos = Directory.CreateDirectory(Path.Combine(content, "Images", "HairCutItemListImages")).FullName;
WebApplication? app = null;
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}
async Task RunScript(string name)
{
    var script = await File.ReadAllTextAsync(Path.Combine(root, "SalonexaAdminAPI", "Database", name));
    foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(batch);
}
try
{
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE dbo.LocationMaster(LocationMasterID uniqueidentifier PRIMARY KEY, LocationName nvarchar(150) NOT NULL,
            IsActive bit NOT NULL, DisplayOrder int NOT NULL, CreatedUtc datetime2(0) NULL, UpdatedUtc datetime2(0) NULL);
        CREATE TABLE dbo.SalonMaster(SalonMasterID uniqueidentifier NOT NULL PRIMARY KEY, LocationMasterID uniqueidentifier NOT NULL,
            SalonName nvarchar(200) NOT NULL, SalonAddress nvarchar(500) NULL, ContactNumber nvarchar(20) NULL,
            IsActive bit NOT NULL DEFAULT 1, DisplayOrder int NOT NULL DEFAULT 0, CreatedUtc datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(),
            UpdatedUtc datetime2(0) NULL, OpeningTime time(0) NULL, ClosingTime time(0) NULL, ChairCount int NOT NULL DEFAULT 1,
            WeeklyHoliday tinyint NULL, Latitude decimal(9,6) NULL, Longitude decimal(9,6) NULL,
            IsVisibleToCustomers bit NOT NULL DEFAULT 0, City nvarchar(150) NULL, Pincode nvarchar(20) NULL, ImagePath nvarchar(200) NULL);
        CREATE TABLE dbo.TimeAllocation(TimeAllocationID uniqueidentifier PRIMARY KEY, FullTiming time(0) NOT NULL);
        CREATE TABLE dbo.CustomerRegistration(CustomerID uniqueidentifier, FirstName nvarchar(100), LastName nvarchar(100));
        CREATE TABLE dbo.SeatBookingDetails(SeatBookingDetailsID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier,
            SalonMasterID uniqueidentifier, BookingStatusMasterID int NOT NULL, BookingDate date NOT NULL, SeatCount int,
            CompletionStatus nvarchar(16) NOT NULL DEFAULT N'Pending');
        CREATE TABLE dbo.CustomerTimeSelection(SeatBookingDetailsID uniqueidentifier, TimeAllocationID uniqueidentifier,
            CustomerID uniqueidentifier);
        CREATE TABLE dbo.HairCut_Item_Bill_Master(UniqueBillID uniqueidentifier PRIMARY KEY, CreatedDate datetime,
            BillIDTotalAmount decimal(18,2), IsDeleted bit);
        CREATE TABLE dbo.HairCut_GroupMaster(HairCutItemGroupMaster_ID uniqueidentifier PRIMARY KEY, HairCutItemGroup nvarchar(80), OrderID int);
        CREATE TABLE dbo.HairCut_Item_List(HairCut_Item_ID uniqueidentifier, HairCut_Item_Code int, HairCut_Item_Name nvarchar(150),
            HairCut_Item_Price decimal(10,2), HairCut_Item_Quantity nvarchar(10), HairCut_Item_CGST decimal(10,2),
            HairCut_Item_SGST decimal(10,2), HairCut_Item_Taxable decimal(10,2), HairCutItemImage nvarchar(200),
            HairCutItemGroupMaster_ID uniqueidentifier, Created_Date datetime2, Created_By uniqueidentifier, IsDeleted bit);
        """);
    foreach (var script in new[] { "SalonOwnerAuthentication.sql", "SalonOwnerSignup.sql", "SalonOwnerSalonProfile.sql",
        "SalonOwnerServices.sql", "SalonTimingAvailability.sql", "OwnerBookingNotifications.sql", "SuperAdminDashboard.sql" })
        await RunScript(script);
    var area = Guid.NewGuid();
    await db.ExecuteAsync("INSERT dbo.LocationMaster VALUES(@area, N'Rasampalayam', 1, 1, SYSUTCDATETIME(), NULL)", new { area });

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development", ContentRootPath = content });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration["ConnectionStrings:dbconnection"] = settings.ConnectionString;
    builder.Configuration["Authentication:KeyRingPath"] = Path.Combine(content, "keys");
    builder.Services.AddControllers().AddApplicationPart(typeof(AdminController).Assembly);
    builder.Services.AddScoped<SalonOwnerAuthenticationService>();
    builder.Services.AddScoped<ISalonOwnerAuthenticationService>(s => s.GetRequiredService<SalonOwnerAuthenticationService>());
    builder.Services.AddScoped<SalonOwnerRegistrationService>();
    builder.Services.AddSingleton<SalonImageStore>();
    builder.Services.AddScoped<SalonOwnerAccountDeletion>();
    builder.Services.AddScoped<SalonOwnerDashboardService>();
    builder.Services.AddScoped<BookingQrService>();
    SalonOwnerRegistrationService.AddOwnerSignupRateLimit(builder.Services);
    builder.Services.AddSignInRateLimits();
    builder.Services.AddDistributedMemoryCache();
    builder.Services.AddSession();
    builder.Services.AddSalonOwnerPersistentSignIn(builder.Configuration, builder.Environment);
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    app = builder.Build();
    // The owner cookie is Secure; treat loopback requests as HTTPS.
    app.Use(async (context, next) => { context.Request.Scheme = "https"; await next(context); });
    app.UseRouting();
    app.UseRateLimiter();
    app.UseSession();
    app.UseMiddleware<SalonOwnerSessionMiddleware>();
    app.MapControllers();
    await app.StartAsync();
    var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    var worker = new SalonOwnerAccountDeletionWorker(app.Services.GetRequiredService<IServiceScopeFactory>(),
        NullLogger<SalonOwnerAccountDeletionWorker>.Instance);

    // Cookies are Secure, so they are carried by hand over the plain loopback connection.
    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aOhsAAAAASUVORK5CYII=");
    Device NewDevice() => new(address);
    async Task Signup(string user, string salon)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["ownerName"] = "Test Owner", ["emailAddress"] = "owner@gmail.com", ["userName"] = user, ["password"] = "Str0ngPass!",
            ["salonName"] = salon, ["city"] = "Rasampalayam", ["pincode"] = "620001", ["latitude"] = "10.8", ["longitude"] = "78.7",
            ["contactNumber"] = "9876543210", ["salonAddress"] = "12 Main Road", ["acceptPrivacyPolicy"] = "true",
            ["locationMasterID"] = area.ToString()
        }) form.Add(new StringContent(value), key);
        var image = new ByteArrayContent(png);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "image", "salon.png");
        using var client = NewDevice();
        using var created = await client.Send(HttpMethod.Post, "/api/Admin/signup", form);
        if (created.StatusCode != HttpStatusCode.Created) throw new Exception($"Signup failed: {created.StatusCode}");
    }
    await Signup("leaving", "Leaving Salon");
    await Signup("staying", "Staying Salon");

    var time = Guid.NewGuid();
    await db.ExecuteAsync("INSERT dbo.TimeAllocation VALUES(@time, '10:00')", new { time });
    async Task<Furnished> Furnish(string user)
    {
        var (owner, salon) = await db.QuerySingleAsync<(Guid, Guid)>(
            "SELECT SalonOwnerID, SalonMasterID FROM dbo.SalonOwner WHERE UserName=@user", new { user });
        var service = Guid.NewGuid();
        var image = Guid.NewGuid().ToString("N") + ".png";
        await File.WriteAllBytesAsync(Path.Combine(servicePhotos, image), png);
        await db.ExecuteAsync("""
            EXEC dbo.SaveSalonOwnerService @OwnerID=@owner, @SalonID=@salon, @ServiceID=@service, @ServiceName=N'Haircut',
                @Category=N'Hair', @Price=150, @DurationMinutes=30, @Description=N'A private note', @ImagePath=@path, @IsActive=1, @IsNew=1;
            INSERT dbo.SalonBookableTime(SalonMasterID, TimeAllocationID) VALUES(@salon, @time);
            EXEC dbo.SetSuperAdminSalonVisibility @SalonID=@salon, @Visible=1, @ExpectedVisible=0, @Actor=N'admin';
            INSERT dbo.OwnerPushDevice(SalonOwnerID, DeviceToken) VALUES(@owner, @token);
            """, new { owner, salon, service, time, path = "/Images/HairCutItemListImages/" + image, token = "token-" + user });
        return new Furnished(owner, salon, service, image);
    }
    var leaving = await Furnish("leaving");
    var staying = await Furnish("staying");

    // A customer's booking made before the request, and its bill.
    var booking = Guid.NewGuid();
    var customer = Guid.NewGuid();
    await db.ExecuteAsync("""
        INSERT dbo.CustomerRegistration VALUES(@customer, N'Test', N'Customer');
        INSERT dbo.CustomerTimeSelection VALUES(@booking, @time, @customer);
        INSERT dbo.SeatBookingDetails VALUES(@booking, @customer, @salon, 2, CAST(DATEADD(MINUTE,330,SYSUTCDATETIME()) AS date), 1, N'Pending');
        INSERT dbo.HairCut_Item_Bill_Master VALUES(@booking, SYSUTCDATETIME(), 150, 0);
        """, new { booking, customer, time, salon = leaving.Salon });

    Task<bool> Visible(Guid salon) => db.ExecuteScalarAsync<bool>(
        "SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonMasterID=@salon", new { salon });
    Task<int> Requests() => db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalonOwnerAccountDeletionRequest");
    Task<int> MakeDue() => db.ExecuteAsync(
        "UPDATE dbo.SalonOwnerAccountDeletionRequest SET DeleteAfterUtc=DATEADD(MINUTE,-1,SYSUTCDATETIME())");
    async Task<string?> DueDate(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.TryGetProperty("deleteAfterUtc", out var value) ? value.GetString() : null;
    }
    const string Route = "/api/Admin/account-deletion";

    using var phone = NewDevice();
    using var tablet = NewDevice();
    Check(await phone.SignIn("leaving") && await tablet.SignIn("leaving"), "The owner signs in on two devices");

    // Before the SQL script is installed, nothing changes and nothing breaks.
    using (var response = await phone.Send(HttpMethod.Post, Route))
        Check(response.StatusCode == HttpStatusCode.ServiceUnavailable && await Visible(leaving.Salon),
            "Without the SQL script a request fails and the salon stays visible");
    Check(await worker.ProcessDueAsync() == 0, "Without the SQL script the scheduled task fails safely");
    Check(!SalonServiceRules.IsClosing(db, null, leaving.Salon), "Without the SQL script bookings are not restricted");

    await RunScript("DeleteSalonOwnerAccount.sql");
    await RunScript("DeleteSalonOwnerAccount.sql");
    Check(await Requests() == 0 && await Visible(leaving.Salon), "The SQL script is repeatable and changes no data");

    using (var anonymous = NewDevice())
    {
        using var read = await anonymous.Send(HttpMethod.Get, Route);
        using var ask = await anonymous.Send(HttpMethod.Post, Route);
        using var stop = await anonymous.Send(HttpMethod.Post, Route + "/cancel");
        Check(new[] { read, ask, stop }.All(r => r.StatusCode == HttpStatusCode.Unauthorized), "Anonymous requests are rejected");
    }
    using (var plain = NewDevice())
    {
        await plain.SignIn("leaving");
        using var ask = await plain.Send(HttpMethod.Post, Route, fromApplication: false);
        using var stop = await plain.Send(HttpMethod.Post, Route + "/cancel", fromApplication: false);
        Check(ask.StatusCode == HttpStatusCode.BadRequest && stop.StatusCode == HttpStatusCode.BadRequest && await Requests() == 0,
            "A request without the application header, as another website could send, is refused");
    }
    using (var read = await phone.Send(HttpMethod.Get, Route))
        Check(read.StatusCode == HttpStatusCode.OK && await DueDate(read) is null, "No deletion is pending to begin with");

    string? due;
    using (var ask = await phone.Send(HttpMethod.Post, Route))
    {
        due = await DueDate(ask);
        var days = (DateTimeOffset.Parse(due!) - DateTimeOffset.UtcNow).TotalDays;
        Check(ask.StatusCode == HttpStatusCode.OK && due!.EndsWith('Z') && days is > 6.9 and < 7.001, "A request is dated 7 days ahead, in UTC");
    }
    Check(!await Visible(leaving.Salon) && await Visible(staying.Salon), "Only the leaving salon is hidden at once");
    Check(SalonServiceRules.IsClosing(db, null, leaving.Salon) && !SalonServiceRules.IsClosing(db, null, staying.Salon),
        "The customer API refuses new bookings for that salon only");
    using (var again = await tablet.Send(HttpMethod.Post, Route))
        Check(await DueDate(again) == due && await Requests() == 1, "Asking again keeps the first date");
    var refused = false;
    try
    {
        await db.ExecuteAsync("EXEC dbo.SetSuperAdminSalonVisibility @SalonID=@Salon, @Visible=1, @ExpectedVisible=0, @Actor=N'admin'", leaving);
    }
    catch (SqlException ex) when (ex.Number == 50045) { refused = true; }
    await db.ExecuteAsync("IF @@TRANCOUNT > 0 ROLLBACK");
    Check(refused && !await Visible(leaving.Salon), "The super admin cannot approve a salon that is being deleted");
    using (var later = NewDevice())
        Check(await later.SignIn("leaving"), "The owner can still sign in during the 7 days");
    Check(await worker.ProcessDueAsync() == 0 && await Requests() == 1, "Nothing is erased before the date");

    using (var cancel = await tablet.Send(HttpMethod.Post, Route + "/cancel"))
        Check(cancel.StatusCode == HttpStatusCode.OK && await DueDate(cancel) is null && await Visible(leaving.Salon)
            && await Requests() == 0 && !SalonServiceRules.IsClosing(db, null, leaving.Salon),
            "Cancelling shows the salon again and allows bookings");

    // A salon that was not visible stays hidden after cancelling.
    await db.ExecuteAsync("UPDATE dbo.SalonMaster SET IsVisibleToCustomers=0 WHERE SalonMasterID=@Salon", leaving);
    (await phone.Send(HttpMethod.Post, Route)).Dispose();
    (await phone.Send(HttpMethod.Post, Route + "/cancel")).Dispose();
    Check(!await Visible(leaving.Salon), "Cancelling never approves a salon that was not visible");
    await db.ExecuteAsync("UPDATE dbo.SalonMaster SET IsVisibleToCustomers=1 WHERE SalonMasterID=@Salon", leaving);

    (await phone.Send(HttpMethod.Post, Route)).Dispose();
    await MakeDue();
    using (var late = await phone.Send(HttpMethod.Post, Route + "/cancel"))
        Check(late.StatusCode == HttpStatusCode.Conflict && await Requests() == 1, "A due deletion can no longer be cancelled");

    var salonPhoto = await db.ExecuteScalarAsync<string>("SELECT ImagePath FROM dbo.SalonMaster WHERE SalonMasterID=@Salon", leaving);
    var salonPhotoFile = Path.Combine(content, salonPhoto!.TrimStart('/'));
    Check(File.Exists(salonPhotoFile), "The salon photo exists before deletion");
    Check(await worker.ProcessDueAsync() == 1 && await Requests() == 0, "The scheduled task completes the due deletion once");

    var account = await db.QuerySingleAsync("SELECT * FROM dbo.SalonOwner WHERE SalonOwnerID=@Owner", leaving);
    Check(account.OwnerName == "Deleted owner" && account.EmailAddress is null && account.PasswordHash == ""
        && account.IsActive == false && ((string)account.UserName).StartsWith("deleted "), "The owner's details are erased");
    var salon = await db.QuerySingleAsync("SELECT * FROM dbo.SalonMaster WHERE SalonMasterID=@Salon", leaving);
    Check(salon.IsActive == false && salon.IsVisibleToCustomers == false && salon.SalonAddress is null && salon.ContactNumber is null
        && salon.Pincode is null && salon.Latitude is null && salon.Longitude is null && salon.ImagePath is null,
        "The salon is closed and its contact details, map position and photo are erased");
    Check(salon.SalonName == "Leaving Salon" && salon.City == "Rasampalayam", "The salon name and city stay for booking history");
    Check(await db.ExecuteScalarAsync<int>("""
        SELECT COUNT(*) FROM dbo.HairCut_Item_List h JOIN dbo.SalonHairCutItem l ON l.HairCutItemID=h.HairCut_Item_ID
        WHERE h.HairCut_Item_ID=@Service AND h.IsDeleted=1 AND l.IsActive=0 AND l.Description IS NULL AND h.HairCut_Item_Name=N'Haircut'
        """, leaving) == 1, "Services are retired, keeping their names for old bills");
    Check(!File.Exists(salonPhotoFile) && !File.Exists(Path.Combine(servicePhotos, leaving.Image)), "Photo files are removed");
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.OwnerPushDevice WHERE SalonOwnerID=@Owner", leaving) == 0
        && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingNotification WHERE SalonMasterID=@Salon", leaving) == 0,
        "Phone-alert devices and notifications are removed");
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@booking", new { booking }) == 1
        && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Bill_Master WHERE IsDeleted=0") == 1,
        "Past bookings and bills stay");

    using (var read = await tablet.Send(HttpMethod.Get, Route))
        Check(read.StatusCode == HttpStatusCode.Unauthorized, "A signed-in device is signed out after deletion");
    using (var gone = NewDevice())
        Check(!await gone.SignIn("leaving"), "The deleted account cannot sign in");

    var other = await db.QuerySingleAsync("SELECT * FROM dbo.SalonMaster WHERE SalonMasterID=@Salon", staying);
    Check(other.IsActive == true && other.IsVisibleToCustomers == true && other.ImagePath is not null
        && File.Exists(Path.Combine(servicePhotos, staying.Image))
        && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.OwnerPushDevice WHERE SalonOwnerID=@Owner", staying) == 1,
        "The other salon is untouched");
    await Signup("leaving", "A New Salon");
    Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalonOwner WHERE UserName=N'leaving'") == 1,
        "The old username can be used again");

    Console.WriteLine($"PASS: {checks} salon-owner account deletion checks.");
}
finally
{
    if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
    await db.CloseAsync();
    SqlConnection.ClearAllPools();
    await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
    Directory.Delete(content, true);
}

sealed class Device(Uri address) : IDisposable
{
    private readonly HttpClient client = new(new HttpClientHandler { UseCookies = false }) { BaseAddress = address };
    private readonly Dictionary<string, string> cookies = new();

    public async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, bool fromApplication = true)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        if (fromApplication) request.Headers.Add("X-Salonexa-Request", "1");
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}")));
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var set))
            foreach (var header in set)
            {
                var pair = header.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) cookies.Remove(pair[0]); else cookies[pair[0]] = pair[1];
            }
        return response;
    }

    public async Task<bool> SignIn(string user)
    {
        using var response = await Send(HttpMethod.Post, "/api/Admin/login",
            JsonContent.Create(new { userName = user, password = "Str0ngPass!" }));
        return response.IsSuccessStatusCode;
    }

    public void Dispose() => client.Dispose();
}

sealed record Furnished(Guid Owner, Guid Salon, Guid Service, string Image);
