START TRANSACTION;

CREATE TABLE paper_reconciliations (
    account_id character varying(100) NOT NULL,
    sequence bigint NOT NULL,
    persistence_version integer NOT NULL,
    kind character varying(40) NOT NULL,
    occurred_at_utc timestamp with time zone NOT NULL,
    previous_successful_watermark_sequence bigint,
    compared_through_sequence bigint NOT NULL,
    statement_digest character(64) NOT NULL,
    internal_state_digest character(64) NOT NULL,
    relevant_order_count integer NOT NULL,
    matched_count integer NOT NULL,
    mismatch_count integer NOT NULL,
    status character varying(40) NOT NULL,
    CONSTRAINT "PK_paper_reconciliations" PRIMARY KEY (account_id, sequence),
    CONSTRAINT ck_paper_reconciliations_compared_through CHECK (compared_through_sequence = sequence),
    CONSTRAINT ck_paper_reconciliations_counts CHECK (relevant_order_count >= 0 AND matched_count >= 0 AND mismatch_count >= 0),
    CONSTRAINT ck_paper_reconciliations_kind CHECK (kind IN ('Reconcile', 'Resolve')),
    CONSTRAINT ck_paper_reconciliations_status CHECK ((status = 'Matched' AND mismatch_count = 0) OR (status = 'Mismatched' AND mismatch_count > 0)),
    CONSTRAINT ck_paper_reconciliations_version CHECK (persistence_version = 2),
    CONSTRAINT ck_paper_reconciliations_watermark_before CHECK (previous_successful_watermark_sequence IS NULL OR previous_successful_watermark_sequence < sequence),
    CONSTRAINT "FK_paper_reconciliations_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT
);

CREATE FUNCTION paper_ledger_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF session_user = 'paper_runtime' OR current_user = 'paper_runtime' THEN
        IF NEW.paper_account_id IS NULL OR NEW.paper_ordinal IS NULL THEN
            RAISE EXCEPTION USING ERRCODE = 'check_violation', CONSTRAINT = 'paper_marker_guard', TABLE = 'ledger_entries',
                MESSAGE = 'PaperMarkerRequired: paper_runtime may not write a ledger_entries row without paper_account_id and paper_ordinal.';
        END IF;
    END IF;
    RETURN NEW;
END $$;

CREATE FUNCTION paper_position_marker_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF session_user = 'paper_runtime' OR current_user = 'paper_runtime' THEN
        IF NEW.paper_account_id IS NULL OR NEW.security_id IS NULL OR NEW.sequence IS NULL THEN
            RAISE EXCEPTION USING ERRCODE = 'check_violation', CONSTRAINT = 'paper_marker_guard', TABLE = 'position_events',
                MESSAGE = 'PaperMarkerRequired: paper_runtime may not write a position_events row without paper_account_id, security_id and sequence.';
        END IF;
    END IF;
    RETURN NEW;
END $$;

CREATE TRIGGER trg_ledger_entries_paper_marker_guard BEFORE INSERT OR UPDATE ON ledger_entries
    FOR EACH ROW EXECUTE FUNCTION paper_ledger_marker_guard();

CREATE TRIGGER trg_position_events_paper_marker_guard BEFORE INSERT OR UPDATE ON position_events
    FOR EACH ROW EXECUTE FUNCTION paper_position_marker_guard();

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261122131100_PaperHardening1A', '8.0.10');

COMMIT;

