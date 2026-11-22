START TRANSACTION;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM paper_reconciliations) THEN
        RAISE EXCEPTION 'PaperHardening1ARollbackRefused: % reconciliation-persistence@2 record(s) exist; a downgrade would discard their summaries and misread their exception items as complete V1 records. Forward fix only.', (SELECT count(*) FROM paper_reconciliations);
    END IF;
END $$;

DROP TRIGGER trg_position_events_paper_marker_guard ON position_events;
DROP TRIGGER trg_ledger_entries_paper_marker_guard ON ledger_entries;
DROP FUNCTION paper_position_marker_guard();
DROP FUNCTION paper_ledger_marker_guard();

DROP TABLE paper_reconciliations;

DELETE FROM "__EFMigrationsHistory"
WHERE "MigrationId" = '20261122131100_PaperHardening1A';

COMMIT;

