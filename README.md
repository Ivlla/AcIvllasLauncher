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

1. Start the AcIvllas API and PostgreSQL as described below.
2. Run the WPF launcher.
3. Enter the API URL and your server account credentials.
4. Confirm the Java 17 executable and Minecraft game directory.
5. Click **Open official Forge site**, download the Forge 1.20.1 installer, then click **Install Forge 1.20.1** and select the downloaded JAR. In the Forge installer choose **Install client** and select the same game directory configured in AcIvllas Launcher. The installer is run interactively rather than silently automated.
6. Click **Launch Minecraft**.

The launcher currently creates an offline Minecraft identity using the nickname entered in the launcher. This works only with servers configured for offline-mode or a compatible custom authentication layer. It does **not** authenticate a Microsoft/Mojang account and cannot join a normal online-mode server. The API access token is currently used only to unlock the launcher UI; it is not sent to or validated by the Minecraft server. Therefore API login alone does not secure entry to an offline-mode Minecraft server. Microsoft account authentication or a separately designed server-side authentication handshake is required before this can be used as a secure production launcher.

## Optional mods

1. Click **Open optional mods folder**.
2. Put optional mod `.jar` files in the `optional-mods` folder inside the selected Minecraft game directory.
3. Return to the launcher and click **Refresh list**.
4. Check the mods you want enabled, then launch the game.

The launcher copies enabled optional mods into the Minecraft `mods` directory using the `acivllas_optional_` filename prefix. On the next launch it removes only files recorded in its own `acivllas-managed-mods.json` manifest. It does not delete or overwrite unrelated user-installed mods. Mod JARs are executable code: only enable files from sources you trust. Required server mods should be installed separately and should not be treated as optional.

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
- Launcher-side integrity and process checks are best-effort telemetry, not proof that a hostile client is clean.
- The current launcher uses offline Minecraft identity; do not use it as an online-mode authentication solution.
- Optional mod JARs can execute arbitrary code. The launcher does not certify third-party mods.
- The launcher is a development build. Test Forge installation, mod compatibility, and server connectivity before distributing it.
