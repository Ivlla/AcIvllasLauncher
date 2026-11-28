# AcIvllas Launcher

Windows launcher for the AcIvllas Minecraft server, targeting Minecraft Forge 1.20.1.

## Requirements

- Windows 10/11 x64
- .NET 10 SDK (to build the launcher)
- Java 17 x64 (`java.exe`) for Minecraft 1.20.1 / Forge
- A server account provisioned by the operator and access to the launcher API

## Build

From the repository root:

```powershell
dotnet restore ./AcIvllasLauncher.sln
dotnet build ./AcIvllasLauncher.sln -c Release
```

The WPF launcher project is `src/Launcher/AcIvllas.Launcher`. Forge installation is performed with the official interactive installer; this launcher does not silently download or install Forge.

## First launch

1. Start PostgreSQL and the AcIvllas API as described below, and apply all database migrations.
2. An administrator must publish a build ZIP and enable the required/optional mod JARs in the admin panel.
3. Run the WPF launcher, enter the API URL and server account credentials, and accept the disclosed device-fingerprint notice.
4. Confirm the Java 17 executable and Minecraft game directory.
5. Select only the optional mods approved by the server administrator.
6. Click **Launch Minecraft**. The launcher downloads the published build, verifies its SHA-256, safely extracts it into the game directory, installs required mods and selected approved optional mods, and moves all other local JARs out of the active `mods` folder into quarantine.
7. If the selected game directory does not contain a Forge 1.20.1 profile, the launcher downloads the recommended Forge build from the official Forge Maven repository and runs its supported headless `--installClient` action automatically. A minimal `launcher_profiles.json` is created only when neither standard nor Microsoft Store launcher profile exists, because the official Forge installer requires that file. The launcher verifies the installed profile before starting Minecraft. Game and Forge installer logs are stored in `%LOCALAPPDATA%\\AcIvllasLauncher\\logs`.

The build ZIP must contain files with paths relative to the Minecraft game directory (for example `versions/...`, `libraries/...`, `assets/...`, and server-managed configuration files). Do not include `mods/`, `saves/`, `screenshots/`, `logs/`, or player-specific `options.txt` in the build ZIP: the launcher reapplies the verified build on every launch. Upload each mod separately through the admin panel and classify it as required or optional. The launcher manages the active `mods` directory from this administrator-approved list only. Forge installation is automated using the official installer in headless client-install mode. Players can also open the official Forge download page with **Сайт Forge**.

The launcher currently creates an offline Minecraft identity using the nickname entered in the launcher. This works only with servers configured for offline-mode or a compatible custom authentication layer. It does **not** authenticate a Microsoft/Mojang account and cannot join a normal online-mode server. The API access token authorizes content downloads and security telemetry, but it is not sent to or validated by the Minecraft server. Therefore API login and hardware bans alone do not secure direct access to an offline-mode Minecraft server. Microsoft account authentication or a separately designed server-side authentication handshake is required before this can be used as a secure production launcher.

## Administrator panel and server-managed content

The API serves the administrator panel at `/admin`. Sign in with an account that has the database `is_admin` flag. Promote the first trusted operator manually after creating the account:

```sql
UPDATE accounts SET is_admin = TRUE WHERE username = 'your_admin_login';
```

The panel currently provides:
- player list and active ban history, ban and unban actions;
- upload of ZIP game builds, SHA-256 calculation, and publication;
- upload of approved JAR mods as **required** or **optional**, plus enable/disable controls;
- security event history and basic server counters;
- device fingerprint review, linked-account correlation, and hardware bans/unbans.

Players cannot upload or select arbitrary local mods through the launcher. The optional-mod picker displays only mods uploaded and enabled by administrators. The client content API exposes only the currently published build and enabled administrator-managed mods. Required/optional classification is controlled by staff. The launcher consumes the authenticated content manifest, verifies each downloaded file against its SHA-256 and expected size, installs required mods and selected administrator-approved optional mods, and quarantines unapproved local JARs before game launch.

The launcher requests consent before device registration. It derives separate SHA-256 hashes for Windows MachineGuid, the system-volume serial, and (when available) the SMBIOS system UUID, plus a composite fingerprint. Only hashes are sent/stored; raw identifiers never leave the device. The API binds the composite fingerprint to the session, correlates reuse across accounts, and enforces a device ban when at least two stored hardware signals still match (or the composite fingerprint matches exactly). With three signals, changing one identifier alone does not clear the ban. This is not TPM attestation: a determined attacker can spoof multiple Windows/firmware identifiers or patch the client, so it is difficult to bypass casually but not impossible.

Content files are stored outside the database in `ACIVLLAS_CONTENT_ROOT` (defaults to an API-local `content` directory). Set this to a persistent directory with sufficient disk space and back it up. Use HTTPS for any non-local deployment. Do not expose the database or operator credentials to players.

### Database migration

For a fresh Docker database, `docker compose` mounts all four schema scripts and PostgreSQL applies them on first initialization. For an existing database, apply the migrations manually in order:

```powershell
docker compose -f deployment/docker/docker-compose.yml exec -T postgres psql -U acivllas -d acivllas -f /docker-entrypoint-initdb.d/002_admin_and_content.sql
docker compose -f deployment/docker/docker-compose.yml exec -T postgres psql -U acivllas -d acivllas -f /docker-entrypoint-initdb.d/003_device_bans.sql
docker compose -f deployment/docker/docker-compose.yml exec -T postgres psql -U acivllas -d acivllas -f /docker-entrypoint-initdb.d/004_device_signal_hashes.sql
```

The Docker entrypoint initialization scripts do not rerun on an already initialized persistent volume.

## Run the API locally

1. Start PostgreSQL using `deployment/docker/docker-compose.yml` and set `POSTGRES_PASSWORD` in a local `.env` file.
2. Set `ACIVLLAS_DB` to a PostgreSQL connection string, for example `Host=localhost;Port=5432;Database=acivllas;Username=acivllas;Password=...`.
3. Run `dotnet run --project src/Server/AcIvllas.Server.Api`.

Account creation is intentionally not exposed publicly. Create accounts with the trusted operator tool:

```powershell
dotnet run --project src/Server/AcIvllas.AccountTool -- serveradmin
```

The password is entered without echo and must be at least 12 characters. Do not distribute this tool to players.

## Security and current limitations

- API login is separate from Minecraft/Microsoft account authentication.
- Launcher-side injection telemetry inspects Java agent arguments, loaded native modules from user-writable download/desktop locations, and JAR manifests/classes associated with Java instrumentation (including the previously analyzed `net/java/n.class`, `net/java/f.class`, and `net/java/l.class` indicators). Findings are sent to the admin panel; they are not an automatic ban verdict.
- Module enumeration cannot detect every manual-map or memory-only injection technique. Unknown modules, overlays, GPU drivers, and security tools can cause false positives. Use multiple signals and human review; do not permanently ban solely on one event.
- The current launcher uses offline Minecraft identity; do not use it as an online-mode authentication solution.
- Mod JARs can execute arbitrary code. Only upload trusted, reviewed JARs as an administrator; the launcher verifies hashes but does not sandbox Java code.
- The launcher is a development build. Test Forge installation, mod compatibility, and server connectivity before distributing it.
