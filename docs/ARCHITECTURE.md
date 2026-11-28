# AcIvllas Launcher — architecture

## Trust boundaries

1. The Windows launcher and Minecraft client are untrusted endpoints. A local check can be patched or its output forged by an attacker controlling the machine.
2. The API owns account state, session expiry/revocation, challenge lifecycle, signed release metadata, and audit decisions.
3. The Minecraft server independently validates gameplay and the AcIvllas server-side protocol. It must not grant privileges based only on a launcher-reported scan or hash list.

## Components

- `AcIvllas.Launcher`: minimal WPF host; visual design intentionally left to the project owner.
- `AcIvllas.Launcher.Core`: HTTP API client and launcher orchestration contracts.
- `AcIvllas.Security.Core`: file hashing primitives.
- `AcIvllas.Security.Integrity`: signed-manifest verification. Current implementation uses ECDSA P-256/SHA-256, which is supported by .NET without a third-party crypto dependency. The signing private key is server/build-side only.
- `AcIvllas.Security.Processes`: best-effort module inventory for the game process. Inventory is telemetry, not an automatic ban signal.
- `AcIvllas.Server.Api`: login and one-time challenge endpoints.
- `AcIvllas.Server.Core`: password hashing.
- `AcIvllas.Server.Infrastructure`: PostgreSQL access.
- `AcIvllas.Protocol`: versioned wire contracts.

## Session flow

1. User authenticates over HTTPS with a server-created account.
2. API returns a random 256-bit opaque bearer token. Only SHA-256(token) is stored in PostgreSQL.
3. Launcher requests a one-time challenge. The API stores only the nonce hash and a 60-second expiry.
4. Launcher returns the challenge ID and nonce. The API atomically consumes a matching, unexpired challenge, preventing replay.
5. This proves only possession of the session token and freshness of the exchange. It does not prove that the client is clean or genuine.
6. The Minecraft server separately enforces server-side gameplay and mod-protocol checks.

## Anti-injection strategy

- Collect narrowly scoped, best-effort module/process metadata for the game process.
- Compare required game files against a signed release manifest before launch.
- Treat unknown modules, inaccessible processes, and scan errors as risk signals requiring policy, not proof of cheating.
- Use server-side behavioral validation and protocol challenges. Never trust a client-supplied list of hashes as cryptographic proof of local state.
- No kernel driver, stealth, process tampering, or disabling of third-party security software is included.

## Next implementation milestones

1. Account provisioning tool and session logout/revocation.
2. Signed manifest publishing endpoint and launcher-side manifest downloader.
3. Minecraft/Forge asset and library resolver with pinned metadata and safe path handling.
4. Launch orchestration and process lifecycle management.
5. AcIvllas Forge 1.20.1 integration and server-side protocol implementation.
6. Audit log, rate limits per account/IP, ban workflow, monitoring, integration tests.
