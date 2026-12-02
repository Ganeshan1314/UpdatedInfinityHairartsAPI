using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Services;
using Microsoft.Data.SqlClient;

internal static class DatabaseChecks
{
    public static async Task Run()
    {
        var root = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln")))
            root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Run from the API repository.");
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "appsettings.json")));
        var connectionString = Environment.GetEnvironmentVariable("SUPERADMIN_TEST_CONNECTION")
            ?? settings.RootElement.GetProperty("ConnectionStrings").GetProperty("dbconnection").GetString();
        var connectionSettings = new SqlConnectionStringBuilder(connectionString);
        var host = connectionSettings.DataSource.Split('\\', ',')[0];
        if (host != "." && host != "(localdb)" && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && host != "127.0.0.1" && !host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database checks only run against a local SQL Server.");
        // A disposable database keeps even temporary schema locks away from application data.
        connectionSettings.Encrypt = SqlConnectionEncryptOption.Optional;
        connectionSettings.InitialCatalog = "master";
        await using var master = new SqlConnection(connectionSettings.ConnectionString);
        await master.OpenAsync();
        var databaseName = "SalonexaSuperAdminChecks_" + Guid.NewGuid().ToString("N");
        await master.ExecuteAsync($"CREATE DATABASE [{databaseName}]");
        // The live server is SQL Server 2016: refuse any syntax newer than its level in these checks.
        await master.ExecuteAsync($"ALTER DATABASE [{databaseName}] SET COMPATIBILITY_LEVEL = 130");
        connectionSettings.InitialCatalog = databaseName;
        await using var connection = new SqlConnection(connectionSettings.ConnectionString);
        try {
        await connection.OpenAsync();
        await AccountDatabaseChecks.Run(connection, connectionSettings.ConnectionString, root);
        await connection.ExecuteAsync("""
            CREATE TABLE dbo.LocationMaster(LocationMasterID uniqueidentifier PRIMARY KEY, LocationName nvarchar(150));
            INSERT dbo.LocationMaster VALUES(NEWID(), N'Fixture city');
            CREATE TABLE dbo.SalonMaster(SalonMasterID uniqueidentifier PRIMARY KEY, SalonName nvarchar(200),
                LocationMasterID uniqueidentifier, SalonAddress nvarchar(500), ContactNumber nvarchar(20),
                IsActive bit NOT NULL DEFAULT 1, DisplayOrder int NOT NULL DEFAULT 0, UpdatedUtc datetime2 NULL);
            CREATE TABLE dbo.SalonOwner(SalonOwnerID uniqueidentifier PRIMARY KEY, SalonMasterID uniqueidentifier,
                OwnerName nvarchar(150), EmailAddress nvarchar(254), IsActive bit, CreatedUtc datetime2 DEFAULT SYSUTCDATETIME());
            CREATE TABLE dbo.SeatBookingDetails(SeatBookingDetailsID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier,
                SalonMasterID uniqueidentifier, BookingStatusMasterID int, BookingDate date, CompletionStatus nvarchar(20));
            CREATE TABLE dbo.HairCut_Item_Bill_Master(UniqueBillID uniqueidentifier PRIMARY KEY, CreatedDate datetime,
                BillIDTotalAmount decimal(18,2), IsDeleted bit);
            -- What approval checks: the salon's active services and its daily bookable times.
            CREATE TABLE dbo.SalonOwnerServiceCatalogue(SalonMasterID uniqueidentifier, IsActive bit);
            CREATE TABLE dbo.SalonBookableTime(SalonMasterID uniqueidentifier, TimeAllocationID uniqueidentifier);
            """);
        var checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks++; Console.WriteLine("PASS SQL: " + label); }

        // Each check rolls back both migration DDL and fixtures. Rejected procedures can roll back the
        // entire transaction, so independent failure checks intentionally use separate transactions.
        async Task InTransaction(Func<SqlTransaction, Task> check, Func<SqlTransaction, Task>? beforeMigration = null)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            try {
                if (beforeMigration is not null) await beforeMigration(transaction);
                var script = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "SuperAdminDashboard.sql"));
                foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await connection.ExecuteAsync(batch, transaction: transaction);
                await check(transaction);
            }
            finally { if (transaction.Connection is not null) await transaction.RollbackAsync(); }
        }
        foreach (var withDefault in new[] { true, false }) await InTransaction(async transaction => {
            // Run again to verify that applying the migration twice is safe.
            var script = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "SuperAdminDashboard.sql"));
            foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                if (!string.IsNullOrWhiteSpace(batch)) await connection.ExecuteAsync(batch, transaction: transaction);
            Check(await connection.QuerySingleAsync<bool>("SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonName = N'Existing approved salon'", transaction: transaction),
                "Rerunning the migration preserves existing approval (legacy default: " + withDefault + ")");
            await connection.ExecuteAsync("""
                INSERT dbo.SalonMaster(SalonMasterID, SalonName, LocationMasterID)
                SELECT NEWID(), N'New salon awaiting approval', LocationMasterID FROM dbo.LocationMaster;
                """, transaction: transaction);
            Check(!await connection.QuerySingleAsync<bool>("SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonName = N'New salon awaiting approval'", transaction: transaction),
                "New salons default to hidden (legacy default: " + withDefault + ")");
            var location = await connection.QueryFirstAsync<Guid>("SELECT LocationMasterID FROM dbo.LocationMaster", transaction: transaction);
            var visible = await connection.QueryAsync<dynamic>("dbo.getActiveSalonsByLocation", new { LocationMasterID = location }, transaction, commandType: CommandType.StoredProcedure);
            Check(!visible.Any(row => (string)row.SalonName == "New salon awaiting approval"), "New salons are excluded from customer discovery until approval");
        }, async transaction => {
            await connection.ExecuteAsync("ALTER TABLE dbo.SalonMaster ADD IsVisibleToCustomers bit NOT NULL" +
                (withDefault ? " CONSTRAINT LegacyVisibilityDefault DEFAULT(1) WITH VALUES" : ""), transaction: transaction);
            await connection.ExecuteAsync("""
                INSERT dbo.SalonMaster(SalonMasterID, SalonName, LocationMasterID, IsVisibleToCustomers)
                SELECT NEWID(), N'Existing approved salon', LocationMasterID, 1 FROM dbo.LocationMaster;
                """, transaction: transaction);
        });
        async Task<Guid> CreateSalon(SqlTransaction transaction, bool active = true)
        {
            var locationId = await connection.QueryFirstAsync<Guid>("SELECT TOP(1) LocationMasterID FROM dbo.LocationMaster", transaction: transaction);
            var id = Guid.NewGuid();
            await connection.ExecuteAsync("""
                INSERT dbo.SalonMaster(SalonMasterID, LocationMasterID, SalonName, SalonAddress, ContactNumber, IsActive, IsVisibleToCustomers)
                VALUES(@id, @locationId, N'Super admin rollback fixture', N'Test address', N'9999999999', @active, 0)
                """, new { id, locationId, active }, transaction);
            return id;
        }
        async Task MakeReady(SqlTransaction transaction, Guid id, int services = 1, int times = 1, int inactiveServices = 0)
        {
            for (var i = 0; i < services + inactiveServices; i++)
                await connection.ExecuteAsync("INSERT dbo.SalonOwnerServiceCatalogue VALUES(@id, @active)", new { id, active = i < services }, transaction);
            for (var i = 0; i < times; i++)
                await connection.ExecuteAsync("INSERT dbo.SalonBookableTime VALUES(@id, NEWID())", new { id }, transaction);
        }
        await InTransaction(async transaction => {
            var id = await CreateSalon(transaction);
            await MakeReady(transaction, id);
            var customer = Guid.NewGuid();
            await connection.ExecuteAsync("""
                INSERT dbo.SeatBookingDetails VALUES
                    (NEWID(), @customer, @id, 2, '20261001', N'Completed'),
                    (NEWID(), @customer, @id, 2, '20261027', N'Pending'),
                    (NEWID(), NEWID(), @id, 2, '20261028', N'Pending'),
                    (NEWID(), NEWID(), @id, 1, '20261015', N'Pending');
                INSERT dbo.HairCut_Item_Bill_Master VALUES
                    (NEWID(), '20261001', 100, 0), (NEWID(), '20261027 23:59:59', 200, 0),
                    (NEWID(), '20261027', 999, 1), (NEWID(), '20261028', 500, 0);
                """, new { id, customer }, transaction);
            using (var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminOverview", new { FromDate = new DateTime(2026, 10, 1), ToDate = new DateTime(2026, 10, 27) }, transaction, commandType: CommandType.StoredProcedure)) {
                var summary = await data.ReadSingleAsync<SuperAdminSummary>();
                var days = (await data.ReadAsync<SuperAdminDay>()).ToList();
                _ = (await data.ReadAsync<SuperAdminAudit>()).ToList();
                Check(summary.TotalSalons >= 1 && summary.AwaitingApproval >= 1, "Overview totals map to API records");
                Check(summary.Bookings == 2 && summary.CompletedBookings == 1 && summary.Customers == 1,
                    "Range boundaries, confirmed status and distinct customer counts are correct");
                Check(summary.BilledAmount == 300, "Billing includes both dates and excludes deleted and out-of-range bills");
                Check(days.Count == 7 && days[^1].BookingDate.Date == new DateTime(2026, 10, 27), "The weekly series includes seven days ending at To date");
            }
            using (var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminSalons", new { Search = "Super admin rollback fixture", Status = "pending", Page = 1, PageSize = 20 }, transaction, commandType: CommandType.StoredProcedure)) {
                Check(await data.ReadSingleAsync<int>() == 1, "The pending directory counts the fixture once");
                var rows = (await data.ReadAsync<SuperAdminSalon>()).ToList();
                Check(rows.Count == 1 && rows[0].SalonMasterID == id && !rows[0].IsVisibleToCustomers, "Salon rows map to API records with persisted visibility");
            }
            async Task Set(bool visible, bool expected) => await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                new { SalonID = id, Visible = visible, ExpectedVisible = expected, Actor = "fixture-application-owner" }, transaction, commandType: CommandType.StoredProcedure);
            await Set(true, false);
            Check(await connection.QuerySingleAsync<bool>("SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonMasterID = @id", new { id }, transaction), "Approval persists to SalonMaster");
            var audit = await connection.QuerySingleAsync<SuperAdminAudit>("SELECT AuditID, SalonMasterID, SalonName, ActorUserName, IsVisibleToCustomers, CreatedUtc FROM dbo.SuperAdminSalonAudit WHERE SalonMasterID = @id", new { id }, transaction);
            Check(audit.ActorUserName == "fixture-application-owner" && audit.IsVisibleToCustomers, "Approval records the actor and visibility atomically");
            await Set(true, true);
            Check(await connection.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.SuperAdminSalonAudit WHERE SalonMasterID = @id", new { id }, transaction) == 1, "Unchanged visibility does not duplicate audit entries");
            var location = await connection.QuerySingleAsync<Guid>("SELECT LocationMasterID FROM dbo.SalonMaster WHERE SalonMasterID = @id", new { id }, transaction);
            var visible = await connection.QueryAsync<dynamic>("dbo.getActiveSalonsByLocation", new { LocationMasterID = location }, transaction, commandType: CommandType.StoredProcedure);
            Check(visible.Any(row => (Guid)row.SalonMasterID == id), "Approved salons appear in the customer picker");
            await Set(false, true);
            var hidden = await connection.QueryAsync<dynamic>("dbo.getActiveSalonsByLocation", new { LocationMasterID = location }, transaction, commandType: CommandType.StoredProcedure);
            Check(!hidden.Any(row => (Guid)row.SalonMasterID == id), "Hidden salons disappear from the customer picker");
        });
        await InTransaction(async transaction => {
            var id = await CreateSalon(transaction);
            async Task<int> Count(string status, bool includeRejection = true)
            {
                using var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminSalons",
                    new { Search = "Super admin rollback fixture", Status = status, Page = 1, PageSize = 20, IncludeRejection = includeRejection },
                    transaction, commandType: CommandType.StoredProcedure);
                var total = await data.ReadSingleAsync<int>();
                _ = (await data.ReadAsync()).ToList();
                return total;
            }
            async Task Reject() => await connection.ExecuteAsync("dbo.RejectSuperAdminSalon",
                new { SalonID = id, Actor = "fixture-application-owner" }, transaction, commandType: CommandType.StoredProcedure);
            await MakeReady(transaction, id);
            await Reject();
            await Reject();
            Check(await Count("pending") == 0 && await Count("rejected") == 1, "A rejected salon moves from the pending queue to the rejected filter");
            Check(await connection.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.SuperAdminSalonAudit WHERE SalonMasterID = @id AND IsRejection = 1 AND IsVisibleToCustomers = 0", new { id }, transaction) == 1,
                "Rejection is audited once");
            using (var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminSalons", new { Search = "Super admin rollback fixture", Status = "all", Page = 1, PageSize = 20 }, transaction, commandType: CommandType.StoredProcedure)) {
                _ = await data.ReadSingleAsync<int>();
                Check((await data.ReadAsync<SuperAdminSalon>()).Single().SalonMasterID == id, "The earlier API result shape is unchanged without IncludeRejection");
            }
            // The API always asks for the rejection shape, which also returns ActiveServices and BookableTimes. A record that is filled
            // through its constructor cannot read the extra columns, so this reads the rows the way the API does.
            using (var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminSalons",
                new { Search = "Super admin rollback fixture", Status = "rejected", Page = 1, PageSize = 20, IncludeRejection = true }, transaction, commandType: CommandType.StoredProcedure)) {
                _ = await data.ReadSingleAsync<int>();
                var row = (await data.ReadAsync<SuperAdminSalon>()).Single();
                Check(row.SalonMasterID == id && row.IsRejected && row.ActiveServices is > 0 && row.BookableTimes is > 0,
                    "The salon list the API reads includes rejection, active services and bookable times");
            }
            await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                new { SalonID = id, Visible = true, ExpectedVisible = false, Actor = "fixture-application-owner" }, transaction, commandType: CommandType.StoredProcedure);
            Check(await connection.QuerySingleAsync<int>("SELECT COUNT(*) FROM dbo.SalonMaster WHERE SalonMasterID = @id AND RejectedUtc IS NULL AND IsVisibleToCustomers = 1", new { id }, transaction) == 1,
                "Approving a rejected salon clears the rejection");
            try {
                await Reject();
                throw new Exception("Expected rejection of a visible salon to fail");
            }
            catch (SqlException exception) when (exception.Number == 50046) {
                Check(true, "The database refuses to reject a visible salon");
            }
        });
        foreach (var scenario in new[] { "inactive", "stale", "missing" }) await InTransaction(async transaction => {
            var id = scenario == "missing" ? Guid.NewGuid() : await CreateSalon(transaction, scenario != "inactive");
            try {
                await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility", new { SalonID = id, Visible = true, ExpectedVisible = scenario == "stale", Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                throw new Exception("Expected a rejected visibility update: " + scenario);
            }
            catch (SqlException exception) when (exception.Number == (scenario == "inactive" ? 50045 : scenario == "stale" ? 50046 : 50044)) {
                Check(true, "The database rejects " + scenario + " salon approval");
            }
        });
        // ----- Approval needs a service and a bookable time. Both script copies carry the same rule. -----
        async Task RunCopy(SqlTransaction transaction, string copy)
        {
            if (copy == "InfinityHairartsAPI") return; // the migration helper already ran this copy
            var script = await File.ReadAllTextAsync(Path.Combine(root, copy, "Database", "SuperAdminDashboard.sql"));
            foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                if (!string.IsNullOrWhiteSpace(batch)) await connection.ExecuteAsync(batch, transaction: transaction);
        }
        foreach (var copy in new[] { "InfinityHairartsAPI", "SalonexaAdminAPI" })
        {
            foreach (var (scenario, services, times, inactive, reason) in new[] {
                ("nothing yet", 0, 0, 0, "no active services and no bookable times"),
                ("no times", 2, 0, 0, "no bookable times"),
                ("no services", 0, 3, 0, "no active services"),
                ("only a switched-off service", 0, 2, 1, "no active services") })
                await InTransaction(async transaction => {
                    await RunCopy(transaction, copy);
                    var id = await CreateSalon(transaction);
                    await MakeReady(transaction, id, services, times, inactive);
                    try {
                        await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                            new { SalonID = id, Visible = true, ExpectedVisible = false, Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                        throw new Exception("Expected a salon that is not ready to be refused: " + scenario);
                    }
                    catch (SqlException exception) when (exception.Number == 50047) {
                        Check(exception.Message.Contains(reason) && exception.Message.Contains("cannot be approved yet"),
                            $"{copy}: a salon with {scenario} cannot be approved, and the reason is given");
                    }
                });

            await InTransaction(async transaction => {
                await RunCopy(transaction, copy);
                var id = await CreateSalon(transaction);
                async Task<dynamic> Row(string status = "all")
                {
                    using var data = await connection.QueryMultipleAsync("dbo.GetSuperAdminSalons",
                        new { Search = "Super admin rollback fixture", Status = status, Page = 1, PageSize = 20, IncludeRejection = true },
                        transaction, commandType: CommandType.StoredProcedure);
                    _ = await data.ReadSingleAsync<int>();
                    return (await data.ReadAsync<dynamic>()).Single();
                }
                var before = await Row();
                Check((int)before.ActiveServices == 0 && (int)before.BookableTimes == 0, $"{copy}: the salon list shows a new salon has no services or times");
                // Rejecting and leaving a salon hidden never need it to be ready.
                await connection.ExecuteAsync("dbo.RejectSuperAdminSalon", new { SalonID = id, Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                await MakeReady(transaction, id, services: 2, times: 3, inactiveServices: 1);
                var after = await Row("rejected"); // a rejected salon is listed only under its own filter
                Check((int)after.ActiveServices == 2 && (int)after.BookableTimes == 3, $"{copy}: the list counts active services (not switched-off ones) and daily times");
                await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                    new { SalonID = id, Visible = true, ExpectedVisible = false, Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                Check(await connection.QuerySingleAsync<bool>("SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonMasterID = @id", new { id }, transaction),
                    $"{copy}: once it has a service and a time, the salon can be approved");
                // Hiding a salon never needs readiness, and neither does leaving an approved salon as it is.
                await connection.ExecuteAsync("DELETE dbo.SalonBookableTime WHERE SalonMasterID = @id", new { id }, transaction);
                await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                    new { SalonID = id, Visible = true, ExpectedVisible = true, Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                await connection.ExecuteAsync("dbo.SetSuperAdminSalonVisibility",
                    new { SalonID = id, Visible = false, ExpectedVisible = true, Actor = "fixture-owner" }, transaction, commandType: CommandType.StoredProcedure);
                Check(!await connection.QuerySingleAsync<bool>("SELECT IsVisibleToCustomers FROM dbo.SalonMaster WHERE SalonMasterID = @id", new { id }, transaction),
                    $"{copy}: an approved salon can still be hidden after its times were removed");
            });
        }
        Console.WriteLine($"Passed {checks} SQL checks. All fixture transactions rolled back.");
        }
        finally {
            await connection.CloseAsync();
            SqlConnection.ClearPool(connection);
            await master.ExecuteAsync($"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}]");
        }
    }
}
