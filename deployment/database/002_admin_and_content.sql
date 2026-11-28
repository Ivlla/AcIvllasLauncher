ALTER TABLE accounts ADD COLUMN IF NOT EXISTS is_admin BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE accounts ADD COLUMN IF NOT EXISTS updated_at TIMESTAMPTZ NOT NULL DEFAULT now();

CREATE TABLE IF NOT EXISTS player_bans (
    id UUID PRIMARY KEY,
    account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    reason VARCHAR(500) NOT NULL,
    actor_account_id UUID REFERENCES accounts(id),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    expires_at TIMESTAMPTZ NULL,
    revoked_at TIMESTAMPTZ NULL
);
CREATE INDEX IF NOT EXISTS ix_player_bans_account_active
    ON player_bans(account_id) WHERE revoked_at IS NULL;

CREATE TABLE IF NOT EXISTS game_builds (
    id UUID PRIMARY KEY,
    version VARCHAR(80) NOT NULL UNIQUE,
    file_name VARCHAR(180) NOT NULL,
    storage_name VARCHAR(80) NOT NULL UNIQUE,
    sha256 CHAR(64) NOT NULL,
    file_size BIGINT NOT NULL,
    is_published BOOLEAN NOT NULL DEFAULT FALSE,
    uploaded_by UUID REFERENCES accounts(id),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_game_builds_published ON game_builds(is_published, created_at DESC);

CREATE TABLE IF NOT EXISTS managed_mods (
    id UUID PRIMARY KEY,
    name VARCHAR(180) NOT NULL,
    version VARCHAR(80) NOT NULL,
    file_name VARCHAR(180) NOT NULL,
    storage_name VARCHAR(80) NOT NULL UNIQUE,
    sha256 CHAR(64) NOT NULL,
    file_size BIGINT NOT NULL,
    mod_kind VARCHAR(16) NOT NULL CHECK (mod_kind IN ('required', 'optional')),
    is_enabled BOOLEAN NOT NULL DEFAULT TRUE,
    uploaded_by UUID REFERENCES accounts(id),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_managed_mods_enabled ON managed_mods(is_enabled, mod_kind);

CREATE TABLE IF NOT EXISTS security_events (
    id UUID PRIMARY KEY,
    account_id UUID REFERENCES accounts(id) ON DELETE SET NULL,
    event_type VARCHAR(80) NOT NULL,
    severity VARCHAR(16) NOT NULL CHECK (severity IN ('info', 'warning', 'high', 'critical')),
    details JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_security_events_created ON security_events(created_at DESC);

CREATE TABLE IF NOT EXISTS device_fingerprints (
    id UUID PRIMARY KEY,
    account_id UUID NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    fingerprint_hash CHAR(64) NOT NULL,
    signal_count SMALLINT NOT NULL,
    first_seen_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_seen_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    UNIQUE(account_id, fingerprint_hash)
);
CREATE INDEX IF NOT EXISTS ix_device_fingerprints_hash ON device_fingerprints(fingerprint_hash);
