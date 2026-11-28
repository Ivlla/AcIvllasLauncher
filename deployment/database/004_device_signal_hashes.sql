ALTER TABLE device_fingerprints ADD COLUMN IF NOT EXISTS machine_guid_hash CHAR(64) NULL;
ALTER TABLE device_fingerprints ADD COLUMN IF NOT EXISTS volume_serial_hash CHAR(64) NULL;
ALTER TABLE device_fingerprints ADD COLUMN IF NOT EXISTS smbios_uuid_hash CHAR(64) NULL;

ALTER TABLE device_bans ADD COLUMN IF NOT EXISTS machine_guid_hash CHAR(64) NULL;
ALTER TABLE device_bans ADD COLUMN IF NOT EXISTS volume_serial_hash CHAR(64) NULL;
ALTER TABLE device_bans ADD COLUMN IF NOT EXISTS smbios_uuid_hash CHAR(64) NULL;

CREATE INDEX IF NOT EXISTS ix_device_bans_machine_signal
    ON device_bans(machine_guid_hash) WHERE revoked_at IS NULL AND machine_guid_hash IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_device_bans_volume_signal
    ON device_bans(volume_serial_hash) WHERE revoked_at IS NULL AND volume_serial_hash IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_device_bans_smbios_signal
    ON device_bans(smbios_uuid_hash) WHERE revoked_at IS NULL AND smbios_uuid_hash IS NOT NULL;
