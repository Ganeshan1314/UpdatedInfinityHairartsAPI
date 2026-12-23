using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;

// Books for two people through the real API over HTTP, using the real stored procedures of the local
// development database. Only fixture rows created here are changed, and they are removed at the end.
var configurationPath = args.Single();
var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(configurationPath)).Build();
var connectionString = config.GetConnectionString("dbconnection")!;
var guard = new SqlConnectionStringBuilder(connectionString);
if (!new[] { "localhost", ".", "(local)" }.Contains(guard.DataSource.ToLowerInvariant())
    || guard.InitialCatalog != "InfinityHairArtsAdmin")
    throw new InvalidOperationException("Only the named local test database is allowed.");

using var db = new SqlConnection(connectionString);
db.Open();
var customerA = Guid.NewGuid(); var customerB = Guid.NewGuid();
var salon = Guid.NewGuid(); var location = Guid.NewGuid();
var slotA = Guid.NewGuid(); var slotB = Guid.NewGuid();
var haircut = Guid.NewGuid(); var shave = Guid.NewGuid();
var date = CustomerBookingRules.Today.AddDays(1);
while (!CustomerBookingRules.IsAvailableDate(date, CustomerBookingRules.Today)) date = date.AddDays(1);
string NewMobile()
{
    string value;
    do { value = "999" + RandomNumberGenerator.GetInt32(1000000, 9999999); }
    while (db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.CustomerRegistration WHERE MobileNo=@value", new { value }) > 0);
    return value;
}
var mobileA = NewMobile(); var mobileB = NewMobile();
var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS: " + description);
    checks++;
}

