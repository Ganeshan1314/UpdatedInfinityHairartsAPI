using Dapper;
using InfinityHairartsAPI.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

if (args.Length != 1 || args[0] is not ("migrate" or "create" or "list" or "reset"))
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/SuperAdminAccount -- migrate|create|list|reset");
    return 1;
}
var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln")))
    root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Run from the API repository.");
var configuration = new ConfigurationBuilder().SetBasePath(Path.Combine(root, "InfinityHairartsAPI"))
    .AddJsonFile("appsettings.json")
    .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json", optional: true)
    .AddEnvironmentVariables().Build();
var settings = new SqlConnectionStringBuilder(configuration.GetConnectionString("dbconnection"));
// This CLI operates on the local workspace database; use the SQL migration for server deployment.
var host = settings.DataSource.Split('\\', ',')[0];
var isLocal = host == "." || host == "(localdb)" || host == "127.0.0.1"
    || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
    || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
// "reset" also works for a server database: it prints the SQL to run there instead of connecting.
if (!isLocal && args[0] != "reset")
{
    Console.Error.WriteLine("This setup tool only operates on a local SQL Server. Deploy Database/SuperAdminAccounts.sql manually on the server.");
    return 1;
}
// Match the existing local SQL checks while preserving any explicit encryption setting.
if (!settings.ShouldSerialize("Encrypt")) settings.Encrypt = SqlConnectionEncryptOption.Optional;
configuration["ConnectionStrings:dbconnection"] = settings.ConnectionString;
Console.WriteLine($"Database: {settings.InitialCatalog} on {settings.DataSource}");
try
{
    await using var connection = new SqlConnection(settings.ConnectionString);
    if (args[0] == "migrate")
    {
        await connection.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", "SuperAdminAccounts.sql")));
        Console.WriteLine("dbo.SuperAdmin is ready. No accounts were created or changed.");
    }
    else if (args[0] == "reset")
    {
        Console.Write("Username of the super admin to reset: ");
        var userName = Console.ReadLine()?.Trim() ?? "";
        Console.Write("New password (12-256 characters): ");
        var password = ReadPassword();
        Console.Write("Confirm password: ");
        var confirmation = ReadPassword();
        if (userName.Length == 0 || password.Length is < 12 or > 256 || string.IsNullOrWhiteSpace(password) || password != confirmation)
        {
            Console.Error.WriteLine("Enter the username, and a password that matches its confirmation and has 12-256 nonblank characters.");
            return 1;
        }
        // Stored as plain text, not hashed.
        if (isLocal)
        {
            // Same rule as the API's own password change: only an active super admin row is touched.
            var changed = await connection.ExecuteAsync("""
                UPDATE dbo.SuperAdmin SET PasswordHash = @password, UpdatedUtc = SYSUTCDATETIME()
                WHERE UserName = @userName AND Role = 'SuperAdmin'
                """, new { password, userName });
            if (changed != 1)
            {
                Console.Error.WriteLine($"No super admin named '{userName}' was found. Run with 'list' to see the usernames. Nothing was changed.");
                return 1;
            }
            Console.WriteLine($"Password reset for '{userName}'. Every device signed in as this account is signed out.");
        }
        else
        {
            Console.WriteLine("This tool does not connect to a server database. Run this SQL on the server (SSMS or sqlcmd), against the Salonexa database:");
            Console.WriteLine();
            Console.WriteLine("UPDATE dbo.SuperAdmin SET PasswordHash = N'" + password.Replace("'", "''") + "', UpdatedUtc = SYSUTCDATETIME()");
            Console.WriteLine("WHERE UserName = N'" + userName.Replace("'", "''") + "' AND Role = 'SuperAdmin';");
            Console.WriteLine();
            Console.WriteLine("It should report (1 row affected). Every device signed in as this account is signed out. The password is stored as plain text: keep this SQL private and clear your terminal history.");
        }
    }
    else if (args[0] == "list")
    {
        var rows = await connection.QueryAsync("SELECT UserName, DisplayName, Role, IsActive FROM dbo.SuperAdmin ORDER BY UserName");
        foreach (var row in rows) Console.WriteLine($"{row.UserName} | {row.DisplayName} | {row.Role} | Active: {row.IsActive}");
        if (!rows.Any()) Console.WriteLine("No super-admin accounts have been created yet.");
    }
    else
    {
        Console.Write("Username (3-100 letters, numbers, dot, underscore or hyphen): ");
        var userName = Console.ReadLine()?.Trim() ?? "";
        Console.Write("Display name: ");
        var displayName = Console.ReadLine()?.Trim() ?? "";
        Console.Write("Password (12-256 characters): ");
        var password = ReadPassword();
        Console.Write("Confirm password: ");
        var confirmation = ReadPassword();
        if (password.Length is < 12 or > 256 || string.IsNullOrWhiteSpace(password) || password != confirmation)
        {
            Console.Error.WriteLine("Passwords must match and contain 12-256 nonblank characters.");
            return 1;
        }
        var id = await new SuperAdminAccountStore(configuration).CreateAsync(userName, displayName,
            password, CancellationToken.None); // Stored as plain text, not hashed.
        Console.WriteLine($"Created super admin '{userName}' (ID: {id}). Sign in at /super-admin/login using the password you entered.");
    }
    return 0;
}
catch (SqlException error) when (error.Number is 2601 or 2627)
{
    Console.Error.WriteLine("That super-admin username already exists. No account was changed.");
    return 1;
}
catch (SqlException error) when (error.Number == 208)
{
    Console.Error.WriteLine("Run this tool with 'migrate' first to create dbo.SuperAdmin.");
    return 1;
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string ReadPassword()
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var characters = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(characters.ToArray()); }
        if (key.Key == ConsoleKey.Backspace) { if (characters.Count > 0) characters.RemoveAt(characters.Count - 1); }
        else if (!char.IsControl(key.KeyChar) && characters.Count < 257) characters.Add(key.KeyChar);
    }
}
