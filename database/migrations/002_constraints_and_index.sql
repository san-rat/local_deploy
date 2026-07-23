-- Migration 002: add task constraints and activity index.
-- Apply manually to a running stack:
--   docker exec -i localdeploy-database psql -U localdeploy_user -d localdeploydb \
--     < database/migrations/002_constraints_and_index.sql
-- The index statement requires activity_events to exist; the activity service creates it on first run.
ALTER TABLE tasks ADD CONSTRAINT tasks_status_check
    CHECK (status IN ('Pending', 'In Progress', 'Completed', 'Blocked'));
ALTER TABLE tasks ADD CONSTRAINT tasks_priority_check
    CHECK (priority IN ('Low', 'Medium', 'High', 'Critical'));
ALTER TABLE tasks ADD CONSTRAINT tasks_description_length_check
    CHECK (description IS NULL OR char_length(description) <= 2000);
CREATE INDEX IF NOT EXISTS idx_activity_events_created_at
    ON activity_events (created_at DESC);
