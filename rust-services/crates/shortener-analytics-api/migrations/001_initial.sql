CREATE TABLE IF NOT EXISTS daily_click_counts (
    code TEXT NOT NULL,
    date DATE NOT NULL,
    count INTEGER NOT NULL,
    PRIMARY KEY (code, date)
);

CREATE TABLE IF NOT EXISTS processed_events (
    event_id UUID PRIMARY KEY,
    processed_at TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS link_owners (
    code TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL
);
