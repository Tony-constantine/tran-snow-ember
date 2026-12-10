-- Apply to a validated version 2 database within the caller's transaction.
-- A blank editable summary normally falls back to the generated main idea.
-- Remember when the user intentionally clears it, including during generation.
ALTER TABLE study_record ADD COLUMN summary_cleared INTEGER NOT NULL DEFAULT 0 CHECK (summary_cleared IN (0, 1));

PRAGMA user_version = 3;
