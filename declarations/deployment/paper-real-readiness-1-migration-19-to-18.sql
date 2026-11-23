START TRANSACTION;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM paper_orders WHERE strategy_id IS NOT NULL)
        OR EXISTS (SELECT 1 FROM risk_assessments WHERE strategy_id IS NOT NULL)
        OR EXISTS (SELECT 1 FROM paper_instruments WHERE instrument_kind = 'SecurityMaster' OR registered_by NOT LIKE 'PaperRealReadiness1:%') THEN
        RAISE EXCEPTION 'PaperRealReadiness1RollbackRefused: % order(s) and % assessment(s) carry a strategy and % instrument registration(s) are not this migration''s backfill; a downgrade would erase them. Forward fix only.',
            (SELECT count(*) FROM paper_orders WHERE strategy_id IS NOT NULL), (SELECT count(*) FROM risk_assessments WHERE strategy_id IS NOT NULL),
            (SELECT count(*) FROM paper_instruments WHERE instrument_kind = 'SecurityMaster' OR registered_by NOT LIKE 'PaperRealReadiness1:%');
    END IF;
END $$;

DROP TRIGGER trg_position_events_paper_instrument_guard ON position_events;
DROP FUNCTION paper_position_instrument_guard();
ALTER TABLE risk_assessments DROP CONSTRAINT fk_risk_assessments_paper_instruments;
ALTER TABLE paper_fills DROP CONSTRAINT fk_paper_fills_paper_instruments;
ALTER TABLE paper_orders DROP CONSTRAINT fk_paper_orders_paper_instruments;
DROP TRIGGER trg_paper_instruments_kind_guard ON paper_instruments;
DROP FUNCTION paper_instrument_kind_guard();

DROP TABLE paper_instruments;

DROP INDEX ix_paper_orders_account_strategy;

ALTER TABLE risk_assessments DROP COLUMN strategy_id;

ALTER TABLE paper_orders DROP COLUMN strategy_id;

DELETE FROM "__EFMigrationsHistory"
WHERE "MigrationId" = '20261123203502_PaperRealReadiness1';

COMMIT;

