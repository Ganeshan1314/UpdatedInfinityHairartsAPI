// Superseded by `dotnet run --project tools/SuperAdminAccount -- reset` (and -- create), which
// write straight to the database or print ready-to-run SQL. Kept only for the plain-text value
// itself, which dbo.SuperAdmin.PasswordHash now stores as entered: no hashing happens anywhere.
Console.Write("New super admin password (12-256 characters): ");
var password = ReadPassword();
Console.Write("Confirm password: ");
var confirmation = ReadPassword();
if (password.Length is < 12 or > 256 || password != confirmation)
{
    Console.Error.WriteLine("Passwords must match and contain 12-256 characters.");
    return 1;
}
Console.WriteLine("PasswordHash for dbo.SuperAdmin (this is the password itself, stored as plain text; keep it private):");
Console.WriteLine(password);
return 0;

static string ReadPassword()
{
    var characters = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(characters.ToArray()); }
        if (key.Key == ConsoleKey.Backspace) { if (characters.Count > 0) characters.RemoveAt(characters.Count - 1); }
        else if (!char.IsControl(key.KeyChar) && characters.Count < 257) characters.Add(key.KeyChar);
    }
}
