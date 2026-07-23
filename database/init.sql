CREATE TABLE IF NOT EXISTS tasks (
    id SERIAL PRIMARY KEY,
    title VARCHAR(150) NOT NULL,
    description TEXT,
    status VARCHAR(50) NOT NULL DEFAULT 'Pending'
        CHECK (status IN ('Pending', 'In Progress', 'Completed', 'Blocked')),
    priority VARCHAR(50) NOT NULL DEFAULT 'Medium'
        CHECK (priority IN ('Low', 'Medium', 'High', 'Critical')),
    created_at TIMESTAMPTZ DEFAULT CURRENT_TIMESTAMP,
    updated_at TIMESTAMPTZ DEFAULT CURRENT_TIMESTAMP,
    CHECK (description IS NULL OR char_length(description) <= 2000)
);

INSERT INTO tasks (title, description, status, priority)
VALUES
    ('Set up LocalDeploy Lab database', 'Create PostgreSQL task table and seed data', 'In Progress', 'High')
ON CONFLICT DO NOTHING;
