ALTER TABLE sessions ADD COLUMN IF NOT EXISTS device_fingerprint_hash CHAR(64) NULL;

CREATE TABLE IF NOT EXISTS device_bans (
    fingerprint_hash CHAR(64) PRIMARY KEY,
    reason VARCHAR(500) NOT NULL,
    actor_account_id UUID REFERENCES accounts(id),
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    revoked_at TIMESTAMPTZ NULL
);
CREATE INDEX IF NOT EXISTS ix_device_bans_active ON device_bans(fingerprint_hash) WHERE revoked_at IS NULL;
