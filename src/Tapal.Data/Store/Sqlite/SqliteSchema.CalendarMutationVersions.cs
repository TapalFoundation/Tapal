namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string CalendarMutationVersionsMigrationId = "0041_calendar_mutation_versions";

    // Observation generations only: not import creation receipts or rollback authority.
    // No sidecar FK/cascade or recursive-delete-trigger setting is assumed. Triggers
    // validate before touching the event, then maintain metadata after the row changes.
    public const string CalendarMutationVersionsMigrationSql = """
        CREATE TABLE calendar_event_versions (
            event_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(event_id) = 'text'),
            incarnation TEXT NOT NULL CHECK(typeof(incarnation) = 'text'
                AND length(incarnation) = 32 AND instr(incarnation, char(0)) = 0
                AND incarnation NOT GLOB '*[^0-9a-f]*'),
            revision INTEGER NOT NULL CHECK(typeof(revision) = 'integer' AND revision >= 0)
        );

        -- Existing rows receive a fresh observation generation, not an inferred
        -- historical creation identity. The migration runner commits this together
        -- with all maintenance triggers and the schema_migrations acknowledgement.
        INSERT INTO calendar_event_versions(event_id, incarnation, revision)
        SELECT id, lower(hex(randomblob(16))), 0 FROM calendar_events;

        CREATE TRIGGER calendar_version_before_insert
        BEFORE INSERT ON calendar_events
        BEGIN
            -- Also runs before an UPSERT attempt: read-only validation here must
            -- not rotate a generation unless an actual INSERT/REPLACE succeeds.
            SELECT CASE WHEN EXISTS(SELECT 1 FROM calendar_events WHERE id IS NEW.id)
                AND NOT EXISTS(SELECT 1 FROM calendar_event_versions
                    WHERE event_id IS NEW.id AND typeof(event_id) = 'text'
                        AND typeof(incarnation) = 'text' AND length(incarnation) = 32
                        AND instr(incarnation, char(0)) = 0 AND incarnation NOT GLOB '*[^0-9a-f]*'
                        AND typeof(revision) = 'integer' AND revision >= 0)
                THEN RAISE(ABORT, 'Calendar replacement requires a valid existing row version.') END;
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM calendar_events WHERE id IS NEW.id)
                AND EXISTS(SELECT 1 FROM calendar_event_versions WHERE event_id IS NEW.id)
                THEN RAISE(ABORT, 'A dangling calendar row version cannot be adopted.') END;
        END;

        CREATE TRIGGER calendar_version_after_insert
        AFTER INSERT ON calendar_events
        BEGIN
            -- REPLACE may suppress the victim's DELETE triggers. Explicitly
            -- remove its metadata rather than rely on nested conflict policy.
            DELETE FROM calendar_event_versions WHERE event_id IS NEW.id;
            INSERT INTO calendar_event_versions(event_id, incarnation, revision)
            VALUES(NEW.id, lower(hex(randomblob(16))), 0);
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Calendar insertion did not establish a row version.') END;
        END;

        CREATE TRIGGER calendar_version_before_update
        BEFORE UPDATE ON calendar_events
        BEGIN
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM calendar_event_versions
                    WHERE event_id IS OLD.id AND typeof(event_id) = 'text'
                        AND typeof(incarnation) = 'text' AND length(incarnation) = 32
                        AND instr(incarnation, char(0)) = 0 AND incarnation NOT GLOB '*[^0-9a-f]*'
                        AND typeof(revision) = 'integer' AND revision >= 0)
                THEN RAISE(ABORT, 'Calendar update requires a valid existing row version.') END;
            SELECT CASE WHEN EXISTS(SELECT 1 FROM calendar_event_versions
                    WHERE event_id IS OLD.id AND revision >= 9223372036854775807)
                THEN RAISE(ABORT, 'Calendar row revision is exhausted.') END;
            -- An ID-changing UPDATE OR REPLACE can remove another event without
            -- recursive DELETE triggers. Validate that conflict victim as well.
            SELECT CASE WHEN NEW.id IS NOT OLD.id
                AND EXISTS(SELECT 1 FROM calendar_events WHERE id IS NEW.id)
                AND NOT EXISTS(SELECT 1 FROM calendar_event_versions
                    WHERE event_id IS NEW.id AND typeof(event_id) = 'text'
                        AND typeof(incarnation) = 'text' AND length(incarnation) = 32
                        AND instr(incarnation, char(0)) = 0 AND incarnation NOT GLOB '*[^0-9a-f]*'
                        AND typeof(revision) = 'integer' AND revision >= 0)
                THEN RAISE(ABORT, 'Calendar identity replacement requires a valid destination row version.') END;
            SELECT CASE WHEN NEW.id IS NOT OLD.id
                AND NOT EXISTS(SELECT 1 FROM calendar_events WHERE id IS NEW.id)
                AND EXISTS(SELECT 1 FROM calendar_event_versions WHERE event_id IS NEW.id)
                THEN RAISE(ABORT, 'A dangling destination calendar row version cannot be adopted.') END;
        END;

        CREATE TRIGGER calendar_version_after_update_same_id
        AFTER UPDATE ON calendar_events WHEN NEW.id IS OLD.id
        BEGIN
            -- Conservative invalidation includes byte-identical generic UPSERTs.
            UPDATE calendar_event_versions SET revision = revision + 1
            WHERE event_id IS NEW.id AND typeof(revision) = 'integer'
                AND revision >= 0 AND revision < 9223372036854775807;
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Calendar update did not advance its row version.') END;
        END;

        CREATE TRIGGER calendar_version_after_update_new_id
        AFTER UPDATE ON calendar_events WHEN NEW.id IS NOT OLD.id
        BEGIN
            DELETE FROM calendar_event_versions WHERE event_id IS OLD.id OR event_id IS NEW.id;
            INSERT INTO calendar_event_versions(event_id, incarnation, revision)
            VALUES(NEW.id, lower(hex(randomblob(16))), 0);
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Calendar identity update did not establish a new row version.') END;
        END;

        CREATE TRIGGER calendar_version_before_delete
        BEFORE DELETE ON calendar_events
        BEGIN
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM calendar_event_versions
                    WHERE event_id IS OLD.id AND typeof(event_id) = 'text'
                        AND typeof(incarnation) = 'text' AND length(incarnation) = 32
                        AND instr(incarnation, char(0)) = 0 AND incarnation NOT GLOB '*[^0-9a-f]*'
                        AND typeof(revision) = 'integer' AND revision >= 0)
                THEN RAISE(ABORT, 'Calendar deletion requires a valid existing row version.') END;
        END;

        CREATE TRIGGER calendar_version_after_delete
        AFTER DELETE ON calendar_events
        BEGIN
            DELETE FROM calendar_event_versions WHERE event_id IS OLD.id;
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Calendar deletion did not retire its row version.') END;
        END;
        """;
}
