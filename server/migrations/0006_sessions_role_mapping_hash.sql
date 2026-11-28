-- Role mapping by AD objectSid: store the hash of the role mapping that granted each session.
BEGIN;

ALTER TABLE sessions ADD COLUMN role_mapping_hash TEXT;

PRAGMA user_version = 6;

COMMIT;
