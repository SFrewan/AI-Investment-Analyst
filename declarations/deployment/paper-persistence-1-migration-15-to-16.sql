START TRANSACTION;

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM position_events) THEN
        RAISE EXCEPTION 'LegacyPositionIdentityMigrationRequired: % position_events row(s) exist without an authoritative SecurityId; no ticker is mapped to a SecurityId. Resolve them under a separate governed stage before applying this migration.', (SELECT count(*) FROM position_events);
    END IF;
END $$;

ALTER TABLE position_events ADD paper_account_id character varying(100);

ALTER TABLE position_events ADD security_id uuid;

ALTER TABLE position_events ADD sequence bigint;

ALTER TABLE ledger_entries ADD paper_account_id character varying(100);

ALTER TABLE ledger_entries ADD paper_ordinal integer;

CREATE TABLE paper_accounts (
    account_id character varying(100) NOT NULL,
    currency character varying(3) NOT NULL,
    state character varying(40) NOT NULL,
    reconciliation_required boolean NOT NULL,
    sequence bigint NOT NULL,
    ledger_entry_count integer NOT NULL,
    state_digest character varying(64) NOT NULL,
    audit_digest character varying(64) NOT NULL,
    CONSTRAINT "PK_paper_accounts" PRIMARY KEY (account_id)
);

CREATE TABLE risk_assessments (
    assessment_id uuid NOT NULL,
    proposal_id uuid NOT NULL,
    security_id uuid NOT NULL,
    evaluated_at_utc timestamp with time zone NOT NULL,
    decision character varying(40) NOT NULL,
    policy_version character varying(120) NOT NULL,
    policy_digest character varying(64) NOT NULL,
    portfolio_digest character varying(64) NOT NULL,
    market_snapshot_digest character varying(64) NOT NULL,
    input_digest character varying(64) NOT NULL,
    assessment_digest character varying(64) NOT NULL,
    sizing_status character varying(40),
    sizing_maximum_quantity numeric,
    sizing_maximum_notional numeric,
    sizing_currency character varying(3),
    sizing_binding_constraint character varying(40),
    sizing_reason character varying(40),
    CONSTRAINT "PK_risk_assessments" PRIMARY KEY (assessment_id)
);

CREATE TABLE paper_audit_entries (
    account_id character varying(100) NOT NULL,
    sequence bigint NOT NULL,
    at_utc timestamp with time zone NOT NULL,
    kind character varying(40) NOT NULL,
    subject character varying(200) NOT NULL,
    detail text NOT NULL,
    CONSTRAINT "PK_paper_audit_entries" PRIMARY KEY (account_id, sequence),
    CONSTRAINT "FK_paper_audit_entries_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT
);

CREATE TABLE paper_orders (
    order_intent_id uuid NOT NULL,
    account_id character varying(100) NOT NULL,
    proposal_id uuid NOT NULL,
    security_id uuid NOT NULL,
    display_instrument character varying(64) NOT NULL,
    side character varying(40) NOT NULL,
    quantity numeric NOT NULL,
    order_type character varying(40) NOT NULL,
    limit_price numeric,
    time_in_force character varying(40) NOT NULL,
    created_at_utc timestamp with time zone NOT NULL,
    risk_assessment_id uuid NOT NULL,
    policy_decision_id uuid NOT NULL,
    idempotency_key character varying(200) NOT NULL,
    execution_mode character varying(40) NOT NULL,
    opportunity_id uuid NOT NULL,
    currency character varying(3) NOT NULL,
    reservation_price numeric NOT NULL,
    state character varying(40) NOT NULL,
    filled_quantity numeric NOT NULL,
    remaining_quantity numeric NOT NULL,
    needs_reconciliation boolean NOT NULL,
    last_transition_sequence bigint NOT NULL,
    CONSTRAINT "PK_paper_orders" PRIMARY KEY (order_intent_id),
    CONSTRAINT ck_paper_orders_execution_mode_paper CHECK (execution_mode = 'Paper'),
    CONSTRAINT ck_paper_orders_quantity_positive CHECK (quantity > 0),
    CONSTRAINT "FK_paper_orders_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT
);

CREATE TABLE paper_reconciliation_items (
    id uuid NOT NULL,
    account_id character varying(100) NOT NULL,
    sequence bigint NOT NULL,
    ordinal integer NOT NULL,
    occurred_at_utc timestamp with time zone NOT NULL,
    subject character varying(200) NOT NULL,
    order_intent_id uuid,
    status character varying(40) NOT NULL,
    detail text NOT NULL,
    CONSTRAINT "PK_paper_reconciliation_items" PRIMARY KEY (id),
    CONSTRAINT "FK_paper_reconciliation_items_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT
);

