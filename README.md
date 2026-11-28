# AcIvllas Launcher

Private Windows launcher and server security platform for Minecraft Forge 1.20.1.

## Requirements

- .NET 10 SDK
- Windows 10/11 x64 for the WPF launcher
- PostgreSQL 17 (Docker Compose is provided for local development)

## Build

From the repository root:

```powershell
dotnet restore .\AcIvllasLauncher.sln
dotnet build .\AcIvllasLauncher.sln -c Release
```

## Run the API locally

1. Start PostgreSQL using `deployment/docker/docker-compose.yml` and set `POSTGRES_PASSWORD` in a local `.env` file.
2. Set `ACIVLLAS_DB` to a PostgreSQL connection string, for example `Host=localhost;Port=5432;Database=acivllas;Username=acivllas;Password=...`.
3. Run `dotnet run --project src/Server/AcIvllas.Server.Api`.

Account creation is intentionally not exposed publicly in this starter. Add an operator-only provisioning workflow before using the API with real players.

## Current status

This is the first development scaffold, not a production-ready anti-cheat or complete Minecraft launcher. The WPF shell is intentionally plain. Minecraft downloading, Java runtime management, account provisioning, signed-manifest distribution, server-side Forge integration, and automated tests remain to be implemented.

## Create the first server account

After the database schema has been initialized, set `ACIVLLAS_DB` and run:

```powershell
dotnet run --project src/Server/AcIvllas.AccountTool -- serveradmin
```

The password is entered without echo and must be at least 12 characters. This tool is intended for trusted server operators only; do not distribute it to players.