WebApplication? app = null;
try
{
    db.Execute(File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configurationPath))!, "Database", "SalonTimingAvailability.sql")));
    db.Execute("""
        INSERT dbo.CustomerRegistration(CustomerID,MobileNo,FirstName,GeneralAddress,CreatedOn,CreatedBy,IsDeleted)
        VALUES(@customerA,@mobileA,'Two seat fixture A','Local fixture',GETDATE(),@customerA,0),
              (@customerB,@mobileB,'Two seat fixture B','Local fixture',GETDATE(),@customerB,0);
        INSERT dbo.LocationMaster(LocationMasterID,LocationName,IsActive,DisplayOrder,CreatedUtc)
        VALUES(@location,'Two seat fixture',1,9999,SYSUTCDATETIME());
        INSERT dbo.SalonMaster(SalonMasterID,LocationMasterID,SalonName,IsActive,DisplayOrder,CreatedUtc,ChairCount,IsVisibleToCustomers)
        VALUES(@salon,@location,'Two seat fixture',1,9999,SYSUTCDATETIME(),1,1);
        INSERT dbo.TimeAllocation(TimeAllocationID,FullTiming,IsDeleted,CreatedDate,BookingAvailableStatus)
        VALUES(@slotA,'19:00:00',0,GETDATE(),1),(@slotB,'19:30:00',0,GETDATE(),1);
        INSERT dbo.SalonBookableTime(SalonMasterID,TimeAllocationID) VALUES(@salon,@slotA),(@salon,@slotB);
        INSERT dbo.HairCut_Item_List(HairCut_Item_ID,HairCut_Item_Name,HairCut_Item_Price,HairCut_Item_Quantity,IsDeleted)
        VALUES(@haircut,'Two seat haircut',250,'1',0),(@shave,'Two seat shave',100,'1',0);
        INSERT dbo.SalonHairCutItem(HairCutItemID,SalonMasterID,LinkedUtc,IsActive)
        VALUES(@haircut,@salon,SYSUTCDATETIME(),1),(@shave,@salon,SYSUTCDATETIME(),1);
        """, new { customerA, mobileA, customerB, mobileB, location, salon, slotA, slotB, haircut, shave });
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.CustomerBookableService WHERE SalonMasterID=@salon", new { salon }) == 2,
        "The fixture salon offers both fixture services");

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development" });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:dbconnection"] = connectionString });
    builder.Services.AddControllers().AddApplicationPart(typeof(LoginController).Assembly);
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<LoginService>();
    builder.Services.AddLocationCatalog();
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<CustomerSessionRegistry>();
    builder.Services.AddDistributedMemoryCache();
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    builder.Services.AddSession(options => options.Cookie.Name = ".TwoSeatBookingChecks");
    app = builder.Build();
    app.UseRouting();
    app.UseSession();
    app.UseMiddleware<CustomerApiSessionMiddleware>();
    app.MapControllers();
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    // One signed-in phone: its own cookie jar, like a separate customer's app.
    async Task<Phone> SignIn(string mobile)
    {
        var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        var http = new HttpClient(handler) { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Add("X-Salonexa-Request", "1");
        var phone = new Phone(http);
        var login = await phone.Post("/api/Login/customerLoginButtomClick", new { MobileNo = mobile, Address = "Local fixture" });
        Check(login.Body.GetProperty("item1").GetString() == "Success", "A customer signs in with a phone number");
        return phone;
    }

    var phoneA = await SignIn(mobileA);
    var day = date.ToString("yyyy-MM-dd");
    Check((await phoneA.Post("/api/Appoinment/insertupdateSeatBookingDetails", new { SeatCount = 3, BookingDate = day, SalonMasterID = salon })).Status == HttpStatusCode.BadRequest,
        "A booking for three people is refused");
    Check((await phoneA.Post("/api/Appoinment/insertupdateSeatBookingDetails", new { SeatCount = 0, BookingDate = day, SalonMasterID = salon })).Status == HttpStatusCode.BadRequest,
        "A booking for no one is refused");

    // First choice with two people: the booking is prepared and the time saved in one request.
    var first = await phoneA.Post("/api/Appoinment/insertCustomerTimeSelection",
        new { TimeAllocationID = slotA, BookingDate = day, SalonMasterID = salon, SeatCount = 2 });
    Check(first.Body.GetProperty("item1").GetString() == "Success", "The first time choice prepares a booking for two people and saves the time");
    var booking = first.Body.GetProperty("draft").GetProperty("seatBookingDetailsID").GetGuid();
    Check(db.ExecuteScalar<int>("SELECT SeatCount FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@booking", new { booking }) == 2,
        "The saved booking says two seats");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.CustomerTimeSelection WHERE SeatBookingDetailsID=@booking", new { booking }) == 1,
        "Two seats share one saved time");

    var draft = first.Body.GetProperty("draft");
    var review = new { SeatBookingDetailsID = booking, BookingDate = day, Version = draft.GetProperty("version").GetInt64(), TimeAllocationIDs = new[] { slotA } };
    var reviewed = await phoneA.Post("/api/Appoinment/goNextSeatSelection", review);
    Check(reviewed.Body.GetProperty("item1").GetString() == "Success" && reviewed.Body.GetProperty("item2").GetString() == "Completed",
        "The review accepts one time for two people");

    // A service for each person.
    var add1 = await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = haircut, seatCount = 2 });
    Check(add1.Body.GetProperty("item1").GetString() == "Success", "The first person's service is added");
    Check((await phoneA.Post("/api/Appoinment/checkSeatCountCartItems", new { })).Body.GetProperty("item1").GetString() == "Cart is Not Full",
        "One service is not enough for two people");
    var add2 = await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = shave, seatCount = 2 });
    Check(add2.Body.GetProperty("item1").GetString() == "Success" && add2.Body.GetProperty("item3").GetArrayLength() == 2,
        "The second person's service is added and the cart lists both");
    Check((await phoneA.Post("/api/Appoinment/checkSeatCountCartItems", new { })).Body.GetProperty("item1").GetString() == "Success",
        "Two services are enough for two people");
    int Lines() => db.ExecuteScalar<int>("""
        SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary p
        JOIN dbo.HairCut_Item_Bill_Master_Primary m ON m.UniqueBillID=p.UniqueBillID WHERE m.SeatBookingDetailsID=@booking
        """, new { booking });
    Check(Lines() == 2, "The bill holds exactly two service lines");

    // The customer goes back and chooses the services again: still one line each.
    await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = shave, seatCount = 2 });
    var again = await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = shave, seatCount = 2 });
    Check(again.Body.GetProperty("item1").GetString() == "Success" && Lines() == 2,
        "Choosing the services again never leaves more or fewer than two lines");
    await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = haircut, seatCount = 2 });
    await phoneA.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = shave, seatCount = 2 });
    var linesByService = db.Query<(Guid Id, int Count)>("""
        SELECT p.HairCut_Item_ID, COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary p
        JOIN dbo.HairCut_Item_Bill_Master_Primary m ON m.UniqueBillID=p.UniqueBillID WHERE m.SeatBookingDetailsID=@booking
        GROUP BY p.HairCut_Item_ID
        """, new { booking }).ToDictionary(row => row.Id, row => row.Count);
    Check(linesByService.Count == 2 && linesByService[haircut] == 1 && linesByService[shave] == 1,
        "After choosing again the bill still has one haircut and one shave");

    var cart = await phoneA.Post("/api/Appoinment/getCustomerCart", new { });
    var cartItems = cart.Body.GetProperty("item2").EnumerateArray().ToList();
    Check(cartItems.Count == 2 && cartItems.Sum(item => item.GetProperty("HairCut_Item_Total").GetDecimal()) == 350m,
        "The review page lists both services and they add up to 350");

    var confirm = await phoneA.Post("/api/Appoinment/SendOTPCustomer", review);
    Check(confirm.Body.GetProperty("item1").GetString() == "Success", "A booking for two people with a service each is confirmed");
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill c JOIN dbo.HairCut_Item_Bill_Master m ON m.UniqueBillID=c.UniqueBillID WHERE m.SeatBookingDetailsID=@booking", new { booking }) == 2
        && db.ExecuteScalar<int>("SELECT BookingStatusMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@booking", new { booking }) == 2,
        "Confirming keeps both service lines and marks the booking confirmed");
    var history = await phoneA.Post("/api/Appoinment/getCustomerBookingDetails", new { });
    var mine = history.Body.GetProperty("item2").EnumerateArray()
        .Single(row => row.GetProperty("SeatBookingDetailsID").GetGuid() == booking);
    var names = mine.GetProperty("ItemName").GetString() ?? "";
    Check(mine.GetProperty("SeatCount").GetInt32() == 2 && names.Contains("Two seat haircut") && names.Contains("Two seat shave")
        && mine.GetProperty("TotalAmount").GetDecimal() == 350m,
        "My Bookings shows two seats, both services and the combined price");
    Console.WriteLine($"INFO: owner bill total stored at confirmation = {db.ExecuteScalar<decimal?>("SELECT SUM(BillIDTotalAmount) FROM dbo.HairCut_Item_Bill_Master WHERE SeatBookingDetailsID=@booking", new { booking })?.ToString() ?? "NULL"} (set later by the salon's billing step)");

    // A second customer who adds only one service cannot confirm two seats.
    var phoneB = await SignIn(mobileB);
    var other = await phoneB.Post("/api/Appoinment/insertCustomerTimeSelection",
        new { TimeAllocationID = slotB, BookingDate = day, SalonMasterID = salon, SeatCount = 2 });
    var otherBooking = other.Body.GetProperty("draft").GetProperty("seatBookingDetailsID").GetGuid();
    var otherReview = new { SeatBookingDetailsID = otherBooking, BookingDate = day, Version = other.Body.GetProperty("draft").GetProperty("version").GetInt64(), TimeAllocationIDs = new[] { slotB } };
    await phoneB.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = haircut, seatCount = 2 });
    var refused = await phoneB.Post("/api/Appoinment/SendOTPCustomer", otherReview);
    Check(refused.Body.GetProperty("item1").GetString() == "Cart Incomplete"
        && db.ExecuteScalar<int>("SELECT BookingStatusMasterID FROM dbo.SeatBookingDetails WHERE SeatBookingDetailsID=@otherBooking", new { otherBooking }) != 2,
        "Two seats with only one service are not confirmed");
    await phoneB.Post("/api/Appoinment/AddtoCartHairCutItem", new { HairCut_Item_ID = haircut, seatCount = 2 });
    var sameService = await phoneB.Post("/api/Appoinment/SendOTPCustomer", otherReview);
    Check(sameService.Body.GetProperty("item1").GetString() == "Success",
        "Two people can have the same service");
    var sameCart = db.ExecuteScalar<decimal>("SELECT SUM(HairCut_Item_Total) FROM dbo.HairCut_Item_Customer_Bill c JOIN dbo.HairCut_Item_Bill_Master m ON m.UniqueBillID=c.UniqueBillID WHERE m.SeatBookingDetailsID=@otherBooking", new { otherBooking });
    Check(sameCart == 500m, "The same service for both people is priced twice");
}
finally
{
    if (app != null) { await app.StopAsync(); await app.DisposeAsync(); }
    db.Execute("""
        DELETE dbo.HairCut_Item_Customer_Bill WHERE Created_By IN (@customerA,@customerB);
        DELETE dbo.HairCut_Item_Bill_Master WHERE CreatedBy IN (@customerA,@customerB);
        DELETE dbo.HairCut_Item_Customer_Bill_Primary WHERE Created_By IN (@customerA,@customerB);
        DELETE dbo.HairCut_Item_Bill_Master_Primary WHERE CreatedBy IN (@customerA,@customerB);
        DELETE dbo.CustomerTimeSelection WHERE CustomerID IN (@customerA,@customerB);
        DELETE dbo.SeatBookingDetails WHERE CustomerID IN (@customerA,@customerB);
        DELETE dbo.CustomerRegistration WHERE CustomerID IN (@customerA,@customerB);
        DELETE dbo.SalonHairCutItem WHERE SalonMasterID=@salon;
        DELETE dbo.HairCut_Item_List WHERE HairCut_Item_ID IN (@haircut,@shave);
        DELETE dbo.SalonBookableTime WHERE SalonMasterID=@salon;
        DELETE dbo.TimeAllocation WHERE TimeAllocationID IN (@slotA,@slotB);
        DELETE dbo.SalonTimingAvailability WHERE SalonMasterID=@salon;
        DELETE dbo.SalonMaster WHERE SalonMasterID=@salon;
        DELETE dbo.LocationMaster WHERE LocationMasterID=@location;
        """, new { customerA, customerB, salon, location, slotA, slotB, haircut, shave });
    Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SeatBookingDetails WHERE CustomerID IN (@customerA,@customerB)", new { customerA, customerB }) == 0
        && db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.HairCut_Item_List WHERE HairCut_Item_ID IN (@haircut,@shave)", new { haircut, shave }) == 0,
        "Local fixtures are removed");
}
Console.WriteLine($"{checks} two-seat booking checks passed; no SMS or push messages were sent.");

sealed class Phone(HttpClient http)
{
    public async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body)
    {
        using var response = await http.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }
}