CREATE TABLE risk_limit_results (
    assessment_id uuid NOT NULL,
    ordinal integer NOT NULL,
    kind character varying(40) NOT NULL,
    status character varying(40) NOT NULL,
    observed_value numeric,
    limit_value numeric,
    unit character varying(40) NOT NULL,
    reason character varying(40) NOT NULL,
    explanation text NOT NULL,
    CONSTRAINT "PK_risk_limit_results" PRIMARY KEY (assessment_id, ordinal),
    CONSTRAINT "FK_risk_limit_results_risk_assessments_assessment_id" FOREIGN KEY (assessment_id) REFERENCES risk_assessments (assessment_id) ON DELETE RESTRICT
);

CREATE TABLE paper_fills (
    fill_id character varying(80) NOT NULL,
    order_intent_id uuid NOT NULL,
    account_id character varying(100) NOT NULL,
    security_id uuid NOT NULL,
    side character varying(40) NOT NULL,
    quantity numeric NOT NULL,
    reference_price numeric NOT NULL,
    fill_price numeric NOT NULL,
    slippage_per_unit numeric NOT NULL,
    currency character varying(3) NOT NULL,
    fees numeric NOT NULL,
    filled_at_utc timestamp with time zone NOT NULL,
    fill_number integer NOT NULL,
    fill_policy_version character varying(120) NOT NULL,
    slippage_model character varying(120) NOT NULL,
    fee_model character varying(120) NOT NULL,
    market_snapshot_digest character varying(64) NOT NULL,
    CONSTRAINT "PK_paper_fills" PRIMARY KEY (fill_id),
    CONSTRAINT ck_paper_fills_quantity_positive CHECK (quantity > 0),
    CONSTRAINT ck_paper_fills_reference_price_positive CHECK (reference_price > 0),
    CONSTRAINT "FK_paper_fills_paper_orders_order_intent_id" FOREIGN KEY (order_intent_id) REFERENCES paper_orders (order_intent_id) ON DELETE RESTRICT
);

CREATE TABLE paper_order_transitions (
    order_intent_id uuid NOT NULL,
    sequence bigint NOT NULL,
    account_id character varying(100) NOT NULL,
    from_state character varying(40) NOT NULL,
    to_state character varying(40) NOT NULL,
    at_utc timestamp with time zone NOT NULL,
    reason text NOT NULL,
    CONSTRAINT "PK_paper_order_transitions" PRIMARY KEY (order_intent_id, sequence),
    CONSTRAINT "FK_paper_order_transitions_paper_orders_order_intent_id" FOREIGN KEY (order_intent_id) REFERENCES paper_orders (order_intent_id) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_position_events_paper_account_sequence ON position_events (paper_account_id, sequence);

ALTER TABLE position_events ADD CONSTRAINT ck_position_events_paper_identity CHECK (paper_account_id IS NULL OR (security_id IS NOT NULL AND sequence IS NOT NULL));

CREATE UNIQUE INDEX ux_ledger_entries_paper_account_ordinal ON ledger_entries (paper_account_id, paper_ordinal);

ALTER TABLE ledger_entries ADD CONSTRAINT ck_ledger_entries_paper_scope CHECK ((paper_account_id IS NULL) = (paper_ordinal IS NULL));

CREATE UNIQUE INDEX ux_paper_fills_order_fill_number ON paper_fills (order_intent_id, fill_number);

CREATE UNIQUE INDEX ux_paper_order_transitions_account_sequence ON paper_order_transitions (account_id, sequence);

CREATE UNIQUE INDEX ux_paper_orders_account_idempotency_key ON paper_orders (account_id, idempotency_key);

CREATE UNIQUE INDEX ux_paper_reconciliation_items_account_sequence_ordinal ON paper_reconciliation_items (account_id, sequence, ordinal);

CREATE INDEX ix_risk_assessments_evaluated_at_utc ON risk_assessments (evaluated_at_utc);

ALTER TABLE ledger_entries ADD CONSTRAINT "FK_ledger_entries_paper_accounts_paper_account_id" FOREIGN KEY (paper_account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT;

ALTER TABLE position_events ADD CONSTRAINT "FK_position_events_paper_accounts_paper_account_id" FOREIGN KEY (paper_account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261103075910_PaperPersistence1', '8.0.10');

COMMIT;

