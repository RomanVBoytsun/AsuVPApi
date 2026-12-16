CREATE SCHEMA IF NOT EXISTS api_journal;

CREATE TABLE IF NOT EXISTS api_journal.events (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    started_at timestamptz NOT NULL,
    duration_ms bigint NOT NULL CHECK (duration_ms >= 0),
    method text NOT NULL,
    route text,
    status_code integer CHECK (status_code BETWEEN 500 AND 599),
    request_id text
);

CREATE INDEX IF NOT EXISTS api_journal_events_lookup
    ON api_journal.events ((status_code IS NULL), started_at DESC, id DESC);
