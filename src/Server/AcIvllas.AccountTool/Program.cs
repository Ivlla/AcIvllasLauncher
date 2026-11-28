using AcIvllas.Server.Core;
using Npgsql;

if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]) || args[0].Length > 32)
{
    Console.Error.WriteLine("Usage: AcIvllas.AccountTool <username>");
    return 2;
}

var connectionString = Environment.GetEnvironmentVariable("ACIVLLAS_DB");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Set ACIVLLAS_DB to the PostgreSQL connection string.");
    return 2;
}

Console.Write("New password: ");
var password = ReadSecret();
Console.WriteLine();
if (password.Length < 12)
{
    Console.Error.WriteLine("Password must contain at least 12 characters.");
    return 2;
}

var hasher = new PasswordHasher();
var passwordHash = hasher.Hash(password);
await using var dataSource = NpgsqlDataSource.Create(connectionString);
await using var connection = await dataSource.OpenConnectionAsync();
await using var command = new NpgsqlCommand(
    "INSERT INTO accounts (id, username, password_hash) VALUES (@id, @username, @hash)", connection);
command.Parameters.AddWithValue("id", Guid.NewGuid());
command.Parameters.AddWithValue("username", args[0].Trim());
command.Parameters.AddWithValue("hash", passwordHash);
try
{
    await command.ExecuteNonQueryAsync();
    Console.WriteLine($"Account '{args[0].Trim()}' created.");
    return 0;
}
catch (PostgresException ex) when (ex.SqlState == "23505")
{
    Console.Error.WriteLine("That username already exists.");
    return 1;
}

static string ReadSecret()
{
    var chars = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace)
        {
            if (chars.Count > 0) chars.RemoveAt(chars.Count - 1);
            continue;
        }
        if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
    }
    return new string(chars.ToArray());
}
