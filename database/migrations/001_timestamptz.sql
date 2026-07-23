-- Migration 001: timestamp -> timestamptz (preserves the stored instant as UTC).
-- Apply manually to a running stack:
--   docker exec -i localdeploy-database psql -U localdeploy_user -d localdeploydb \
--     < database/migrations/001_timestamptz.sql
ALTER TABLE tasks ALTER COLUMN created_at TYPE timestamptz USING created_at AT TIME ZONE 'UTC';
ALTER TABLE tasks ALTER COLUMN updated_at TYPE timestamptz USING updated_at AT TIME ZONE 'UTC';
ALTER TABLE IF EXISTS activity_events ALTER COLUMN created_at TYPE timestamptz USING created_at AT TIME ZONE 'UTC';
