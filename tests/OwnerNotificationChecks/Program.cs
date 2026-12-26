using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln"))) root = Directory.GetParent(root)?.FullName ?? throw new Exception("Run from the API repository.");
var source = new ConfigurationBuilder().AddJsonFile(args.FirstOrDefault(arg => !arg.StartsWith("--")) ?? Path.Combine(root, "InfinityHairartsAPI", "appsettings.json")).Build();
var settings = new SqlConnectionStringBuilder(source.GetConnectionString("dbconnection"));
var host = settings.DataSource.Split('\\', ',')[0];
if (!new[] { ".", "localhost", "127.0.0.1", "(localdb)", Environment.MachineName }.Contains(host, StringComparer.OrdinalIgnoreCase))
    throw new Exception("These checks only use a disposable local SQL database.");
settings.Encrypt = SqlConnectionEncryptOption.Optional;
settings.InitialCatalog = "master";
await using var master = new SqlConnection(settings.ConnectionString);
await master.OpenAsync();
var databaseName = "SalonexaOwnerNotifications_" + Guid.NewGuid().ToString("N");
await master.ExecuteAsync($"CREATE DATABASE [{databaseName}]");
await master.ExecuteAsync($"ALTER DATABASE [{databaseName}] SET ALLOW_SNAPSHOT_ISOLATION ON");
if (args.Contains("--row-versioning"))
    await master.ExecuteAsync($"ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT ON");
