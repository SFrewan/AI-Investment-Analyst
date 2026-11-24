START TRANSACTION;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM paper_reference_snapshots) THEN
        RAISE EXCEPTION 'PaperReferenceData1RollbackRefused: % reference snapshot(s) and % reference version(s) exist; a downgrade would discard them. Forward fix only.',
            (SELECT count(*) FROM paper_reference_snapshots), (SELECT count(*) FROM paper_security_reference_versions);
    END IF;
END $$;

DROP TRIGGER trg_paper_security_reference_versions_append_only ON paper_security_reference_versions;
DROP TRIGGER trg_paper_reference_snapshots_append_only ON paper_reference_snapshots;
DROP FUNCTION paper_reference_append_only();
ALTER TABLE paper_security_reference_versions DROP CONSTRAINT fk_paper_security_reference_versions_securities;

DROP TABLE paper_security_reference_versions;

DROP TABLE paper_reference_snapshots;

DELETE FROM "__EFMigrationsHistory"
WHERE "MigrationId" = '20261124045601_PaperReferenceData1';

COMMIT;

