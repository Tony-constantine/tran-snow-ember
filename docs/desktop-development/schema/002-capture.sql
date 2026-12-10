-- Apply to a validated version 1 database within the caller's transaction.
-- The original capture and generated material live alongside editable study records.

CREATE TABLE record_capture (
    record_id TEXT PRIMARY KEY NOT NULL REFERENCES study_record(id) ON DELETE CASCADE,
    title TEXT NOT NULL CHECK (length(trim(title)) > 0),
    original_url TEXT NOT NULL,
    source TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('web', 'paper', 'note', 'ai')),
    scope TEXT NOT NULL CHECK (scope IN ('link', 'accessible', 'selection')),
    original_text TEXT NOT NULL,
    document_identity TEXT NOT NULL DEFAULT '',
    source_key TEXT CHECK (source_key IS NULL OR length(source_key) > 0),
    content_sha256 TEXT NOT NULL CHECK (length(content_sha256) = 64 AND content_sha256 NOT GLOB '*[^0-9a-f]*'),
    CHECK ((scope = 'link' AND original_text = '') OR (scope <> 'link' AND length(original_text) > 0))
) STRICT;

-- A NULL source key never participates in exact deduplication. Some applications
-- only expose a window title and may display several independent documents under it.
CREATE UNIQUE INDEX record_capture_identity ON record_capture (source_key, scope, content_sha256)
    WHERE source_key IS NOT NULL;

CREATE TABLE capture_summary (
    record_id TEXT PRIMARY KEY NOT NULL REFERENCES record_capture(record_id) ON DELETE CASCADE,
    state TEXT NOT NULL CHECK (state IN ('pending', 'running', 'completed', 'failed')),
    token TEXT NOT NULL DEFAULT '',
    generated_summary TEXT NOT NULL DEFAULT '',
    suggested_tags_json TEXT NOT NULL DEFAULT '[]' CHECK (json_type(suggested_tags_json) = 'array'),
    error TEXT NOT NULL DEFAULT '',
    updated_utc_ms INTEGER NOT NULL,
    CHECK ((state = 'running') = (length(token) > 0)),
    CHECK ((state = 'completed') = (length(generated_summary) > 0)),
    CHECK ((state = 'failed') = (length(error) > 0))
) STRICT;

CREATE INDEX capture_summary_pending ON capture_summary (updated_utc_ms, record_id) WHERE state = 'pending';

PRAGMA user_version = 2;
