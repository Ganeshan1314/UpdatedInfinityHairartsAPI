using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;

// Each salon shows and books only its own services (Database/CustomerSalonServices.sql).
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
var database = "SalonexaSalonServiceChecks_" + Guid.NewGuid().ToString("N");
await master.ExecuteAsync($"CREATE DATABASE [{database}]");
// The live server is SQL Server 2016: refuse any syntax newer than its level in these checks.
await master.ExecuteAsync($"ALTER DATABASE [{database}] SET COMPATIBILITY_LEVEL = 130");
settings.InitialCatalog = database;
await using var db = new SqlConnection(settings.ConnectionString);
var checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}
async Task RunScript(string path)
{
    var text = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", path));
    foreach (var batch in Regex.Split(text, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(batch);
}
try
{
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE dbo.SalonMaster(SalonMasterID uniqueidentifier PRIMARY KEY, SalonName nvarchar(200) NOT NULL,
            IsActive bit NOT NULL, IsVisibleToCustomers bit NOT NULL);
        CREATE TABLE dbo.HairCut_GroupMaster(HairCutItemGroupMaster_ID uniqueidentifier PRIMARY KEY, HairCutItemGroup nvarchar(80), OrderID int);
        CREATE TABLE dbo.HairCut_Item_List(HairCut_Item_ID uniqueidentifier, HairCut_Item_Code int, HairCut_Item_Name nvarchar(150),
            HairCut_Item_Price decimal(10,2), HairCut_Item_Quantity nvarchar(10), HairCut_Item_CGST decimal(10,2),
            HairCut_Item_SGST decimal(10,2), HairCut_Item_Taxable decimal(10,2), HairCutItemImage nvarchar(200),
            HairCutItemImageSystemPath nvarchar(300), HairCutItemImageS3Path nvarchar(300), HairCutItemGroupMaster_ID uniqueidentifier,
            Created_Date datetime, Created_By uniqueidentifier, IsDeleted bit NULL);
        CREATE TABLE dbo.TimeAllocation(TimeAllocationID uniqueidentifier PRIMARY KEY, FullTiming time, IsDeleted bit DEFAULT 0, BookingAvailableStatus bit DEFAULT 1);
        CREATE TABLE dbo.SalonOwner(SalonOwnerID uniqueidentifier PRIMARY KEY, SalonMasterID uniqueidentifier, IsActive bit);
        CREATE TABLE dbo.SeatBookingDetails(SeatBookingDetailsID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier, SalonMasterID uniqueidentifier,
            BookingDate date, SeatCount int, BookingStatusMasterID int, ReservationVersion bigint DEFAULT 0, CreatedOn datetime DEFAULT GETDATE());
        CREATE TABLE dbo.CustomerTimeSelection(TimeSelectionID uniqueidentifier PRIMARY KEY DEFAULT NEWID(), CustomerID uniqueidentifier,
            SeatBookingDetailsID uniqueidentifier, TimeAllocationID uniqueidentifier, CreatedOn datetime DEFAULT GETDATE());
        """);
    foreach (var suffix in new[] { "", "_Primary" })
        await db.ExecuteAsync($"""
            CREATE TABLE dbo.HairCut_Item_Bill_Master{suffix}(UniqueBillID uniqueidentifier, SeatBookingDetailsID uniqueidentifier,
                CreatedDate datetime DEFAULT GETDATE(), CreatedBy uniqueidentifier, IsDeleted bit NULL);
            CREATE TABLE dbo.HairCut_Item_Customer_Bill{suffix}(UniqueBillID uniqueidentifier, HairCut_Item_ID uniqueidentifier,
                HairCut_Item_Total decimal(10,2), Created_By uniqueidentifier);
            """);
    await db.ExecuteAsync("CREATE PROCEDURE dbo.SelectInsertPrimaryToConstant @UniqueBillID uniqueidentifier AS INSERT dbo.HairCut_Item_Bill_Master(UniqueBillID,SeatBookingDetailsID,CreatedBy) SELECT UniqueBillID,SeatBookingDetailsID,CreatedBy FROM dbo.HairCut_Item_Bill_Master_Primary WHERE UniqueBillID=@UniqueBillID;");
    await db.ExecuteAsync("CREATE PROCEDURE dbo.updateBookingStatus @SeatBookingDetailsID uniqueidentifier,@CustomerID uniqueidentifier,@BookingStatusMasterID int AS UPDATE dbo.SeatBookingDetails SET BookingStatusMasterID=@BookingStatusMasterID WHERE SeatBookingDetailsID=@SeatBookingDetailsID AND CustomerID=@CustomerID;");
    await db.ExecuteAsync("CREATE PROCEDURE dbo.deleteClientSideCartItemsByBill @UniqueBillID uniqueidentifier,@CustomerID uniqueidentifier AS DELETE dbo.HairCut_Item_Customer_Bill_Primary WHERE UniqueBillID=@UniqueBillID AND Created_By=@CustomerID;");
    await RunScript("SalonTimingAvailability.sql");
    await RunScript("ServiceCatalog.sql");

    var salonA = Guid.NewGuid(); var salonB = Guid.NewGuid(); var hidden = Guid.NewGuid(); var closed = Guid.NewGuid(); var empty = Guid.NewGuid();
    await db.ExecuteAsync("""
        INSERT dbo.SalonMaster VALUES(@salonA,N'Salon A',1,1),(@salonB,N'Salon B',1,1),(@hidden,N'Not approved',1,0),
            (@closed,N'Closed',0,1),(@empty,N'No services',1,1);
        """, new { salonA, salonB, hidden, closed, empty });
    var group = Guid.NewGuid();
    await db.ExecuteAsync("INSERT dbo.HairCut_GroupMaster VALUES(@group,N'Hair Cut',2)", new { group });
    var code = 0;
    async Task<Guid> Service(Guid? salon, string name, decimal price, bool active = true, bool? deleted = false)
    {
        var id = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT dbo.HairCut_Item_List(HairCut_Item_ID,HairCut_Item_Code,HairCut_Item_Name,HairCut_Item_Price,HairCutItemImage,
                HairCutItemGroupMaster_ID,IsDeleted) VALUES(@id,@code,@name,@price,N'photo.jpg',@group,@deleted)
            """, new { id, code = ++code, name, price, group, deleted });
        return id;
    }
    // Linked after the "before the script" checks, which run without the link table.
    var savingA = await Service(salonA, "Saving", 120);
    var savingB = await Service(salonB, "Saving", 150);
    var inactiveA = await Service(salonA, "Old trim", 90, active: false);
    var deletedA = await Service(salonA, "Removed", 80, deleted: true);
    var legacyA = await Service(salonA, "Legacy null flag", 200, deleted: null);
    var hiddenService = await Service(hidden, "Hidden salon cut", 100);
    var closedService = await Service(closed, "Closed salon cut", 100);
    var unlinked = await Service(null, "Unlinked", 70);
    var everything = new[] { savingA, savingB, inactiveA, deletedA, legacyA, hiddenService, closedService, unlinked }.ToHashSet();

    var legacy = new System.Data.SqlClient.SqlConnectionStringBuilder
    {
        DataSource = settings.DataSource, InitialCatalog = database, IntegratedSecurity = true, Encrypt = false, TrustServerCertificate = true
    };
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:dbconnection"] = legacy.ConnectionString,
        ["ShowCustomerImage"] = "/Images/HairCutItemListImages/"
    }).Build();

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration.AddConfiguration(config);
    builder.Services.AddControllers().AddApplicationPart(typeof(AdminController).Assembly);
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<SalonOwnerAuthenticationService>();
    builder.Services.AddScoped<ISalonOwnerAuthenticationService>(services => services.GetRequiredService<SalonOwnerAuthenticationService>());
    builder.Services.AddScoped<SalonOwnerPersistentSignIn>();
    builder.Services.AddScoped<SalonOwnerDashboardService>();
    builder.Services.AddScoped<BookingQrService>();
    await using var app = builder.Build();
    app.MapControllers();
    await app.StartAsync();
    using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
    async Task<(Guid Id, string Name, decimal Price)[]> Listed(Guid? salon)
    {
        using var response = await http.PostAsJsonAsync("/api/Admin/GetListHairCutTpyes" + (salon is null ? "" : $"?salonMasterID={salon}"), "");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (body.GetProperty("item1").GetString() != "Success") throw new Exception("Service list failed: " + body);
        return body.GetProperty("item2").EnumerateArray().Select(item => (item.GetProperty("HairCut_Item_ID").GetGuid(),
            item.GetProperty("HairCut_Item_Name").GetString()!, item.GetProperty("HairCut_Item_Price").GetDecimal())).ToArray();
    }
    bool Same((Guid Id, string Name, decimal Price)[] list, params Guid[] ids) => list.Select(item => item.Id).ToHashSet().SetEquals(ids) && list.Length == ids.Length;

    // ----- A booking waiting on the Cart page. -----
    var timings = new SalonTimingAvailability(config);
    var slots = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();
    for (var i = 0; i < slots.Length; i++)
        await db.ExecuteAsync("INSERT dbo.TimeAllocation VALUES(@id,@time,0,1)", new { id = slots[i], time = TimeSpan.FromMinutes(8 * 60 + i * 15) });
    foreach (var where in new[] { salonA, salonB })
    {
        var owner = Guid.NewGuid();
        await db.ExecuteAsync("INSERT dbo.SalonOwner VALUES(@owner,@where,1)", new { owner, where });
        await timings.SaveAsync(owner, where, 0, slots, default);
    }
    var date = CustomerBookingRules.Today.AddDays(1);
    if (date.DayOfWeek == DayOfWeek.Friday) date = date.AddDays(1);
    var reservations = new CustomerReservationStore(config);
    var nextSlot = 0;
    async Task<(string Result, bool Confirmed, Guid Booking, Guid Customer)> Book(Guid where, params Guid[] services)
    {
        var customer = Guid.NewGuid(); var booking = Guid.NewGuid(); var bill = Guid.NewGuid(); var slot = slots[nextSlot++];
        await db.ExecuteAsync("""
            INSERT dbo.SeatBookingDetails(SeatBookingDetailsID,CustomerID,SalonMasterID,BookingDate,SeatCount,BookingStatusMasterID)
            VALUES(@booking,@customer,@where,@date,1,1);
            INSERT dbo.CustomerTimeSelection(CustomerID,SeatBookingDetailsID,TimeAllocationID) VALUES(@customer,@booking,@slot);
            INSERT dbo.HairCut_Item_Bill_Master_Primary(UniqueBillID,SeatBookingDetailsID,CreatedBy) VALUES(@bill,@booking,@customer);
            """, new { booking, customer, where, date, bill, slot });
        foreach (var service in services)
            await db.ExecuteAsync("INSERT dbo.HairCut_Item_Customer_Bill_Primary VALUES(@bill,@service,100,@customer)", new { bill, service, customer });
        var result = reservations.Checkout(customer, bill, new AppoinmentModal.ReviewTimeSelectionRequest
        {
            SeatBookingDetailsID = booking, Version = 0, BookingDate = date.ToString("yyyy-MM-dd"), TimeAllocationIDs = [slot]
        }).Item1;
        var status = await db.QuerySingleAsync<int>("SELECT BookingStatusMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@booking", new { booking });
        var bills = await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Bill_Master WHERE UniqueBillID=@bill", new { bill });
        return (result, status == 2 || bills > 0, booking, customer);
    }

    // ----- Before the script: the published API must behave as it does today. -----
    Check(!SalonServiceRules.IsInstalled(db), "Nothing is restricted before the script runs");
    Check(Same(await Listed(null), everything.ToArray()), "Before the script, a request without a salon lists every service");
    Check(Same(await Listed(salonA), everything.ToArray()), "Before the script, a request with a salon also lists every service");
    var early = await Book(salonB, savingA);
    Check(early is { Result: "Success", Confirmed: true }, "Before the script, confirmation is unchanged");

    // ----- Install the script. -----
    var blocked = false;
    try { await RunScript("CustomerSalonServices.sql"); }
    catch (SqlException error) when (error.Number == 50020) { blocked = true; }
    await db.ExecuteAsync("IF @@TRANCOUNT > 0 ROLLBACK");
    Check(blocked && !SalonServiceRules.IsInstalled(db), "Without the salon link table the script stops and installs nothing");
    await db.ExecuteAsync("CREATE TABLE dbo.SalonHairCutItem(HairCutItemID uniqueidentifier PRIMARY KEY, SalonMasterID uniqueidentifier NOT NULL, IsActive bit NOT NULL)");
    foreach (var (id, salon, active) in new[] { (savingA, salonA, true), (savingB, salonB, true), (inactiveA, salonA, false),
        (deletedA, salonA, true), (legacyA, salonA, true), (hiddenService, hidden, true), (closedService, closed, true) })
        await db.ExecuteAsync("INSERT dbo.SalonHairCutItem VALUES(@id,@salon,@active)", new { id, salon, active });
    await RunScript("CustomerSalonServices.sql");
    await RunScript("CustomerSalonServices.sql");
    Check(SalonServiceRules.IsInstalled(db), "The script installs, and can be run again");

    // The full list saved under Salon A's key is refreshed once it is older than 20 seconds.
    await Task.Delay(TimeSpan.FromSeconds(21));
    var listA = await Listed(salonA);
    Check(Same(listA, savingA, legacyA), "Salon A lists only its own active services, including a NULL deleted flag");
    var listB = await Listed(salonB);
    Check(Same(listB, savingB), "Salon B lists only its own service");
    Check(listA.Single(item => item.Name == "Saving").Price == 120 && listB.Single().Price == 150, "The same name keeps each salon's own price");
    Check(listA.Select(item => item.Price).SequenceEqual(listA.Select(item => item.Price).Order()), "A salon's list is sorted by price");
    Check(Same(await Listed(hidden)) && Same(await Listed(closed)) && Same(await Listed(empty)) && Same(await Listed(Guid.NewGuid())),
        "Unapproved, closed, empty and unknown salons list nothing");
    Check(Same(await Listed(null), everything.ToArray()), "An older app, sending no salon, still gets every service");
    Check(Same(await Listed(Guid.Empty), everything.ToArray()), "An empty salon ID is treated as no salon");

    // ----- Confirmation. -----
    Check(await Book(salonA, savingA) is { Result: "Success", Confirmed: true }, "A salon's own service is confirmed");
    Check(await Book(salonB, savingB) is { Result: "Success", Confirmed: true }, "The same name at the other salon is confirmed with its own service");
    foreach (var (where, service, label) in new[] {
        (salonB, savingA, "another salon's service"), (salonA, inactiveA, "an inactive service"),
        (salonA, deletedA, "a deleted service"), (salonA, unlinked, "a service linked to no salon"),
        (hidden, hiddenService, "a service at an unapproved salon") })
    {
        if (where == hidden) await db.ExecuteAsync("UPDATE dbo.SalonMaster SET IsVisibleToCustomers=1 WHERE SalonMasterID=@hidden", new { hidden });
        if (where == hidden)
        {
            var hiddenOwner = Guid.NewGuid();
            await db.ExecuteAsync("INSERT dbo.SalonOwner VALUES(@hiddenOwner,@hidden,1)", new { hiddenOwner, hidden });
            await timings.SaveAsync(hiddenOwner, hidden, 0, slots, default);
            await db.ExecuteAsync("UPDATE dbo.SalonMaster SET IsVisibleToCustomers=0 WHERE SalonMasterID=@hidden", new { hidden });
        }
        var refused = await Book(where, service);
        Check(refused is { Result: SalonServiceRules.ServiceUnavailable, Confirmed: false }, $"Confirmation refuses {label}, and saves nothing (was {refused.Result})");
    }
    Check(await Book(salonA, savingA, savingB) is { Result: SalonServiceRules.ServiceUnavailable, Confirmed: false },
        "One wrong line refuses the whole booking");

    // ----- Adding to the cart. -----
    var draft = await Book(salonB, savingA); // refused above, so it is still a draft at Salon B
    string AddToCart(Guid service)
    {
        var context = new DefaultHttpContext { Session = new MemorySession() };
        context.Session.SetString("CustomerID", draft.Customer.ToString());
        context.Session.SetString("SeatBookingDetailsID", draft.Booking.ToString());
        return new AppoinmentService(new HttpContextAccessor { HttpContext = context }, config)
            .AddtoCartHairCutItem(new AppoinmentModal.AddtoCartModal { HairCut_Item_ID = service, seatCount = 1 }).Item1;
    }
    var before = await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary");
    Check(AddToCart(savingA) == SalonServiceRules.ServiceUnavailable, "Adding another salon's service to the cart is refused");
    Check(await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary") == before, "A refused add leaves the cart as it was");
    // The older cart procedures are not recreated here, so an allowed add goes on and fails later.
    Check(AddToCart(savingB) != SalonServiceRules.ServiceUnavailable, "The salon's own service passes the cart check");

    // ----- Each booking names its own salon: bookings, tickets and reminders. -----
    var nameCustomer = Guid.NewGuid(); var atA = Guid.NewGuid(); var atB = Guid.NewGuid(); var noSalon = Guid.NewGuid();
    await db.ExecuteAsync("""
        INSERT dbo.SeatBookingDetails(SeatBookingDetailsID,CustomerID,SalonMasterID,BookingDate,SeatCount,BookingStatusMasterID)
        VALUES(@atA,@nameCustomer,@salonA,@date,1,2),(@atB,@nameCustomer,@salonB,@date,1,2),(@noSalon,@nameCustomer,NULL,@date,1,2);
        """, new { atA, atB, noSalon, nameCustomer, salonA, salonB, date });
    var names = BookingSalonNames.Load(db, [atA, atB, noSalon, Guid.NewGuid()]);
    Check(names.Count == 2 && names[atA].SalonName == "Salon A" && names[atB].SalonName == "Salon B"
        && names[atA].SalonMasterID == salonA && names[atB].SalonMasterID == salonB,
        "Each booking is matched to its own salon, and a booking with no salon gets no name");
    Check((await BookingSalonNames.LoadAsync(db, [atA, atB])).Count == 2 && BookingSalonNames.Load(db, []).Count == 0,
        "The same names load asynchronously, and an empty list asks nothing");
    await db.ExecuteAsync("CREATE PROCEDURE dbo.getCustomerBookingInformation @CustomerID uniqueidentifier AS SELECT SeatBookingDetailsID, N'Haircut' AS ItemName FROM dbo.SeatBookingDetails WHERE CustomerID=@CustomerID ORDER BY SeatBookingDetailsID;");
    var viewing = new DefaultHttpContext { Session = new MemorySession() };
    viewing.Session.SetString("CustomerID", nameCustomer.ToString());
    var shown = new AppoinmentService(new HttpContextAccessor { HttpContext = viewing }, config).getCustomerBookingDetails();
    string? SalonOf(Guid booking) => shown.Item2.Single(row => Guid.Parse(Convert.ToString(row["SeatBookingDetailsID"])!) == booking)
        .TryGetValue("SalonName", out var value) ? value as string : null;
    Check(shown.Item1 == "Success" && shown.Item2.Count == 3 && SalonOf(atA) == "Salon A" && SalonOf(atB) == "Salon B" && SalonOf(noSalon) is null,
        "My Bookings shows the right salon for each booking");
    string Reminder(string? salon) => FirebasePushNotificationSender.ReminderMessage(
        new BookingReminderCandidate { AppointmentStartLocal = new DateTime(2026, 12, 3, 18, 30, 0), SalonName = salon ?? "" });
    Check(Reminder("Salon B") == "Your booking at Salon B starts at 06:30 PM."
        && Reminder(null) == "Your booking starts at 06:30 PM." && Reminder("  ") == "Your booking starts at 06:30 PM."
        && !Reminder("Salon B").Contains("Infinity"),
        "A reminder names the salon the booking is at, never another salon's name");

    var start = new DateTime(2026, 12, 3, 18, 30, 0);
    var redraws = new ReminderRedraws();
    redraws.Add(new BookingReminderCandidate { AppointmentStartLocal = start }, start.AddMinutes(-12));
    int Due(double minutesBefore) => redraws.TakeDue(start.AddMinutes(-minutesBefore)).Count;
    // 11.5 is half a minute after it was added; 11 down to 0 are the worker's one-minute passes.
    Check(Due(11.5) == 0 && Enumerable.Range(0, 12).All(pass => Due(11 - pass) == 1) && Due(-1) == 0,
        "A countdown card is redrawn every minute, once more at the start, and never after it");
    redraws.Add(new BookingReminderCandidate { AppointmentStartLocal = start }, start);
    Check(Due(-10) == 0, "A reminder for an appointment that has started is not redrawn");

    // ----- Owner changes reach customers. -----
    await db.ExecuteAsync("UPDATE dbo.SalonHairCutItem SET IsActive=0 WHERE SalonMasterID=@salonB", new { salonB });
    await Task.Delay(TimeSpan.FromSeconds(21));
    Check(Same(await Listed(salonB)), "After a salon's last service is switched off, the saved list is dropped");

    // ---- salon photos reach the customer directory ----
    await db.ExecuteAsync("ALTER TABLE dbo.SalonMaster ADD ImagePath nvarchar(200) NULL");
    var photoA = $"/SalonImages/{salonA:N}/{Guid.NewGuid():N}.png";
    await db.ExecuteAsync("""
        UPDATE dbo.SalonMaster SET ImagePath=@photoA WHERE SalonMasterID=@salonA;
        UPDATE dbo.SalonMaster SET ImagePath=@foreign WHERE SalonMasterID=@salonB;
        UPDATE dbo.SalonMaster SET ImagePath=N'/SalonImages/../web.config' WHERE SalonMasterID=@empty;
        """, new { photoA, salonA, salonB, empty, foreign = $"/SalonImages/{salonA:N}/{Guid.NewGuid():N}.png" });
    var directory = new[] { salonA, salonB, empty, closed }.Select(id => new DirectorySalon { SalonMasterID = id, ImagePath = "stale" }).ToList();
    await SalonImageFiles.AttachPhotosAsync(db, directory, CancellationToken.None);
    Check(directory[0].ImagePath == photoA, "A salon's own uploaded photo is added to its directory card");
    Check(directory[1].ImagePath == "", "A photo saved in another salon's folder is never passed on");
    Check(directory[2].ImagePath == "", "A saved path that is not an upload path is never passed on");
    Check(directory[3].ImagePath == "", "A salon with no photo gets an empty path, so the app shows initials");
    await SalonImageFiles.AttachPhotosAsync(db, new List<DirectorySalon>(), CancellationToken.None);
    await db.ExecuteAsync("EXEC sp_rename 'dbo.SalonMaster.ImagePath', 'ImagePathMoved', 'COLUMN'");
    var unreadable = new[] { salonA }.Select(id => new DirectorySalon { SalonMasterID = id, ImagePath = "stale" }).ToList();
    await SalonImageFiles.AttachPhotosAsync(db, unreadable, CancellationToken.None);
    Check(unreadable[0].ImagePath == "", "If photos cannot be read the salon list still works and shows initials");
    await db.ExecuteAsync("EXEC sp_rename 'dbo.SalonMaster.ImagePathMoved', 'ImagePath', 'COLUMN'");
    var photoRoot = Path.Combine(Path.GetTempPath(), "salon-photo-check-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(photoRoot, salonA.ToString("N")));
    var photoBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
    await File.WriteAllBytesAsync(Path.Combine(photoRoot, photoA.Split('/')[^2], photoA.Split('/')[^1]), photoBytes);
    var photoBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development" });
    photoBuilder.Logging.ClearProviders();
    photoBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    photoBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["SalonImages:Directory"] = photoRoot });
    var photoApp = photoBuilder.Build();
    photoApp.UseSalonImages();
    await photoApp.StartAsync();
    try
    {
        var photoAddress = photoApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var photoHttp = new HttpClient { BaseAddress = new Uri(photoAddress) };
        Check((await photoHttp.GetByteArrayAsync(photoA)).SequenceEqual(photoBytes), "The customer API serves a salon photo from the shared folder");
        Check((await photoHttp.GetAsync($"/SalonImages/{salonA:N}/{Guid.NewGuid():N}.png")).StatusCode == System.Net.HttpStatusCode.NotFound, "A missing salon photo is a 404");
    }
    finally { await photoApp.StopAsync(); Directory.Delete(photoRoot, true); }

    await app.StopAsync();
    Console.WriteLine($"All {checks} salon service checks passed.");
}
finally
{
    await db.CloseAsync();
    SqlConnection.ClearAllPools();
    System.Data.SqlClient.SqlConnection.ClearAllPools();
    await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
}

sealed class MemorySession : ISession
{
    private readonly Dictionary<string, byte[]> values = new();
    public bool IsAvailable => true;
    public string Id => "checks";
    public IEnumerable<string> Keys => values.Keys;
    public void Clear() => values.Clear();
    public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void Remove(string key) => values.Remove(key);
    public void Set(string key, byte[] value) => values[key] = value;
    public bool TryGetValue(string key, out byte[] value) => values.TryGetValue(key, out value!);
}
