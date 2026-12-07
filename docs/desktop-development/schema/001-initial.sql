-- Apply only to a new, empty database within the caller's transaction.
-- Set foreign_keys, journal_mode, synchronous and busy handling before it.

CREATE TABLE study_record (
    id TEXT PRIMARY KEY NOT NULL CHECK (length(id) > 0),
    kind TEXT NOT NULL CHECK (kind IN ('web', 'paper', 'note', 'ai')),
    title TEXT NOT NULL CHECK (length(trim(title)) > 0),
    summary TEXT NOT NULL DEFAULT '',
    source TEXT NOT NULL DEFAULT '',
    url TEXT NOT NULL DEFAULT '',
    url_key TEXT CHECK (url_key IS NULL OR (kind = 'web' AND length(url_key) > 0)),
    created_utc_ms INTEGER NOT NULL,
    created_offset_min INTEGER NOT NULL CHECK (created_offset_min BETWEEN -840 AND 840),
    updated_utc_ms INTEGER NOT NULL,
    review_first INTEGER NOT NULL DEFAULT 0 CHECK (review_first IN (0, 1)),
    revision INTEGER NOT NULL DEFAULT 1 CHECK (revision >= 1)
) STRICT;

CREATE INDEX study_record_by_creation ON study_record (created_utc_ms DESC, id);
CREATE INDEX study_record_by_review ON study_record (review_first, created_utc_ms DESC, id);
CREATE INDEX study_record_by_url_key ON study_record (url_key) WHERE url_key IS NOT NULL;

CREATE TABLE tag (
    id INTEGER PRIMARY KEY,
    display_name TEXT NOT NULL CHECK (length(trim(display_name)) > 0),
    normalized_name TEXT NOT NULL UNIQUE CHECK (length(normalized_name) > 0)
) STRICT;

CREATE TABLE study_record_tag (
    record_id TEXT NOT NULL REFERENCES study_record(id) ON DELETE CASCADE,
    tag_id INTEGER NOT NULL REFERENCES tag(id) ON DELETE CASCADE,
    ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
    PRIMARY KEY (record_id, tag_id),
    UNIQUE (record_id, ordinal)
) STRICT;

CREATE INDEX study_record_tag_by_tag ON study_record_tag (tag_id, record_id);

CREATE TABLE study_record_paper (
    record_id TEXT NOT NULL REFERENCES study_record(id) ON DELETE CASCADE,
    paper_id TEXT NOT NULL REFERENCES study_record(id) ON DELETE CASCADE,
    ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
    CHECK (record_id <> paper_id),
    PRIMARY KEY (record_id, paper_id),
    UNIQUE (record_id, ordinal)
) STRICT;

CREATE INDEX study_record_paper_by_paper ON study_record_paper (paper_id, record_id);

CREATE TRIGGER study_record_paper_requires_paper_on_insert
BEFORE INSERT ON study_record_paper
WHEN (SELECT kind FROM study_record WHERE id = NEW.paper_id) IS NOT 'paper'
BEGIN
    SELECT RAISE(ABORT, 'A paper link must target a paper');
END;

CREATE TRIGGER study_record_paper_requires_paper_on_update
BEFORE UPDATE OF paper_id ON study_record_paper
WHEN (SELECT kind FROM study_record WHERE id = NEW.paper_id) IS NOT 'paper'
BEGIN
    SELECT RAISE(ABORT, 'A paper link must target a paper');
END;

CREATE TRIGGER study_record_keeps_linked_paper_kind
BEFORE UPDATE OF kind ON study_record
WHEN OLD.kind = 'paper' AND NEW.kind <> 'paper'
     AND EXISTS (SELECT 1 FROM study_record_paper WHERE paper_id = OLD.id)
BEGIN
    SELECT RAISE(ABORT, 'A linked paper must retain its kind');
END;

CREATE TABLE workspace_setting (
    key TEXT PRIMARY KEY NOT NULL CHECK (length(key) > 0),
    value_json TEXT NOT NULL CHECK (json_valid(value_json))
) STRICT;

CREATE TABLE import_item (
    source_format TEXT NOT NULL,
    legacy_id TEXT NOT NULL CHECK (length(legacy_id) > 0),
    record_id TEXT REFERENCES study_record(id) ON DELETE SET NULL,
    content_sha256 TEXT NOT NULL CHECK (length(content_sha256) = 64 AND content_sha256 NOT GLOB '*[^0-9a-f]*'),
    imported_utc_ms INTEGER NOT NULL,
    PRIMARY KEY (source_format, legacy_id)
) STRICT;

CREATE INDEX import_item_by_record ON import_item (record_id) WHERE record_id IS NOT NULL;

CREATE TABLE import_issue (
    id INTEGER PRIMARY KEY,
    source_format TEXT NOT NULL,
    input_sha256 TEXT NOT NULL CHECK (length(input_sha256) = 64 AND input_sha256 NOT GLOB '*[^0-9a-f]*'),
    source_row_number INTEGER NOT NULL CHECK (source_row_number >= 1),
    legacy_id TEXT,
    code TEXT NOT NULL CHECK (length(code) > 0),
    related_legacy_id TEXT,
    reported_utc_ms INTEGER NOT NULL
) STRICT;

CREATE INDEX import_issue_by_legacy_id ON import_issue (source_format, legacy_id);

PRAGMA application_id = 1414743365;
PRAGMA user_version = 1;
