using System.Security.Cryptography;
using System.Text;
using AcIvllas.Protocol;
using AcIvllas.Server.Core;
using AcIvllas.Server.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting;
using Npgsql;
using AcIvllas.Server.Api;

var builder = WebApplication.CreateBuilder(args);
var sourceWebRoot = Path.Combine(builder.Environment.ContentRootPath, "src", "Server", "AcIvllas.Server.Api", "wwwroot");
var publishedWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var webRoot = Directory.Exists(sourceWebRoot) ? sourceWebRoot
    : Directory.Exists(publishedWebRoot) ? publishedWebRoot
    : Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
builder.WebHost.UseWebRoot(webRoot);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("ACIVLLAS_DB")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:Postgres or ACIVLLAS_DB.");

builder.Services.AddSingleton(new Database(connectionString));
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 512L * 1024 * 1024);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 512L * 1024 * 1024);
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("auth", limiter =>
    {
        limiter.PermitLimit = 8;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("telemetry", limiter =>
    {
        limiter.PermitLimit = 30;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
});

var app = builder.Build();
app.UseHttpsRedirection();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapAdminApi();
app.MapClientApi();
app.MapPost("/v1/auth/login", LoginAsync).RequireRateLimiting("auth");
app.MapPost("/v1/security/challenge", CreateChallengeAsync);
app.MapPost("/v1/security/proof", SubmitProofAsync);
app.Run();

static async Task<IResult> LoginAsync(LoginRequest request, Database db, PasswordHasher hasher, CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(request.Username) || request.Username.Length > 32 ||
        string.IsNullOrEmpty(request.Password) || request.Password.Length > 256)
        return Results.BadRequest(new ApiError("invalid_request", "Invalid username or password format."));

    await using var connection = await db.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("SELECT id, password_hash, (is_banned OR EXISTS (SELECT 1 FROM player_bans b WHERE b.account_id=accounts.id AND b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at > now()))) FROM accounts WHERE username = @username", connection);
    command.Parameters.AddWithValue("username", request.Username.Trim());
    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct)) return Results.Unauthorized();
    var accountId = reader.GetGuid(0);
    var passwordHash = reader.GetString(1);
    var isBanned = reader.GetBoolean(2);
    await reader.CloseAsync();
    if (isBanned || !hasher.Verify(request.Password, passwordHash)) return Results.Unauthorized();

    var rawToken = RandomNumberGenerator.GetBytes(32);
    var token = Convert.ToBase64String(rawToken).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
    var expiresAt = DateTimeOffset.UtcNow.AddHours(12);
    await using var insert = new NpgsqlCommand("INSERT INTO sessions (id, account_id, token_hash, expires_at) VALUES (@id, @account, @hash, @expires)", connection);
    insert.Parameters.AddWithValue("id", Guid.NewGuid());
    insert.Parameters.AddWithValue("account", accountId);
    insert.Parameters.AddWithValue("hash", tokenHash);
    insert.Parameters.AddWithValue("expires", expiresAt);
    await insert.ExecuteNonQueryAsync(ct);
    return Results.Ok(new LoginResponse(token, expiresAt));
}

static async Task<IResult> CreateChallengeAsync(HttpRequest http, ChallengeRequest request, Database db, CancellationToken ct)
{
    var accountId = await AuthenticateAsync(http, db, ct);
    if (accountId is null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.ClientVersion) || request.ClientVersion.Length > 40 ||
        string.IsNullOrWhiteSpace(request.GameVersion) || request.GameVersion.Length > 40 ||
        string.IsNullOrWhiteSpace(request.ModVersion) || request.ModVersion.Length > 40)
        return Results.BadRequest(new ApiError("invalid_request", "Invalid version fields."));

    var challengeId = Guid.NewGuid();
    var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var expiresAt = DateTimeOffset.UtcNow.AddSeconds(60);
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("INSERT INTO challenges (id, account_id, nonce_hash, expires_at) VALUES (@id, @account, @nonce, @expires)", connection);
    command.Parameters.AddWithValue("id", challengeId);
    command.Parameters.AddWithValue("account", accountId.Value);
    command.Parameters.AddWithValue("nonce", SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));
    command.Parameters.AddWithValue("expires", expiresAt);
    await command.ExecuteNonQueryAsync(ct);
    return Results.Ok(new ChallengeResponse(challengeId, nonce, expiresAt));
}

static async Task<IResult> SubmitProofAsync(HttpRequest http, ProofRequest request, Database db, CancellationToken ct)
{
    var accountId = await AuthenticateAsync(http, db, ct);
    if (accountId is null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.Nonce) || request.Nonce.Length > 128)
        return Results.BadRequest(new ApiError("invalid_request", "Invalid proof."));

    await using var connection = await db.OpenConnectionAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(ct);
    await using var consume = new NpgsqlCommand("DELETE FROM challenges WHERE id = @id AND account_id = @account AND nonce_hash = @nonce AND expires_at > now() RETURNING id", connection, transaction);
    consume.Parameters.AddWithValue("id", request.ChallengeId);
    consume.Parameters.AddWithValue("account", accountId.Value);
    consume.Parameters.AddWithValue("nonce", SHA256.HashData(Encoding.UTF8.GetBytes(request.Nonce)));
    var consumed = await consume.ExecuteScalarAsync(ct);
    if (consumed is null)
    {
        await transaction.RollbackAsync(ct);
        return Results.BadRequest(new ProofResponse(false, "challenge_invalid_or_replayed", DateTimeOffset.UtcNow));
    }
    await transaction.CommitAsync(ct);
    // This confirms session possession and one-time challenge freshness only.
    // It is NOT proof that the client is unmodified; server-side game checks remain mandatory.
    return Results.Ok(new ProofResponse(true, "challenge_consumed", DateTimeOffset.UtcNow));
}

static async Task<Guid?> AuthenticateAsync(HttpRequest request, Database db, CancellationToken ct)
{
    var header = request.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
    var token = header[7..].Trim();
    if (token.Length is < 32 or > 128) return null;
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("""
        SELECT s.account_id FROM sessions s JOIN accounts a ON a.id=s.account_id
        WHERE s.token_hash = @hash AND s.expires_at > now() AND s.revoked_at IS NULL AND NOT a.is_banned
        AND NOT EXISTS (SELECT 1 FROM player_bans b WHERE b.account_id=a.id AND b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at>now()))
        AND (s.device_fingerprint_hash IS NULL OR NOT EXISTS (
            SELECT 1 FROM device_bans d
            LEFT JOIN device_fingerprints df ON df.fingerprint_hash=s.device_fingerprint_hash
            WHERE d.revoked_at IS NULL AND (
                d.fingerprint_hash=s.device_fingerprint_hash OR
                (CASE WHEN d.machine_guid_hash IS NOT NULL AND d.machine_guid_hash=df.machine_guid_hash THEN 1 ELSE 0 END
                 + CASE WHEN d.volume_serial_hash IS NOT NULL AND d.volume_serial_hash=df.volume_serial_hash THEN 1 ELSE 0 END
                 + CASE WHEN d.smbios_uuid_hash IS NOT NULL AND d.smbios_uuid_hash=df.smbios_uuid_hash THEN 1 ELSE 0 END) >= 2)))
        """, connection);
    command.Parameters.AddWithValue("hash", hash);
    var result = await command.ExecuteScalarAsync(ct);
    return result is Guid id ? id : null;
}
