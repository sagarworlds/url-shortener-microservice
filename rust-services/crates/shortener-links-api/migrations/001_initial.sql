CREATE TABLE IF NOT EXISTS links (
    id UUID PRIMARY KEY,
    code VARCHAR(32) NOT NULL,
    destination_url TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NULL,
    owner_id TEXT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ix_links_code ON links (code);

CREATE TABLE IF NOT EXISTS outbox_messages (
    id UUID PRIMARY KEY,
    type TEXT NOT NULL,
    payload TEXT NOT NULL,
    occurred_at TIMESTAMPTZ NOT NULL,
    dispatched_at TIMESTAMPTZ NULL
);

CREATE INDEX IF NOT EXISTS ix_outbox_messages_dispatched_at ON outbox_messages (dispatched_at);
