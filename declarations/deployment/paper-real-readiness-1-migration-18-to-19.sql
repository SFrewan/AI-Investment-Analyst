START TRANSACTION;

ALTER TABLE risk_assessments ADD strategy_id uuid;

ALTER TABLE paper_orders ADD strategy_id uuid;

CREATE TABLE paper_instruments (
    security_id uuid NOT NULL,
    instrument_kind character varying(20) NOT NULL,
    master_security_id uuid,
    display_symbol character varying(64) NOT NULL,
    registered_at_utc timestamp with time zone NOT NULL,
    registered_by character varying(120) NOT NULL,
    CONSTRAINT "PK_paper_instruments" PRIMARY KEY (security_id),
    CONSTRAINT ck_paper_instruments_kind CHECK (instrument_kind IN ('Synthetic', 'SecurityMaster')),
    CONSTRAINT ck_paper_instruments_master_not_reserved CHECK (instrument_kind <> 'SecurityMaster' OR security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%'),
    CONSTRAINT ck_paper_instruments_reference CHECK ((instrument_kind = 'SecurityMaster' AND master_security_id IS NOT NULL AND master_security_id = security_id) OR (instrument_kind = 'Synthetic' AND master_security_id IS NULL))
);

CREATE INDEX ix_paper_orders_account_strategy ON paper_orders (account_id, strategy_id);

CREATE UNIQUE INDEX ux_paper_instruments_master_security_id ON paper_instruments (master_security_id) WHERE master_security_id IS NOT NULL;

CREATE FUNCTION paper_instrument_kind_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.instrument_kind = 'Synthetic' AND EXISTS (SELECT 1 FROM securities WHERE id = NEW.security_id) THEN
        RAISE EXCEPTION 'PaperInstrumentSyntheticIsSecurityMaster: % is a Security Master security and cannot be registered as synthetic', NEW.security_id
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER trg_paper_instruments_kind_guard BEFORE INSERT OR UPDATE ON paper_instruments FOR EACH ROW EXECUTE FUNCTION paper_instrument_kind_guard();
ALTER TABLE paper_instruments ADD CONSTRAINT fk_paper_instruments_securities FOREIGN KEY (master_security_id) REFERENCES securities (id) ON DELETE RESTRICT;

INSERT INTO paper_instruments (security_id, instrument_kind, master_security_id, display_symbol, registered_at_utc, registered_by)
SELECT ids.security_id, 'Synthetic', NULL,
       coalesce((SELECT max(o.display_instrument) FROM paper_orders o WHERE o.security_id = ids.security_id), ''),
       now(), 'PaperRealReadiness1: reserved controlled-paper identity already carried by paper rows'
FROM (SELECT security_id FROM paper_orders
      UNION SELECT security_id FROM paper_fills
      UNION SELECT security_id FROM risk_assessments
      UNION SELECT security_id FROM position_events WHERE paper_account_id IS NOT NULL AND security_id IS NOT NULL) ids
WHERE ids.security_id::text LIKE 'c0a7ed00-0000-0000-0000-%'
  AND ids.security_id::text <> 'c0a7ed00-0000-0000-0000-000000000000'
  AND NOT EXISTS (SELECT 1 FROM securities s WHERE s.id = ids.security_id);

ALTER TABLE paper_orders ADD CONSTRAINT fk_paper_orders_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
ALTER TABLE paper_fills ADD CONSTRAINT fk_paper_fills_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
ALTER TABLE risk_assessments ADD CONSTRAINT fk_risk_assessments_paper_instruments FOREIGN KEY (security_id) REFERENCES paper_instruments (security_id) ON DELETE RESTRICT NOT VALID;
CREATE FUNCTION paper_position_instrument_guard() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = public AS $$
BEGIN
    -- A null identity is left to ck_position_events_paper_identity, which reports it as what it is.
    IF NEW.paper_account_id IS NOT NULL AND NEW.security_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM paper_instruments WHERE security_id = NEW.security_id) THEN
        RAISE EXCEPTION 'PaperInstrumentNotRegistered: a paper position event names SecurityId %, which is not in the paper instrument registry', NEW.security_id
            USING ERRCODE = 'foreign_key_violation';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER trg_position_events_paper_instrument_guard BEFORE INSERT OR UPDATE ON position_events FOR EACH ROW EXECUTE FUNCTION paper_position_instrument_guard();

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM paper_orders o WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = o.security_id)) THEN
        ALTER TABLE paper_orders VALIDATE CONSTRAINT fk_paper_orders_paper_instruments;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM paper_fills f WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = f.security_id)) THEN
        ALTER TABLE paper_fills VALIDATE CONSTRAINT fk_paper_fills_paper_instruments;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM risk_assessments r WHERE NOT EXISTS (SELECT 1 FROM paper_instruments i WHERE i.security_id = r.security_id)) THEN
        ALTER TABLE risk_assessments VALIDATE CONSTRAINT fk_risk_assessments_paper_instruments;
    END IF;
END $$;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261123203502_PaperRealReadiness1', '8.0.10');

COMMIT;

