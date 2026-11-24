START TRANSACTION;

CREATE TABLE paper_reference_snapshots (
    snapshot_digest character(64) NOT NULL,
    schema_version character varying(120) NOT NULL,
    source_identity character varying(120) NOT NULL,
    as_of_utc timestamp with time zone NOT NULL,
    produced_at_utc timestamp with time zone NOT NULL,
    security_count integer NOT NULL,
    company_count integer NOT NULL,
    identifier_count integer NOT NULL,
    imported_at_utc timestamp with time zone NOT NULL,
    CONSTRAINT "PK_paper_reference_snapshots" PRIMARY KEY (snapshot_digest),
    CONSTRAINT ck_paper_reference_snapshots_counts CHECK (security_count >= 0 AND company_count >= 0 AND identifier_count >= 0),
    CONSTRAINT ck_paper_reference_snapshots_digest CHECK (snapshot_digest ~ '^[0-9a-f]{64}$')
);

CREATE TABLE paper_security_reference_versions (
    security_id uuid NOT NULL,
    version integer NOT NULL,
    snapshot_digest character(64) NOT NULL,
    effective_from_as_of_utc timestamp with time zone NOT NULL,
    present boolean NOT NULL,
    instrument_class character varying(20) NOT NULL,
    instrument_class_source character varying(120) NOT NULL,
    record_digest character(64),
    CONSTRAINT "PK_paper_security_reference_versions" PRIMARY KEY (security_id, version),
    CONSTRAINT ck_paper_security_reference_versions_class CHECK (instrument_class IN ('Unknown', 'CommonEquity', 'PreferredEquity', 'Etf', 'Fund', 'Adr', 'Reit', 'Bond', 'Option', 'Other')),
    CONSTRAINT ck_paper_security_reference_versions_not_reserved CHECK (security_id::text NOT LIKE 'c0a7ed00-0000-0000-0000-%'),
    CONSTRAINT ck_paper_security_reference_versions_present_digest CHECK ((present AND record_digest IS NOT NULL) OR (NOT present AND record_digest IS NULL)),
    CONSTRAINT ck_paper_security_reference_versions_version CHECK (version >= 1),
    CONSTRAINT "FK_paper_security_reference_versions_paper_reference_snapshots~" FOREIGN KEY (snapshot_digest) REFERENCES paper_reference_snapshots (snapshot_digest) ON DELETE RESTRICT
);

CREATE INDEX ix_paper_reference_snapshots_as_of ON paper_reference_snapshots (as_of_utc);

CREATE INDEX "IX_paper_security_reference_versions_snapshot_digest" ON paper_security_reference_versions (snapshot_digest);

CREATE UNIQUE INDEX ux_paper_security_reference_versions_snapshot ON paper_security_reference_versions (security_id, snapshot_digest);

ALTER TABLE paper_security_reference_versions ADD CONSTRAINT fk_paper_security_reference_versions_securities FOREIGN KEY (security_id) REFERENCES securities (id) ON DELETE RESTRICT;
CREATE FUNCTION paper_reference_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'PaperReferenceAppendOnly: % on % is refused; reference evidence is append-only (a later snapshot appends a version)', TG_OP, TG_TABLE_NAME
        USING ERRCODE = 'check_violation';
END $$;
CREATE TRIGGER trg_paper_reference_snapshots_append_only BEFORE UPDATE OR DELETE ON paper_reference_snapshots FOR EACH ROW EXECUTE FUNCTION paper_reference_append_only();
CREATE TRIGGER trg_paper_security_reference_versions_append_only BEFORE UPDATE OR DELETE ON paper_security_reference_versions FOR EACH ROW EXECUTE FUNCTION paper_reference_append_only();

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261124045601_PaperReferenceData1', '8.0.10');

COMMIT;

