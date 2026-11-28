# Security notes

- Serve the API only behind HTTPS. Do not expose it over plain HTTP.
- Keep database credentials and ECDSA signing private keys outside source control and outside client builds.
- Use a separate signing key for production releases; document rotation and key-revocation procedures before release.
- Add account provisioning through a trusted operator workflow; public registration is intentionally not implemented in this starter.
- Configure reverse-proxy request limits, structured audit logs, backups, and PostgreSQL network restrictions.
- Do not automatically ban solely because a module is unknown, a process is inaccessible, or a scan fails.
- Client-side anti-tamper and obfuscation increase attacker cost but cannot create a trusted execution environment on a user-controlled PC.
