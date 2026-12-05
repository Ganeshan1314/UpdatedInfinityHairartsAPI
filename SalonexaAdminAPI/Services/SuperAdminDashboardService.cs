using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SalonexaAdminAPI.Services;

public sealed record SuperAdminSummary(int TotalSalons, int VisibleSalons, int AwaitingApproval, int ActiveOwners,
    int Bookings, int CompletedBookings, int Customers, decimal BilledAmount);
public sealed record SuperAdminDay(DateTime BookingDate, int BookingCount);
public sealed record SuperAdminAudit(long AuditID, Guid SalonMasterID, string SalonName, string ActorUserName,
    bool IsVisibleToCustomers, DateTime CreatedUtc, bool IsRejection);
public sealed record SuperAdminOverview(string FromDate, string ToDate, SuperAdminSummary Summary,
    IReadOnlyList<SuperAdminDay> WeeklyBookings, IReadOnlyList<SuperAdminAudit> RecentActivity)
{
    /// <summary>Everyone signed up in the customer app, whatever dates are chosen. Null if it could not be read.</summary>
    public SuperAdminRegisteredCustomers? RegisteredCustomers { get; init; }
}
public sealed record SuperAdminRegisteredCustomers(int Total, int NewThisMonth, int NewInRange);
/// <summary>
/// Read property by property (not by constructor): Dapper can only fill a constructor when its parameter count equals the
/// column count, so a constructor-based record fails whenever the procedure gains a column. ActiveServices and BookableTimes
/// stay null when the database script that adds them has not run.
/// </summary>
public sealed record SuperAdminSalon
{
    public Guid SalonMasterID { get; init; }
    public string SalonName { get; init; } = "";
    public string City { get; init; } = "";
    public string SalonAddress { get; init; } = "";
    public string ContactNumber { get; init; } = "";
    public string OwnerName { get; init; } = "";
    public string EmailAddress { get; init; } = "";
    public bool IsActive { get; init; }
    public bool IsVisibleToCustomers { get; init; }
    public bool IsRejected { get; init; }
    public int? ActiveServices { get; init; }
    public int? BookableTimes { get; init; }
}
public sealed record SuperAdminSalonPage(int Total, int Page, int PageSize, IReadOnlyList<SuperAdminSalon> Items);

public interface ISuperAdminDashboard
{
    Task<SuperAdminOverview> GetOverview(DateOnly fromDate, DateOnly toDate, CancellationToken cancellationToken);
    Task<SuperAdminSalonPage> GetSalons(string search, string status, int page, CancellationToken cancellationToken);
    Task SetVisibility(Guid salonId, bool visible, bool expectedVisible, string actor, CancellationToken cancellationToken);
    Task Reject(Guid salonId, string actor, CancellationToken cancellationToken);
}

public sealed class SuperAdminDashboardService(IConfiguration configuration, ILogger<SuperAdminDashboardService>? logger = null)
    : ISuperAdminDashboard
{
    private SqlConnection Connection() => new(configuration.GetConnectionString("dbconnection")
        ?? throw new InvalidOperationException("The dbconnection connection string is not configured."));

    public async Task<SuperAdminOverview> GetOverview(DateOnly fromDate, DateOnly toDate, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        using var results = await connection.QueryMultipleAsync(new CommandDefinition("dbo.GetSuperAdminOverview",
            new { FromDate = fromDate.ToDateTime(TimeOnly.MinValue), ToDate = toDate.ToDateTime(TimeOnly.MinValue), IncludeRejection = true },
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        var summary = await results.ReadSingleAsync<SuperAdminSummary>();
        var days = (await results.ReadAsync<SuperAdminDay>()).ToList();
        var activity = (await results.ReadAsync<SuperAdminAudit>()).ToList();
        results.Dispose();
        var today = DateTime.UtcNow.AddMinutes(330); // India time
        return new(fromDate.ToString("yyyy-MM-dd"), toDate.ToString("yyyy-MM-dd"), summary, days, activity)
        {
            RegisteredCustomers = await GetRegisteredCustomers(new DateTime(today.Year, today.Month, 1),
                fromDate.ToDateTime(TimeOnly.MinValue), toDate.ToDateTime(TimeOnly.MinValue), cancellationToken)
        };
    }

    // One customer per mobile number, as sign-in treats them. Deleted accounts are not counted.
    public async Task<SuperAdminRegisteredCustomers?> GetRegisteredCustomers(DateTime monthStart, DateTime fromDate, DateTime toDate,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = Connection();
            return await connection.QuerySingleAsync<SuperAdminRegisteredCustomers>(new CommandDefinition("""
                SELECT Total = COUNT(*), NewThisMonth = COUNT(CASE WHEN c.FirstJoined >= @monthStart THEN 1 END),
                    NewInRange = COUNT(CASE WHEN c.FirstJoined >= @fromDate AND c.FirstJoined < DATEADD(DAY, 1, @toDate) THEN 1 END)
                FROM (SELECT FirstJoined = MIN(CreatedOn) FROM dbo.CustomerRegistration
                    WHERE (IsDeleted = 0 OR IsDeleted IS NULL) AND LTRIM(RTRIM(MobileNo)) <> N''
                    GROUP BY LTRIM(RTRIM(MobileNo))) c;
                """, new { monthStart, fromDate, toDate }, cancellationToken: cancellationToken));
        }
        catch (SqlException error)
        {
            // The rest of the overview is still useful without this figure.
            logger?.LogWarning(error, "Unable to count registered customers.");
            return null;
        }
    }

    public async Task<SuperAdminSalonPage> GetSalons(string search, string status, int page, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        using var results = await connection.QueryMultipleAsync(new CommandDefinition("dbo.GetSuperAdminSalons",
            new { Search = search, Status = status, Page = page, PageSize = 20, IncludeRejection = true },
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        var total = await results.ReadSingleAsync<int>();
        return new(total, page, 20, (await results.ReadAsync<SuperAdminSalon>()).ToList());
    }

    public async Task SetVisibility(Guid salonId, bool visible, bool expectedVisible, string actor, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("dbo.SetSuperAdminSalonVisibility",
            new { SalonID = salonId, Visible = visible, ExpectedVisible = expectedVisible, Actor = actor },
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task Reject(Guid salonId, string actor, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("dbo.RejectSuperAdminSalon",
            new { SalonID = salonId, Actor = actor }, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }
}
