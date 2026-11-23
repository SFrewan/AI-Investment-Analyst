START TRANSACTION;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM paper_accounts WHERE digest_version <> 1)
        OR EXISTS (SELECT 1 FROM paper_account_digest_transitions)
        OR EXISTS (SELECT 1 FROM paper_account_snapshots) THEN
        RAISE EXCEPTION 'PaperHardening1BRollbackRefusedAfterV2Transition: % @2 account(s), % transition anchor(s) and % snapshot(s) exist; a downgrade would leave pre-1B binaries reading @2 accounts. Forward fix only.',
            (SELECT count(*) FROM paper_accounts WHERE digest_version <> 1), (SELECT count(*) FROM paper_account_digest_transitions), (SELECT count(*) FROM paper_account_snapshots);
    END IF;
END $$;

DROP TABLE paper_account_digest_transitions;

DROP TABLE paper_account_snapshots;

DROP INDEX ix_paper_orders_account_active;

DROP INDEX ix_paper_orders_account_created;

DROP INDEX ix_paper_orders_account_last_transition;

DROP INDEX ix_paper_fills_account_filled;

ALTER TABLE paper_accounts DROP CONSTRAINT ck_paper_accounts_digest_version;

ALTER TABLE paper_accounts DROP CONSTRAINT ck_paper_accounts_last_snapshot;

ALTER TABLE paper_accounts DROP CONSTRAINT ck_paper_accounts_v1_digests;

ALTER TABLE paper_accounts DROP CONSTRAINT ck_paper_accounts_v2_heads;

ALTER TABLE paper_accounts DROP COLUMN digest_v2_commitment;

ALTER TABLE paper_accounts DROP COLUMN digest_version;

ALTER TABLE paper_accounts DROP COLUMN history_head;

ALTER TABLE paper_accounts DROP COLUMN last_snapshot_sequence;

ALTER TABLE paper_accounts DROP COLUMN ledger_head;

ALTER TABLE paper_accounts DROP COLUMN state_digest_v2;

ALTER TABLE paper_accounts ALTER COLUMN state_digest SET NOT NULL;

ALTER TABLE paper_accounts ALTER COLUMN audit_digest SET NOT NULL;

DELETE FROM "__EFMigrationsHistory"
WHERE "MigrationId" = '20261123152034_PaperHardening1B';

COMMIT;

