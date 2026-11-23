START TRANSACTION;

ALTER TABLE paper_accounts ALTER COLUMN state_digest DROP NOT NULL;

ALTER TABLE paper_accounts ALTER COLUMN audit_digest DROP NOT NULL;

ALTER TABLE paper_accounts ADD digest_v2_commitment character(64);

ALTER TABLE paper_accounts ADD digest_version integer NOT NULL DEFAULT 1;

ALTER TABLE paper_accounts ADD history_head character(64);

ALTER TABLE paper_accounts ADD last_snapshot_sequence bigint NOT NULL DEFAULT 0;

ALTER TABLE paper_accounts ADD ledger_head character(64);

ALTER TABLE paper_accounts ADD state_digest_v2 character(64);

CREATE TABLE paper_account_snapshots (
    account_id character varying(100) NOT NULL,
    snapshot_sequence bigint NOT NULL,
    snapshot_schema_version integer NOT NULL,
    digest_version integer NOT NULL,
    accounting_policy_version character varying(120) NOT NULL,
    history_chain_version character varying(120) NOT NULL,
    ledger_entry_count bigint NOT NULL,
    history_head character(64) NOT NULL,
    ledger_head character(64) NOT NULL,
    commitment character(64) NOT NULL,
    state_digest character(64) NOT NULL,
    snapshot_digest character(64) NOT NULL,
    boundary_occurred_at_utc timestamp with time zone,
    boundary_sequence bigint,
    payload bytea NOT NULL,
    kind character varying(40) NOT NULL,
    created_at_utc timestamp with time zone NOT NULL,
    CONSTRAINT "PK_paper_account_snapshots" PRIMARY KEY (account_id, snapshot_sequence),
    CONSTRAINT ck_paper_account_snapshots_chain_version CHECK (history_chain_version = 'paper-history-chain@2'),
    CONSTRAINT ck_paper_account_snapshots_digest_version CHECK (digest_version = 2),
    CONSTRAINT ck_paper_account_snapshots_kind CHECK (kind IN ('Transition', 'Threshold', 'Rebuild')),
    CONSTRAINT ck_paper_account_snapshots_payload CHECK (octet_length(payload) > 0),
    CONSTRAINT ck_paper_account_snapshots_schema_version CHECK (snapshot_schema_version = 1),
    CONSTRAINT ck_paper_account_snapshots_sequence CHECK (snapshot_sequence > 0 AND ledger_entry_count >= 0),
    CONSTRAINT "FK_paper_account_snapshots_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT
);

CREATE TABLE paper_account_digest_transitions (
    account_id character varying(100) NOT NULL,
    transition_id character(64) NOT NULL,
    transition_sequence bigint NOT NULL,
    v1_state_digest character(64) NOT NULL,
    v1_audit_digest character(64) NOT NULL,
    v1_order_count bigint NOT NULL,
    v1_transition_count bigint NOT NULL,
    v1_fill_count bigint NOT NULL,
    v1_audit_count bigint NOT NULL,
    v1_ledger_count bigint NOT NULL,
    v1_position_event_count bigint NOT NULL,
    v1_reconciliation_count bigint NOT NULL,
    v2_history_head character(64) NOT NULL,
    v2_ledger_head character(64) NOT NULL,
    v2_commitment character(64) NOT NULL,
    v2_state_digest character(64) NOT NULL,
    snapshot_digest character(64) NOT NULL,
    accounting_policy_version character varying(120) NOT NULL,
    digest_version integer NOT NULL,
    transition_tool_version character varying(120) NOT NULL,
    transitioned_at_utc timestamp with time zone NOT NULL,
    operator_reference character varying(200) NOT NULL,
    CONSTRAINT "PK_paper_account_digest_transitions" PRIMARY KEY (account_id),
    CONSTRAINT ck_paper_account_digest_transitions_counts CHECK (v1_order_count >= 0 AND v1_transition_count >= 0 AND v1_fill_count >= 0 AND v1_audit_count >= 0 AND v1_ledger_count >= 0 AND v1_position_event_count >= 0 AND v1_reconciliation_count >= 0),
    CONSTRAINT ck_paper_account_digest_transitions_sequence CHECK (transition_sequence > 0),
    CONSTRAINT ck_paper_account_digest_transitions_version CHECK (digest_version = 2),
    CONSTRAINT "FK_paper_account_digest_transitions_paper_accounts_account_id" FOREIGN KEY (account_id) REFERENCES paper_accounts (account_id) ON DELETE RESTRICT,
    CONSTRAINT "FK_paper_account_digest_transitions_snapshot" FOREIGN KEY (account_id, transition_sequence) REFERENCES paper_account_snapshots (account_id, snapshot_sequence) ON DELETE RESTRICT
);

CREATE INDEX ix_paper_orders_account_active ON paper_orders (account_id) WHERE state NOT IN ('Filled', 'Cancelled', 'Rejected', 'Expired', 'Resolved');

CREATE INDEX ix_paper_orders_account_created ON paper_orders (account_id, created_at_utc DESC, order_intent_id);

CREATE INDEX ix_paper_orders_account_last_transition ON paper_orders (account_id, last_transition_sequence);

CREATE INDEX ix_paper_fills_account_filled ON paper_fills (account_id, filled_at_utc DESC, order_intent_id, fill_number DESC);

ALTER TABLE paper_accounts ADD CONSTRAINT ck_paper_accounts_digest_version CHECK (digest_version IN (1, 2));

ALTER TABLE paper_accounts ADD CONSTRAINT ck_paper_accounts_last_snapshot CHECK (last_snapshot_sequence >= 0 AND last_snapshot_sequence <= sequence);

ALTER TABLE paper_accounts ADD CONSTRAINT ck_paper_accounts_v1_digests CHECK (digest_version = 2 OR (state_digest IS NOT NULL AND audit_digest IS NOT NULL));

ALTER TABLE paper_accounts ADD CONSTRAINT ck_paper_accounts_v2_heads CHECK (digest_version = 1 OR (history_head IS NOT NULL AND ledger_head IS NOT NULL AND digest_v2_commitment IS NOT NULL AND state_digest_v2 IS NOT NULL));

CREATE INDEX ix_paper_account_digest_transitions_snapshot ON paper_account_digest_transitions (account_id, transition_sequence);

CREATE UNIQUE INDEX ux_paper_account_digest_transitions_transition_id ON paper_account_digest_transitions (transition_id);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261123152034_PaperHardening1B', '8.0.10');

COMMIT;

