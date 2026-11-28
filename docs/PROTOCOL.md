# Initial API protocol

All routes are versioned under `/v1` and require HTTPS.

- `POST /v1/auth/login`: username/password; returns an opaque 12-hour bearer token.
- `POST /v1/security/challenge`: bearer-authenticated; creates a random 256-bit one-time nonce with a 60-second expiry.
- `POST /v1/security/proof`: bearer-authenticated; consumes the matching challenge once.

The initial proof endpoint is a replay-protection/liveness primitive only. It is not an attestation mechanism. The next protocol revision must add signed release metadata and the Forge server handshake without pretending that a client can prove its own integrity to a hostile local administrator.