settings.InitialCatalog = databaseName;
await using var db = new SqlConnection(settings.ConnectionString);
WebApplication? app = null;
try
{
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE dbo.SalonMaster(SalonMasterID uniqueidentifier PRIMARY KEY, IsActive bit NOT NULL);
        CREATE TABLE dbo.SalonOwner(SalonOwnerID uniqueidentifier PRIMARY KEY, SalonMasterID uniqueidentifier, IsActive bit);
        CREATE TABLE dbo.CustomerRegistration(CustomerID uniqueidentifier PRIMARY KEY, FirstName nvarchar(150), LastName nvarchar(150));
        CREATE TABLE dbo.SeatBookingDetails(SeatBookingDetailsID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier,
            SalonMasterID uniqueidentifier, BookingDate date, SeatCount int, BookingStatusMasterID int,
            CompletionStatus nvarchar(16) NOT NULL DEFAULT N'Pending');
        CREATE TABLE dbo.TimeAllocation(TimeAllocationID uniqueidentifier PRIMARY KEY, FullTiming time);
        CREATE TABLE dbo.CustomerTimeSelection(TimeSelectionID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier,
            SeatBookingDetailsID uniqueidentifier, TimeAllocationID uniqueidentifier);
        CREATE TABLE dbo.HairCut_Item_List(HairCut_Item_ID uniqueidentifier, HairCut_Item_Name nvarchar(150));
        CREATE TABLE dbo.HairCut_Item_Bill_Master(UniqueBillID uniqueidentifier, SeatBookingDetailsID uniqueidentifier,
            BillIDTotalAmount decimal(18,2) NULL, IsDeleted bit);
        CREATE TABLE dbo.HairCut_Item_Customer_Bill(UniqueBillID uniqueidentifier, HairCut_Item_ID uniqueidentifier, HairCut_Item_Total decimal(18,2), IsDeleted bit);
        CREATE TABLE dbo.HairCut_Item_Bill_Master_Primary(UniqueBillID uniqueidentifier, SeatBookingDetailsID uniqueidentifier, IsDeleted bit);
        """);
    var salon = Guid.NewGuid(); var otherSalon = Guid.NewGuid(); var owner = Guid.NewGuid(); var otherOwner = Guid.NewGuid();
    var colleague = Guid.NewGuid(); var customer = Guid.NewGuid(); var slot = Guid.NewGuid();
    await db.ExecuteAsync("""
        INSERT dbo.SalonMaster VALUES(@salon,1),(@otherSalon,1);
        INSERT dbo.SalonOwner VALUES(@owner,@salon,1),(@colleague,@salon,1),(@otherOwner,@otherSalon,1);
        INSERT dbo.CustomerRegistration VALUES(@customer,N'Booking',N'Customer');
        INSERT dbo.TimeAllocation VALUES(@slot,'15:30');
        INSERT dbo.SeatBookingDetails(SeatBookingDetailsID,CustomerID,SalonMasterID,BookingDate,SeatCount,BookingStatusMasterID) VALUES(NEWID(),@customer,@salon,'20261106',1,2);
        """, new { salon, otherSalon, owner, colleague, otherOwner, customer, slot });
    var migration = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "OwnerBookingNotifications.sql"))
        + "\nGO\n" + await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "CustomerBookingCancel.sql"));
    async Task Migrate() {
        foreach (var batch in Regex.Split(migration, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(batch);
    }
    await Migrate(); await Migrate();
    var checks = 0;
    void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS: " + label); }
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:dbconnection"] = settings.ConnectionString,
        ["Authentication:KeyRingPath"] = Path.Combine(AppContext.BaseDirectory, "fixture-keys")
    }).Build();
    var store = new OwnerBookingNotificationStore(config);
    Check((await store.GetInboxAsync(owner, salon, default)).Items.Count == 0, "Rerunning the migration does not notify historical bookings");
    const string token = "fixture-owner-phone-token";
    const string secondToken = "fixture-second-phone-token";
    const string otherToken = "fixture-other-salon-token";
    await store.RegisterAsync(owner, token, default); await store.RegisterAsync(owner, secondToken, default);
    await store.RegisterAsync(otherOwner, otherToken, default);
    async Task<Guid> Draft() {
        var id = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT dbo.SeatBookingDetails(SeatBookingDetailsID,CustomerID,SalonMasterID,BookingDate,SeatCount,BookingStatusMasterID) VALUES(@id,@customer,@salon,'20261106',1,1);
            INSERT dbo.CustomerTimeSelection VALUES(NEWID(),@customer,@id,@slot);
            """, new { id, customer, salon, slot });
        return id;
    }
    async Task Confirm(Guid id) => await db.ExecuteAsync("UPDATE dbo.SeatBookingDetails SET BookingStatusMasterID=2 WHERE SeatBookingDetailsID=@id", new { id });
    var booking = await Draft();
    Check((await store.GetInboxAsync(owner, salon, default)).UnreadCount == 0, "Temporary seat and time selections do not notify the admin");
    // Bill lines are copied in before the booking is confirmed, so the alert can name the services and the amount.
    var beard = Guid.NewGuid(); var cut = Guid.NewGuid(); var bill = Guid.NewGuid();
    await db.ExecuteAsync("""
        INSERT dbo.HairCut_Item_List VALUES(@beard,N'Beard Trim'),(@cut,N'Haircut');
        INSERT dbo.HairCut_Item_Bill_Master VALUES(@bill,@booking,NULL,0);
        INSERT dbo.HairCut_Item_Customer_Bill VALUES(@bill,@beard,100,0),(@bill,@cut,300,0);
        """, new { beard, cut, bill, booking });
    await Confirm(booking);
    var firstInbox = await store.GetInboxAsync(owner, salon, default);
    Check(firstInbox.Items.Count == 1 && firstInbox.UnreadCount == 1 && firstInbox.Items[0].SeatBookingDetailsID == booking,
        "Booking confirmation persists a new admin inbox alert");
    Check(firstInbox.Items[0].CustomerName == "Booking Customer" && firstInbox.Items[0].StartTime == TimeSpan.FromHours(15.5),
        "The alert includes the booked customer, date, seat count and appointment time");
    Check(firstInbox.Items[0].ServiceNames == "Beard Trim, Haircut" && firstInbox.Items[0].ServiceCount == 2 && firstInbox.Items[0].TotalAmount == 400m,
        "The alert records the booked services and the total amount");
    Check(OwnerBookingText.Body("Ganeshan", "Beard Trim", 1, 100m, new DateTime(2026, 11, 6), TimeSpan.FromHours(18), 1, new DateTime(2026, 11, 6))
            == "Ganeshan booked Beard Trim, 6:00 PM · ₹100"
        && OwnerBookingText.Body("Ganeshan", "Beard Trim, Haircut", 2, 400m, new DateTime(2026, 11, 7), TimeSpan.FromHours(18), 1, new DateTime(2026, 11, 6))
            == "Ganeshan booked Beard Trim & Haircut, 7 Nov, 6:00 PM · ₹400"
        && OwnerBookingText.Body("Ganeshan", "A, B, C", 3, 90.5m, new DateTime(2026, 11, 6), null, 1, new DateTime(2026, 11, 6))
            == "Ganeshan booked A +2 more · ₹90.5"
        && OwnerBookingText.Body("Ganeshan", null, null, null, new DateTime(2026, 11, 6), TimeSpan.FromHours(18), 2, new DateTime(2026, 11, 6))
            == "Ganeshan booked 2 seat(s), 6:00 PM",
        "The alert text reads as the owner's new-booking message, with a short form for older bookings");
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingPushDelivery") == 2, "Only the matching salon's two phones receive queued pushes");
    await Confirm(booking);
    Check((await store.GetInboxAsync(owner, salon, default)).Items.Count == 1, "Repeated confirmation does not create duplicate alerts");
    var rolledBack = await Draft();
    await using (var tx = await db.BeginTransactionAsync()) {
        await db.ExecuteAsync("UPDATE dbo.SeatBookingDetails SET BookingStatusMasterID=2 WHERE SeatBookingDetailsID=@rolledBack", new { rolledBack }, tx);
        await tx.RollbackAsync();
    }
    Check((await store.GetInboxAsync(owner, salon, default)).Items.Count == 1, "A rolled-back checkout rolls back its inbox alert and push outbox");
    Check((await store.GetInboxAsync(otherOwner, otherSalon, default)).Items.Count == 0
        && (await store.GetInboxAsync(otherOwner, salon, default)).Items.Count == 0, "Other salon owners cannot read the booking notification");
    await store.ReadAsync(owner, salon, firstInbox.Items[0].NotificationID, default);
    var secondBooking = await Draft(); await Confirm(secondBooking);
    Check((await store.GetInboxAsync(owner, salon, default)).UnreadCount == 1, "Marking the displayed batch read preserves subsequent new bookings");
    Check((await store.GetInboxAsync(colleague, salon, default)).UnreadCount == 2, "Read state belongs to each owner separately");
    var beforeRefresh = await db.QuerySingleAsync<Guid>("SELECT BindingID FROM dbo.OwnerPushDevice WHERE DeviceToken=@token", new { token });
    await store.RegisterAsync(owner, token, default);
    Check(await db.QuerySingleAsync<Guid>("SELECT BindingID FROM dbo.OwnerPushDevice WHERE DeviceToken=@token", new { token }) == beforeRefresh,
        "Refreshing registration preserves the current device binding and pending deliveries");
    Task<string> VoiceOf(string device) => db.QuerySingleAsync<string>("SELECT Voice FROM dbo.OwnerPushDevice WHERE DeviceToken=@device", new { device });
    await store.RegisterAsync(owner, secondToken, default, "female");
    Check(await VoiceOf(token) == "male" && await VoiceOf(secondToken) == "female", "Each phone keeps its own alert voice, male unless chosen");
    await using (var transaction = (SqlTransaction)await db.BeginTransactionAsync()) {
        var claim = (await db.QueryAsync<OwnerBookingPushDelivery>("dbo.ClaimOwnerBookingPush",
            new { LeaseID = Guid.NewGuid() }, transaction, commandType: CommandType.StoredProcedure)).ToList();
        Check(claim.Count > 0 && claim.All(delivery => delivery.Voice == (delivery.DeviceToken == secondToken ? "female" : "male")),
            "Queued pushes carry the voice chosen on the receiving phone");
        await transaction.RollbackAsync();
    }
    Check(OwnerBookingText.Alert("Booked", "male") == ("owner_bookings_bell_v2", "new_booking_bell")
        && OwnerBookingText.Alert("Booked", "female") == ("owner_bookings_bell_female_v2", "new_booking_bell_female")
        && OwnerBookingText.Alert("Cancelled", null) == ("owner_booking_cancelled_voice_v2", "booking_cancelled_voice")
        && OwnerBookingText.Alert("Cancelled", "female") == ("owner_booking_cancelled_voice_female_v2", "booking_cancelled_voice_female"),
        "Each voice and kind of alert has its own channel and sound");
    await store.RegisterAsync(owner, secondToken, default);
    Check(await VoiceOf(secondToken) == "male", "A registration without a voice, from an older app, uses the male voice");
    foreach (var isolation in new[] { IsolationLevel.ReadUncommitted, IsolationLevel.RepeatableRead, IsolationLevel.Serializable, IsolationLevel.Snapshot })
    {
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(isolation);
        var claim = (await db.QueryAsync<OwnerBookingPushDelivery>("dbo.ClaimOwnerBookingPush",
            new { LeaseID = Guid.NewGuid() }, transaction, commandType: CommandType.StoredProcedure)).ToList();
        Check(claim.Count == 4 && claim.All(delivery => delivery.LeaseID != Guid.Empty),
            $"Claiming works with inherited {isolation} isolation (row versioning: {args.Contains("--row-versioning")})");
        await transaction.RollbackAsync();
    }
    var leased = await store.ClaimAsync(default);
    Check(leased.Count == 4 && leased.All(d => d.SalonMasterID == salon && d.DeviceToken != otherToken), "The worker leases only matching salon deliveries");
    Check((await store.ClaimAsync(default)).Count == 0, "Another worker cannot claim a live delivery lease");
    var first = leased[0]; var realLease = first.LeaseID; first.LeaseID = Guid.NewGuid();
    await store.FinishAsync(first, true, false, null, default); first.LeaseID = realLease;
    Check(await db.QuerySingleAsync<string>("SELECT Status FROM dbo.OwnerBookingPushDelivery WHERE DeliveryID=@DeliveryID", first) == "Sending",
        "A stale worker cannot acknowledge another worker's lease");
    foreach (var delivery in leased) await store.FinishAsync(delivery, true, false, null, default);
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingPushDelivery WHERE Status='Sent'") == 4, "Successful pushes are acknowledged per phone");
    var retryBooking = await Draft(); await Confirm(retryBooking);
    var sender = new FixturePushSender { Fail = true };
    var worker = new OwnerBookingPushWorker(store, sender, NullLogger<OwnerBookingPushWorker>.Instance);
    await worker.ProcessPendingAsync(default);
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingPushDelivery WHERE Status='Pending' AND AttemptCount=1") == 2,
        "Push service failures persist retryable per-device deliveries");
    await db.ExecuteAsync("UPDATE dbo.OwnerBookingPushDelivery SET NextAttemptUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE Status='Pending'");
    sender.Fail = false; await worker.ProcessPendingAsync(default);
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingPushDelivery WHERE Status='Sent'") == 6, "Queued retries succeed without losing the inbox alert");
    var reboundBooking = await Draft(); await Confirm(reboundBooking);
    await store.RegisterAsync(otherOwner, token, default);
    var rebound = await store.ClaimAsync(default);
    Check(rebound.Count == 1 && rebound.All(d => d.DeviceToken == secondToken), "Reassigning a phone cancels the previous owner's queued customer details");
    await store.FinishAsync(rebound[0], false, true, "Unregistered", default);
    Check(!await db.QuerySingleAsync<bool>("SELECT IsActive FROM dbo.OwnerPushDevice WHERE DeviceToken=@secondToken", new { secondToken }), "Invalid Firebase tokens are deactivated");
    await store.RegisterAsync(owner, secondToken, default);
    var expireBooking = await Draft(); await Confirm(expireBooking);
    var expired = (await store.ClaimAsync(default)).Single();
    await db.ExecuteAsync("UPDATE dbo.OwnerBookingPushDelivery SET LeaseUntilUtc=DATEADD(minute,-1,SYSUTCDATETIME()) WHERE DeliveryID=@DeliveryID", expired);
    var recovered = (await store.ClaimAsync(default)).Single();
    Check(recovered.DeliveryID == expired.DeliveryID && recovered.LeaseID != expired.LeaseID, "A crashed worker's expired lease is recoverable");
    await store.FinishAsync(expired, true, false, null, default);
    Check(await db.QuerySingleAsync<string>("SELECT Status FROM dbo.OwnerBookingPushDelivery WHERE DeliveryID=@DeliveryID", expired) == "Sending", "A recovered delivery ignores the old worker's late acknowledgment");
    await store.FinishAsync(recovered, true, false, null, default);

    var owners = new FixtureOwners(owner, salon, otherOwner, otherSalon);
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development" });
    builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration.AddConfiguration(config);
    builder.Services.AddHttpContextAccessor(); builder.Services.AddDistributedMemoryCache(); builder.Services.AddSession();
    builder.Services.AddSingleton<ISalonOwnerAuthenticationService>(owners);
    builder.Services.AddSalonOwnerPersistentSignIn(builder.Configuration, builder.Environment);
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    builder.Services.AddSingleton(store); builder.Services.AddScoped<SalonOwnerDashboardService>(); builder.Services.AddScoped<BookingQrService>();
    builder.Services.AddControllers().AddApplicationPart(typeof(OwnerBookingNotificationsController).Assembly);
    app = builder.Build();
    app.Use(async (context, next) => { context.Request.Scheme = "https"; await next(context); });
    app.UseSession(); app.UseMiddleware<SalonOwnerSessionMiddleware>(); app.MapControllers();
    app.MapPost("/fixture/login/{id:guid}", async (Guid id, HttpContext context, SalonOwnerPersistentSignIn signIn) => {
        await signIn.SignInAsync(context, (await owners.GetActiveSessionOwnerAsync(id, default))!); return Results.NoContent();
    });
    app.MapPost("/fixture/legacy", (HttpContext context) => {
        context.Session.SetString("SalonOwnerID", owner.ToString()); context.Session.SetString("SalonMasterID", salon.ToString()); return Results.NoContent();
    });
    await app.StartAsync();
    using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
    };
    var origin = new Uri("https://localhost"); var jar = new CookieContainer();
    async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, bool header = true) {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(origin));
        if (header) request.Headers.Add("X-Salonexa-Request", "1");
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values)) foreach (var value in values) jar.SetCookies(origin, value);
        return response;
    }
    const string api = "/api/Admin/notifications";
    using (var response = await Send(HttpMethod.Get, api)) Check(response.StatusCode == HttpStatusCode.Unauthorized, "Anonymous callers cannot read owner booking alerts");
    using (var response = await Send(HttpMethod.Post, "/fixture/legacy")) Check(response.IsSuccessStatusCode, "Legacy session fixture starts");
    using (var response = await Send(HttpMethod.Get, api)) Check(response.StatusCode == HttpStatusCode.Unauthorized, "Unvalidated session IDs do not authorize notifications");
    using (var response = await Send(HttpMethod.Post, "/fixture/login/" + owner)) Check(response.IsSuccessStatusCode, "The owner can authenticate using the protected owner ticket");
    using (var response = await Send(HttpMethod.Get, api)) {
        var inbox = await response.Content.ReadFromJsonAsync<OwnerBookingInbox>();
        Check(response.IsSuccessStatusCode && inbox!.Items.All(n => n.SalonMasterID == salon), "The HTTP inbox uses the authenticated owner's salon");
        Check(response.Headers.CacheControl?.NoStore == true, "Customer details are not cacheable");
    }
    using (var response = await Send(HttpMethod.Post, api + "/register-device", new { token = "fixture-api-phone-token" }, header: false))
        Check(response.StatusCode == HttpStatusCode.Forbidden, "Notification writes require the application's CSRF header");
    using (var response = await Send(HttpMethod.Post, api + "/register-device", new { token = "bad" })) Check(response.StatusCode == HttpStatusCode.BadRequest, "Invalid phone tokens are rejected");
    using (var response = await Send(HttpMethod.Post, api + "/register-device", new { token = "fixture-web-push-token", platform = "web" })) Check(response.StatusCode == HttpStatusCode.BadRequest, "Only Android and iPhone tokens are accepted");
    using (var response = await Send(HttpMethod.Post, api + "/register-device", new { token = "fixture-iphone-push-token", platform = "ios", voice = "female" }))
        Check(response.IsSuccessStatusCode && await db.QuerySingleAsync<Guid>("SELECT SalonOwnerID FROM dbo.OwnerPushDevice WHERE DeviceToken='fixture-iphone-push-token'") == owner, "An iPhone registers for the owner's booking alerts");
    using (var response = await Send(HttpMethod.Post, api + "/register-device", new { token = "fixture-api-phone-token", ownerID = otherOwner }))
        Check(response.IsSuccessStatusCode && await db.QuerySingleAsync<Guid>("SELECT SalonOwnerID FROM dbo.OwnerPushDevice WHERE DeviceToken='fixture-api-phone-token'") == owner,
            "Browser-supplied owner IDs cannot redirect phone registration");
    using (var response = await Send(HttpMethod.Post, api + "/read", new { throughID = -1 })) Check(response.StatusCode == HttpStatusCode.BadRequest, "Invalid read cursors are rejected");
    using (var response = await Send(HttpMethod.Post, "/api/Admin/logout", new { pushToken = "fixture-api-phone-token" }))
        Check(response.IsSuccessStatusCode && !await db.QuerySingleAsync<bool>("SELECT IsActive FROM dbo.OwnerPushDevice WHERE DeviceToken='fixture-api-phone-token'"), "Online sign-out revokes the phone token");
    using (var response = await Send(HttpMethod.Get, api)) Check(response.StatusCode == HttpStatusCode.Unauthorized, "Signed-out owners cannot restore the inbox");
    // --- A customer cancelling their own upcoming booking ---
    var morning = new DateTime(2026, 11, 6, 10, 0, 0);
    async Task<string> Cancel(Guid id, Guid who, DateTime now) =>
        await db.QuerySingleAsync<string>("dbo.CancelCustomerBooking",
            new { CustomerID = who, SeatBookingDetailsID = id, NowLocal = now, MinimumMinutes = 0 }, commandType: CommandType.StoredProcedure);
    async Task Bill(Guid id) {
        var line = Guid.NewGuid(); var bill = Guid.NewGuid(); var item = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT dbo.HairCut_Item_List VALUES(@item,N'Beard Trim');
            INSERT dbo.HairCut_Item_Bill_Master VALUES(@bill,@id,NULL,0);
            INSERT dbo.HairCut_Item_Customer_Bill VALUES(@bill,@item,100,0);
            """, new { item, bill, id });
    }
    var cancelled = await Draft(); await Bill(cancelled); await Confirm(cancelled);
    Check(await Cancel(cancelled, Guid.NewGuid(), morning) == "NotFound", "Another customer cannot cancel the booking");
    Check(await Cancel(cancelled, customer, new DateTime(2026, 11, 6, 15, 30, 0)) == "TooLate", "A booking whose time has started cannot be cancelled");
    Check(await Cancel(cancelled, customer, new DateTime(2026, 11, 6, 16, 0, 0)) == "TooLate", "A booking that is already over cannot be cancelled");
    Check(await db.QuerySingleAsync<int>("SELECT BookingStatusMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@cancelled", new { cancelled }) == 2,
        "A refused cancellation leaves the booking confirmed");
    await store.RegisterAsync(owner, "fixture-cancel-phone-token", default);
    var alertsBefore = (await store.GetInboxAsync(owner, salon, default)).Items.Count;
    Check(await Cancel(cancelled, customer, new DateTime(2026, 11, 6, 15, 29, 0)) == "Cancelled", "The customer can cancel an upcoming booking right up to its start time");
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.CustomerTimeSelection WHERE SeatBookingDetailsID=@cancelled", new { cancelled }) == 0
        && await db.QuerySingleAsync<int>("SELECT BookingStatusMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@cancelled", new { cancelled }) == 1
        && await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Bill_Master WHERE SeatBookingDetailsID=@cancelled AND IsDeleted=0", new { cancelled }) == 0,
        "Cancelling frees the times, retires the bill and reopens the booking");
    Check(await Cancel(cancelled, customer, morning) == "NotFound", "A booking cannot be cancelled twice");
    var inboxAfter = await store.GetInboxAsync(owner, salon, default);
    var cancelNote = inboxAfter.Items.FirstOrDefault(item => item.SeatBookingDetailsID == cancelled && item.Kind == "Cancelled");
    Check(inboxAfter.Items.Count == alertsBefore + 1 && cancelNote is { ServiceNames: "Beard Trim", TotalAmount: 100m, StartTime: { } t } && t == TimeSpan.FromHours(15.5),
        "The salon owner gets a cancellation alert with the service, amount and time");
    Check(OwnerBookingText.Body("Ganeshan", "Beard Trim", 1, 100m, new DateTime(2026, 11, 6), TimeSpan.FromHours(18), 1, new DateTime(2026, 11, 6), "Cancelled")
        == "Ganeshan cancelled Beard Trim, 6:00 PM · ₹100" && OwnerBookingText.TitleFor("Cancelled") == "Booking Cancelled",
        "The cancellation alert reads as the owner's message");
    var cancelDeliveries = await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerBookingPushDelivery d JOIN dbo.OwnerBookingNotification n ON n.NotificationID=d.NotificationID WHERE n.Kind='Cancelled'");
    var activePhones = await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.OwnerPushDevice p JOIN dbo.SalonOwner o ON o.SalonOwnerID=p.SalonOwnerID WHERE p.IsActive=1 AND o.IsActive=1 AND o.SalonMasterID=@salon", new { salon });
    Check(cancelDeliveries == activePhones && activePhones > 0, $"The cancellation is queued to each of the salon's phones (found {cancelDeliveries}; phones {activePhones})");
    // The same booking row is reused when the customer books again, and the owner must hear about that too.
    await db.ExecuteAsync("INSERT dbo.CustomerTimeSelection VALUES(NEWID(),@customer,@cancelled,@slot)", new { customer, cancelled, slot });
    await Bill(cancelled); await Confirm(cancelled);
    var rebooked = (await store.GetInboxAsync(owner, salon, default)).Items.Count(item => item.SeatBookingDetailsID == cancelled);
    Check(rebooked == 3, "Booking again after a cancellation alerts the owner again");
    Console.WriteLine($"Passed {checks} owner booking SQL/HTTP/worker checks. No live pushes were sent.");
}
finally
{
    if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
    await db.CloseAsync(); SqlConnection.ClearPool(db);
    await master.ExecuteAsync($"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}]");
}

sealed class FixturePushSender : IOwnerBookingPushSender
{
    public bool IsConfigured => true;
    public bool Fail;
    public Task<PushSendResult> SendOwnerBookingAsync(OwnerBookingPushDelivery delivery, CancellationToken cancellationToken) =>
        Task.FromResult(new PushSendResult(Fail ? 0 : 1, [], Fail ? ["Fixture temporary failure"] : []));
}
sealed class FixtureOwners(Guid owner, Guid salon, Guid otherOwner, Guid otherSalon) : ISalonOwnerAuthenticationService
{
    public Task<SalonOwnerLoginResponse?> GetActiveSessionOwnerAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(id == owner || id == otherOwner ? new SalonOwnerLoginResponse {
            SalonOwnerID = id, SalonMasterID = id == owner ? salon : otherSalon, AuthenticationStamp = "fixture-password-version",
            OwnerName = "Fixture owner", UserName = "fixture-owner", SalonName = "Fixture salon"
        } : null);
    public Task<SalonOwnerLoginResponse?> AuthenticateAsync(SalonOwnerLoginRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<SalonOwnerLoginResponse> InitializeAsync(InitializeSalonOwnerRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
}
