using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using AcIvllas.Server.Infrastructure;

namespace AcIvllas.Server.Api;

public static class AdminApi
{
    public static void MapAdminApi(this WebApplication app)
    {
        app.MapGet("/admin", () => Results.Redirect("/admin/index.html"));
        app.MapGet("/v1/admin/overview", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            var admin = await AuthenticateAdminAsync(request, db, ct);
            if (admin is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM accounts),
                       (SELECT count(*) FROM accounts WHERE is_banned OR EXISTS
                         (SELECT 1 FROM player_bans b WHERE b.account_id=accounts.id AND b.revoked_at IS NULL
                          AND (b.expires_at IS NULL OR b.expires_at > now()))),
                       (SELECT count(*) FROM game_builds WHERE is_published),
                       (SELECT count(*) FROM managed_mods WHERE is_enabled),
                       (SELECT count(*) FROM security_events WHERE created_at > now() - interval '24 hours')
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            await rd.ReadAsync(ct);
            return Results.Ok(new { players = rd.GetInt64(0), banned = rd.GetInt64(1), builds = rd.GetInt64(2), managedMods = rd.GetInt64(3), securityEvents24h = rd.GetInt64(4) });
        });

        app.MapGet("/v1/admin/players", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT a.id, a.username, a.created_at, a.is_banned,
                  EXISTS(SELECT 1 FROM player_bans b WHERE b.account_id=a.id AND b.revoked_at IS NULL
                    AND (b.expires_at IS NULL OR b.expires_at > now())) AS active_ban
                FROM accounts a ORDER BY a.created_at DESC LIMIT 1000
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { id = rd.GetGuid(0), username = rd.GetString(1), createdAt = rd.GetDateTime(2), legacyBanned = rd.GetBoolean(3), banned = rd.GetBoolean(4) });
            return Results.Ok(rows);
        });

        app.MapGet("/v1/admin/bans", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT b.id, a.username, b.reason, b.created_at, b.expires_at, b.revoked_at, actor.username,
                       (b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at > now()))
                FROM player_bans b JOIN accounts a ON a.id=b.account_id
                LEFT JOIN accounts actor ON actor.id=b.actor_account_id
                ORDER BY b.created_at DESC LIMIT 1000
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { id = rd.GetGuid(0), username = rd.GetString(1), reason = rd.GetString(2), createdAt = rd.GetDateTime(3), expiresAt = rd.IsDBNull(4) ? (DateTime?)null : rd.GetDateTime(4), revokedAt = rd.IsDBNull(5) ? (DateTime?)null : rd.GetDateTime(5), actor = rd.IsDBNull(6) ? null : rd.GetString(6), active = rd.GetBoolean(7) });
            return Results.Ok(rows);
        });

        app.MapPost("/v1/admin/players/{accountId:guid}/ban", async Task<IResult> (Guid accountId, BanRequest body, HttpRequest request, Database db, CancellationToken ct) =>
        {
            var admin = await AuthenticateAdminAsync(request, db, ct);
            if (admin is null) return Results.Unauthorized();
            var reason = (body.Reason ?? "").Trim();
            if (reason.Length is < 3 or > 500) return Results.BadRequest(new { error = "Reason must contain 3-500 characters." });
            if (body.ExpiresAt is not null && body.ExpiresAt <= DateTimeOffset.UtcNow) return Results.BadRequest(new { error = "Expiry must be in the future." });
            await using var c = await db.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await using var exists = new NpgsqlCommand("SELECT 1 FROM accounts WHERE id=@id FOR UPDATE", c, tx);
            exists.Parameters.AddWithValue("id", accountId);
            if (await exists.ExecuteScalarAsync(ct) is null) return Results.NotFound();
            await using var cmd = new NpgsqlCommand("INSERT INTO player_bans(id,account_id,reason,actor_account_id,expires_at) VALUES(@id,@account,@reason,@actor,@expires)", c, tx);
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("account", accountId);
            cmd.Parameters.AddWithValue("reason", reason);
            cmd.Parameters.AddWithValue("actor", admin.Value);
            cmd.Parameters.AddWithValue("expires", (object?)body.ExpiresAt ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
            await using var revoke = new NpgsqlCommand("UPDATE sessions SET revoked_at=now() WHERE account_id=@id AND revoked_at IS NULL", c, tx);
            revoke.Parameters.AddWithValue("id", accountId);
            await revoke.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { banned = true });
        });

        app.MapPost("/v1/admin/players/{accountId:guid}/unban", async Task<IResult> (Guid accountId, HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await using var account = new NpgsqlCommand("UPDATE accounts SET is_banned=FALSE WHERE id=@id", c, tx);
            account.Parameters.AddWithValue("id", accountId);
            if (await account.ExecuteNonQueryAsync(ct) == 0) return Results.NotFound();
            await using var bans = new NpgsqlCommand("UPDATE player_bans SET revoked_at=now() WHERE account_id=@id AND revoked_at IS NULL", c, tx);
            bans.Parameters.AddWithValue("id", accountId);
            await bans.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { unbanned = true });
        });

        app.MapPost("/v1/admin/bans/{banId:guid}/revoke", async Task<IResult> (Guid banId, HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("UPDATE player_bans SET revoked_at=now() WHERE id=@id AND revoked_at IS NULL", c);
            cmd.Parameters.AddWithValue("id", banId);
            return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Results.NotFound() : Results.Ok(new { revoked = true });
        });

        app.MapGet("/v1/admin/builds", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT id,version,sha256,file_size,is_published,created_at FROM game_builds ORDER BY created_at DESC LIMIT 100", c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { id=rd.GetGuid(0), version=rd.GetString(1), sha256=rd.GetString(2), size=rd.GetInt64(3), published=rd.GetBoolean(4), createdAt=rd.GetDateTime(5) });
            return Results.Ok(rows);
        });

        app.MapPost("/v1/admin/builds", async Task<IResult> (HttpRequest request, Database db, IConfiguration config, CancellationToken ct) =>
        {
            var admin = await AuthenticateAdminAsync(request, db, ct);
            if (admin is null) return Results.Unauthorized();
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected multipart/form-data." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            var version = (form["version"].ToString() ?? "").Trim();
            if (file is null || file.Length == 0 || file.Length > 512L * 1024 * 1024) return Results.BadRequest(new { error = "Build archive must be between 1 byte and 512 MiB." });
            if (!System.Text.RegularExpressions.Regex.IsMatch(version, "^[a-zA-Z0-9._-]{1,80}$")) return Results.BadRequest(new { error = "Invalid version." });
            if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Only ZIP build archives are accepted." });
            var root = GetContentRoot(config);
            Directory.CreateDirectory(Path.Combine(root, "builds"));
            var storage = Guid.NewGuid().ToString("N") + ".zip";
            var path = Path.Combine(root, "builds", storage);
            try
            {
                await using (var output = File.Create(path)) await file.CopyToAsync(output, ct);
                ValidateZip(path);
                var hash = await HashFileAsync(path, ct);
                await using var c = await db.OpenConnectionAsync(ct);
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO game_builds(id,version,file_name,storage_name,sha256,file_size,uploaded_by)
                    VALUES(@id,@version,@name,@storage,@hash,@size,@admin)
                    """, c);
                cmd.Parameters.AddWithValue("id", Guid.NewGuid()); cmd.Parameters.AddWithValue("version", version);
                cmd.Parameters.AddWithValue("name", Path.GetFileName(file.FileName.Replace('\\', '/'))); cmd.Parameters.AddWithValue("storage", storage);
                cmd.Parameters.AddWithValue("hash", hash); cmd.Parameters.AddWithValue("size", new FileInfo(path).Length); cmd.Parameters.AddWithValue("admin", admin.Value);
                await cmd.ExecuteNonQueryAsync(ct);
                return Results.Ok(new { version, sha256 = hash, size = new FileInfo(path).Length, published = false });
            }
            catch { if (File.Exists(path)) File.Delete(path); throw; }
        });

        app.MapPost("/v1/admin/builds/{buildId:guid}/publish", async Task<IResult> (Guid buildId, HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await using var exists = new NpgsqlCommand("SELECT 1 FROM game_builds WHERE id=@id", c, tx);
            exists.Parameters.AddWithValue("id", buildId);
            if (await exists.ExecuteScalarAsync(ct) is null) return Results.NotFound();
            await using var cmd = new NpgsqlCommand("UPDATE game_builds SET is_published=(id=@id)", c, tx);
            cmd.Parameters.AddWithValue("id", buildId);
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { published = true });
        });

        app.MapPost("/v1/admin/mods", async Task<IResult> (HttpRequest request, Database db, IConfiguration config, CancellationToken ct) =>
        {
            var admin = await AuthenticateAdminAsync(request, db, ct);
            if (admin is null) return Results.Unauthorized();
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected multipart/form-data." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            var name = form["name"].ToString().Trim();
            var version = form["version"].ToString().Trim();
            var kind = form["kind"].ToString().Trim().ToLowerInvariant();
            if (file is null || file.Length == 0 || file.Length > 256L * 1024 * 1024 || !file.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Select a JAR file up to 256 MiB." });
            if (name.Length is < 1 or > 180 || version.Length is < 1 or > 80 || kind is not ("required" or "optional"))
                return Results.BadRequest(new { error = "Provide name, version and kind required/optional." });
            var root = GetContentRoot(config);
            Directory.CreateDirectory(Path.Combine(root, "mods"));
            var storage = Guid.NewGuid().ToString("N") + ".jar";
            var path = Path.Combine(root, "mods", storage);
            await using (var output = File.Create(path)) await file.CopyToAsync(output, ct);
            var hash = await HashFileAsync(path, ct);
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO managed_mods(id,name,version,file_name,storage_name,sha256,file_size,mod_kind,uploaded_by)
                VALUES(@id,@name,@version,@filename,@storage,@hash,@size,@kind,@admin)
                """, c);
            cmd.Parameters.AddWithValue("id", Guid.NewGuid()); cmd.Parameters.AddWithValue("name", name);
            cmd.Parameters.AddWithValue("version", version); cmd.Parameters.AddWithValue("filename", Path.GetFileName(file.FileName.Replace('\\', '/')));
            cmd.Parameters.AddWithValue("storage", storage); cmd.Parameters.AddWithValue("hash", hash);
            cmd.Parameters.AddWithValue("size", new FileInfo(path).Length); cmd.Parameters.AddWithValue("kind", kind);
            cmd.Parameters.AddWithValue("admin", admin.Value);
            await cmd.ExecuteNonQueryAsync(ct);
            return Results.Ok(new { name, version, kind, sha256 = hash });
        });

        app.MapGet("/v1/admin/mods", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT id,name,version,file_name,sha256,file_size,mod_kind,is_enabled FROM managed_mods ORDER BY created_at DESC", c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { id=rd.GetGuid(0), name=rd.GetString(1), version=rd.GetString(2), fileName=rd.GetString(3), sha256=rd.GetString(4), size=rd.GetInt64(5), kind=rd.GetString(6), enabled=rd.GetBoolean(7) });
            return Results.Ok(rows);
        });

        app.MapPatch("/v1/admin/mods/{modId:guid}", async Task<IResult> (Guid modId, ModStateRequest body, HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("UPDATE managed_mods SET is_enabled=@enabled WHERE id=@id", c);
            cmd.Parameters.AddWithValue("id", modId); cmd.Parameters.AddWithValue("enabled", body.Enabled);
            return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Results.NotFound() : Results.Ok(new { updated = true });
        });

        app.MapGet("/v1/admin/security-events", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT e.id,a.username,e.event_type,e.severity,e.details,e.created_at
                FROM security_events e LEFT JOIN accounts a ON a.id=e.account_id
                ORDER BY e.created_at DESC LIMIT 500
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { id=rd.GetGuid(0), username=rd.IsDBNull(1)?null:rd.GetString(1), type=rd.GetString(2), severity=rd.GetString(3), details=rd.GetFieldValue<JsonDocument>(4).RootElement, createdAt=rd.GetDateTime(5) });
            return Results.Ok(rows);
        });

        app.MapGet("/v1/admin/devices", async Task<IResult> (HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT d.fingerprint_hash, MAX(d.signal_count), MIN(d.first_seen_at), MAX(d.last_seen_at),
                       string_agg(DISTINCT a.username, ', ' ORDER BY a.username),
                       EXISTS(SELECT 1 FROM device_bans b WHERE b.fingerprint_hash=d.fingerprint_hash AND b.revoked_at IS NULL)
                FROM device_fingerprints d JOIN accounts a ON a.id=d.account_id
                GROUP BY d.fingerprint_hash
                ORDER BY MAX(d.last_seen_at) DESC LIMIT 1000
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<object>();
            while (await rd.ReadAsync(ct)) rows.Add(new { fingerprintHash=rd.GetString(0), signalCount=rd.GetInt16(1), firstSeen=rd.GetDateTime(2), lastSeen=rd.GetDateTime(3), accounts=rd.GetString(4), banned=rd.GetBoolean(5) });
            return Results.Ok(rows);
        });

        app.MapPost("/v1/admin/device-bans", async Task<IResult> (DeviceBanRequest body, HttpRequest request, Database db, CancellationToken ct) =>
        {
            var admin = await AuthenticateAdminAsync(request, db, ct);
            if (admin is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(body.FingerprintHash) || !System.Text.RegularExpressions.Regex.IsMatch(body.FingerprintHash, "^[a-fA-F0-9]{64}$"))
                return Results.BadRequest(new { error = "Fingerprint must be a SHA-256 hex digest." });
            var reason = (body.Reason ?? "").Trim();
            if (reason.Length is < 3 or > 500) return Results.BadRequest(new { error = "Reason must contain 3-500 characters." });
            await using var c = await db.OpenConnectionAsync(ct);
            var fingerprint = body.FingerprintHash.ToLowerInvariant();
            string machineHash = string.Empty, volumeHash = string.Empty, smbiosHash = string.Empty;
            await using (var lookup = new NpgsqlCommand("SELECT machine_guid_hash,volume_serial_hash,smbios_uuid_hash FROM device_fingerprints WHERE fingerprint_hash=@hash LIMIT 1", c))
            {
                lookup.Parameters.AddWithValue("hash", fingerprint);
                await using var reader = await lookup.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    machineHash = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    volumeHash = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    smbiosHash = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                }
            }
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO device_bans(fingerprint_hash,reason,actor_account_id,machine_guid_hash,volume_serial_hash,smbios_uuid_hash)
                VALUES(@hash,@reason,@actor,NULLIF(@machine,''),NULLIF(@volume,''),NULLIF(@smbios,''))
                ON CONFLICT(fingerprint_hash) DO UPDATE SET
                    reason=EXCLUDED.reason, actor_account_id=EXCLUDED.actor_account_id, created_at=now(), revoked_at=NULL,
                    machine_guid_hash=EXCLUDED.machine_guid_hash, volume_serial_hash=EXCLUDED.volume_serial_hash,
                    smbios_uuid_hash=COALESCE(EXCLUDED.smbios_uuid_hash,device_bans.smbios_uuid_hash)
                """, c);
            cmd.Parameters.AddWithValue("hash", fingerprint);
            cmd.Parameters.AddWithValue("reason", reason);
            cmd.Parameters.AddWithValue("actor", admin.Value);
            cmd.Parameters.AddWithValue("machine", machineHash);
            cmd.Parameters.AddWithValue("volume", volumeHash);
            cmd.Parameters.AddWithValue("smbios", smbiosHash);
            await cmd.ExecuteNonQueryAsync(ct);
            return Results.Ok(new { banned = true });
        });

        app.MapPost("/v1/admin/device-bans/{fingerprintHash}/revoke", async Task<IResult> (string fingerprintHash, HttpRequest request, Database db, CancellationToken ct) =>
        {
            if (await AuthenticateAdminAsync(request, db, ct) is null) return Results.Unauthorized();
            if (!System.Text.RegularExpressions.Regex.IsMatch(fingerprintHash, "^[a-fA-F0-9]{64}$")) return Results.BadRequest();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("UPDATE device_bans SET revoked_at=now() WHERE fingerprint_hash=@hash AND revoked_at IS NULL", c);
            cmd.Parameters.AddWithValue("hash", fingerprintHash.ToLowerInvariant());
            return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Results.NotFound() : Results.Ok(new { revoked = true });
        });
    }

    public static void MapClientApi(this WebApplication app)
    {
        app.MapPost("/v1/security/device", async Task<IResult> (DeviceRegistrationRequest body, HttpRequest request, Database db, CancellationToken ct) =>
        {
            var account = await AuthenticatePlayerAsync(request, db, ct);
            if (account is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(body.FingerprintHash) ||
                !System.Text.RegularExpressions.Regex.IsMatch(body.FingerprintHash, "^[a-fA-F0-9]{64}$") ||
                string.IsNullOrWhiteSpace(body.MachineGuidHash) ||
                !System.Text.RegularExpressions.Regex.IsMatch(body.MachineGuidHash, "^[a-fA-F0-9]{64}$") ||
                string.IsNullOrWhiteSpace(body.VolumeSerialHash) ||
                !System.Text.RegularExpressions.Regex.IsMatch(body.VolumeSerialHash, "^[a-fA-F0-9]{64}$") ||
                (body.SmbiosUuidHash is not null && !System.Text.RegularExpressions.Regex.IsMatch(body.SmbiosUuidHash, "^[a-fA-F0-9]{64}$")) ||
                body.SignalCount != (body.SmbiosUuidHash is null ? 2 : 3))
                return Results.BadRequest(new { error = "Invalid device fingerprint signals." });
            var fingerprint = body.FingerprintHash.ToLowerInvariant();
            var machineHash = body.MachineGuidHash.ToLowerInvariant();
            var volumeHash = body.VolumeSerialHash.ToLowerInvariant();
            var smbiosHash = body.SmbiosUuidHash?.ToLowerInvariant() ?? string.Empty;
            var token = request.Headers.Authorization.ToString()[7..].Trim();
            var tokenHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
            await using var c = await db.OpenConnectionAsync(ct);
            await using var check = new NpgsqlCommand("""
                SELECT reason FROM device_bans
                WHERE revoked_at IS NULL AND (
                    fingerprint_hash=@hash OR
                    (CASE WHEN machine_guid_hash=@machine THEN 1 ELSE 0 END
                     + CASE WHEN volume_serial_hash=@volume THEN 1 ELSE 0 END
                     + CASE WHEN @smbios<>'' AND smbios_uuid_hash=@smbios THEN 1 ELSE 0 END) >= 2)
                LIMIT 1
                """, c);
            check.Parameters.AddWithValue("hash", fingerprint);
            check.Parameters.AddWithValue("machine", machineHash);
            check.Parameters.AddWithValue("volume", volumeHash);
            check.Parameters.AddWithValue("smbios", smbiosHash);
            var banReason = await check.ExecuteScalarAsync(ct) as string;
            if (banReason is not null)
            {
                await using var log = new NpgsqlCommand("INSERT INTO security_events(id,account_id,event_type,severity,details) VALUES(@id,@account,'hardware_ban_attempt','critical',jsonb_build_object('fingerprintHash',@hash))", c);
                log.Parameters.AddWithValue("id", Guid.NewGuid()); log.Parameters.AddWithValue("account", account.Value); log.Parameters.AddWithValue("hash", fingerprint);
                await log.ExecuteNonQueryAsync(ct);
                return Results.Json(new { code = "device_banned", message = "This device is blocked from the server." }, statusCode: 403);
            }
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO device_fingerprints(id,account_id,fingerprint_hash,signal_count,machine_guid_hash,volume_serial_hash,smbios_uuid_hash)
                VALUES(@id,@account,@hash,@signals,@machine,@volume,NULLIF(@smbios,''))
                ON CONFLICT(account_id,fingerprint_hash) DO UPDATE SET
                    last_seen_at=now(), signal_count=GREATEST(device_fingerprints.signal_count,EXCLUDED.signal_count),
                    machine_guid_hash=EXCLUDED.machine_guid_hash, volume_serial_hash=EXCLUDED.volume_serial_hash,
                    smbios_uuid_hash=EXCLUDED.smbios_uuid_hash
                """, c);
            upsert.Parameters.AddWithValue("id", Guid.NewGuid()); upsert.Parameters.AddWithValue("account", account.Value);
            upsert.Parameters.AddWithValue("hash", fingerprint); upsert.Parameters.AddWithValue("signals", (short)body.SignalCount);
            upsert.Parameters.AddWithValue("machine", machineHash); upsert.Parameters.AddWithValue("volume", volumeHash);
            upsert.Parameters.AddWithValue("smbios", smbiosHash);
            await upsert.ExecuteNonQueryAsync(ct);
            await using var bind = new NpgsqlCommand("UPDATE sessions SET device_fingerprint_hash=@hash WHERE token_hash=@token AND revoked_at IS NULL", c);
            bind.Parameters.AddWithValue("hash", fingerprint); bind.Parameters.AddWithValue("token", tokenHash);
            await bind.ExecuteNonQueryAsync(ct);
            await using var linked = new NpgsqlCommand("SELECT count(DISTINCT account_id) FROM device_fingerprints WHERE fingerprint_hash=@hash", c);
            linked.Parameters.AddWithValue("hash", fingerprint);
            var linkedAccounts = Convert.ToInt32(await linked.ExecuteScalarAsync(ct));
            if (linkedAccounts > 1)
            {
                await using var log = new NpgsqlCommand("INSERT INTO security_events(id,account_id,event_type,severity,details) VALUES(@id,@account,'device_shared_across_accounts','warning',jsonb_build_object('fingerprintHash',@hash,'linkedAccounts',@count))", c);
                log.Parameters.AddWithValue("id", Guid.NewGuid()); log.Parameters.AddWithValue("account", account.Value);
                log.Parameters.AddWithValue("hash", fingerprint); log.Parameters.AddWithValue("count", linkedAccounts);
                await log.ExecuteNonQueryAsync(ct);
            }
            return Results.Ok(new { allowed = true, linkedAccounts, sharedDevice = linkedAccounts > 1 });
        }).RequireRateLimiting("telemetry");

        app.MapPost("/v1/security/events", async Task<IResult> (SecurityEventRequest body, HttpRequest request, Database db, CancellationToken ct) =>
        {
            var account = await AuthenticatePlayerAsync(request, db, ct, requireDevice: true);
            if (account is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(body.EventType) || body.EventType.Length > 80 ||
                !System.Text.RegularExpressions.Regex.IsMatch(body.EventType, "^[a-z0-9_]+$"))
                return Results.BadRequest(new { error = "Invalid event type." });
            var details = body.Details.ValueKind == JsonValueKind.Undefined ? "{}" : body.Details.GetRawText();
            if (details.Length > 8192) return Results.BadRequest(new { error = "Event details are too large." });
            var severity = body.EventType switch
            {
                "injector_jar_indicator" => "critical",
                "java_agent_argument" => "high",
                "module_loaded_from_user_writable_location" => "warning",
                "module_inventory_unavailable" or "jar_inspection_failed" => "info",
                _ => "warning"
            };
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("INSERT INTO security_events(id,account_id,event_type,severity,details) VALUES(@id,@account,@type,@severity,@details::jsonb)", c);
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("account", account.Value);
            cmd.Parameters.AddWithValue("type", body.EventType);
            cmd.Parameters.AddWithValue("severity", severity);
            cmd.Parameters.AddWithValue("details", details);
            await cmd.ExecuteNonQueryAsync(ct);
            return Results.Accepted();
        }).RequireRateLimiting("telemetry");

        app.MapGet("/v1/client/content", async Task<IResult> (HttpRequest request, Database db, IConfiguration config, CancellationToken ct) =>
        {
            var account = await AuthenticatePlayerAsync(request, db, ct, requireDevice: true);
            if (account is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                SELECT id,version,sha256,file_size FROM game_builds WHERE is_published ORDER BY created_at DESC LIMIT 1
                """, c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return Results.Json(new { code = "no_build", message = "Администратор ещё не опубликовал сборку." }, statusCode: 404);
            var build = new { id=rd.GetGuid(0), version=rd.GetString(1), sha256=rd.GetString(2), size=rd.GetInt64(3), downloadUrl="/v1/client/build/latest/download" };
            await rd.CloseAsync();
            await using var modsCmd = new NpgsqlCommand("SELECT id,name,version,sha256,file_size,mod_kind,file_name,'/v1/client/mods/' || id::text || '/download' FROM managed_mods WHERE is_enabled ORDER BY mod_kind DESC,name", c);
            await using var modsRd = await modsCmd.ExecuteReaderAsync(ct);
            var mods = new List<object>();
            while (await modsRd.ReadAsync(ct)) mods.Add(new { id=modsRd.GetGuid(0), name=modsRd.GetString(1), version=modsRd.GetString(2), sha256=modsRd.GetString(3), size=modsRd.GetInt64(4), kind=modsRd.GetString(5), fileName=modsRd.GetString(6), downloadUrl=modsRd.GetString(7) });
            return Results.Ok(new { build, mods });
        });

        app.MapGet("/v1/client/build/latest/download", async Task<IResult> (HttpRequest request, Database db, IConfiguration config, CancellationToken ct) =>
        {
            if (await AuthenticatePlayerAsync(request, db, ct, requireDevice: true) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT storage_name,file_name FROM game_builds WHERE is_published ORDER BY created_at DESC LIMIT 1", c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return Results.NotFound();
            var storage=rd.GetString(0); var name=rd.GetString(1); await rd.CloseAsync();
            var path=Path.Combine(GetContentRoot(config),"builds",storage);
            return File.Exists(path) ? Results.File(path,"application/zip",name,enableRangeProcessing:true) : Results.NotFound();
        });

        app.MapGet("/v1/client/mods/{modId:guid}/download", async Task<IResult> (Guid modId, HttpRequest request, Database db, IConfiguration config, CancellationToken ct) =>
        {
            if (await AuthenticatePlayerAsync(request, db, ct, requireDevice: true) is null) return Results.Unauthorized();
            await using var c = await db.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT storage_name,file_name FROM managed_mods WHERE id=@id AND is_enabled", c);
            cmd.Parameters.AddWithValue("id",modId);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            if(!await rd.ReadAsync(ct)) return Results.NotFound();
            var storage=rd.GetString(0); var name=rd.GetString(1); await rd.CloseAsync();
            var path=Path.Combine(GetContentRoot(config),"mods",storage);
            return File.Exists(path) ? Results.File(path,"application/java-archive",name,enableRangeProcessing:true) : Results.NotFound();
        });
    }

    private static async Task<Guid?> AuthenticateAdminAsync(HttpRequest request, Database db, CancellationToken ct)
    {
        var account = await AuthenticatePlayerAsync(request, db, ct);
        if (account is null) return null;
        await using var c = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT is_admin FROM accounts WHERE id=@id", c);
        cmd.Parameters.AddWithValue("id",account.Value);
        return (await cmd.ExecuteScalarAsync(ct) as bool?) == true ? account : null;
    }

    private static async Task<Guid?> AuthenticatePlayerAsync(HttpRequest request, Database db, CancellationToken ct, bool requireDevice = false)
    {
        var header=request.Headers.Authorization.ToString();
        if(!header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)) return null;
        var token=header[7..].Trim();
        if(token.Length is < 32 or > 128) return null;
        var hash=SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
        await using var c=await db.OpenConnectionAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            SELECT s.account_id FROM sessions s JOIN accounts a ON a.id=s.account_id
            WHERE s.token_hash=@hash AND s.expires_at>now() AND s.revoked_at IS NULL AND NOT a.is_banned
            AND NOT EXISTS(SELECT 1 FROM player_bans b WHERE b.account_id=a.id AND b.revoked_at IS NULL
              AND (b.expires_at IS NULL OR b.expires_at>now()))
            AND (s.device_fingerprint_hash IS NULL OR NOT EXISTS(
              SELECT 1 FROM device_bans db
              LEFT JOIN device_fingerprints df ON df.fingerprint_hash=s.device_fingerprint_hash
              WHERE db.revoked_at IS NULL AND (
                db.fingerprint_hash=s.device_fingerprint_hash OR
                (CASE WHEN db.machine_guid_hash IS NOT NULL AND db.machine_guid_hash=df.machine_guid_hash THEN 1 ELSE 0 END
                 + CASE WHEN db.volume_serial_hash IS NOT NULL AND db.volume_serial_hash=df.volume_serial_hash THEN 1 ELSE 0 END
                 + CASE WHEN db.smbios_uuid_hash IS NOT NULL AND db.smbios_uuid_hash=df.smbios_uuid_hash THEN 1 ELSE 0 END) >= 2)))
            AND (@requireDevice=FALSE OR s.device_fingerprint_hash IS NOT NULL)
            """,c);
        cmd.Parameters.AddWithValue("hash",hash);
        cmd.Parameters.AddWithValue("requireDevice", requireDevice);
        var result=await cmd.ExecuteScalarAsync(ct);
        return result is Guid id ? id : null;
    }

    private static string GetContentRoot(IConfiguration config) =>
        Path.GetFullPath(config["ACIVLLAS_CONTENT_ROOT"] ?? Environment.GetEnvironmentVariable("ACIVLLAS_CONTENT_ROOT") ?? Path.Combine(AppContext.BaseDirectory,"content"));

    private static async Task<string> HashFileAsync(string path,CancellationToken ct)
    {
        await using var stream=File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)).ToLowerInvariant();
    }

    private static void ValidateZip(string path)
    {
        using var archive=ZipFile.OpenRead(path);
        if(archive.Entries.Count is 0 or > 100000) throw new InvalidDataException("Build archive entry count is invalid.");
        long total=0;
        foreach(var entry in archive.Entries)
        {
            var normalized=entry.FullName.Replace('\\','/');
            if(normalized.StartsWith('/') || normalized.Split('/').Any(part=>part==".." || part==".") || normalized.Contains(':'))
                throw new InvalidDataException("Build archive contains an unsafe path.");
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Build archive contains a symbolic link.");
            total=checked(total+entry.Length);
            if(total>8L*1024*1024*1024) throw new InvalidDataException("Uncompressed build exceeds 8 GiB.");
        }
    }

    public sealed record BanRequest(string? Reason,DateTimeOffset? ExpiresAt);
    public sealed record ModStateRequest(bool Enabled);
    public sealed record DeviceBanRequest(string FingerprintHash, string? Reason);
    public sealed record DeviceRegistrationRequest(string FingerprintHash, string MachineGuidHash, string VolumeSerialHash, string? SmbiosUuidHash, int SignalCount);
    public sealed record SecurityEventRequest(string EventType, JsonElement Details);
}
