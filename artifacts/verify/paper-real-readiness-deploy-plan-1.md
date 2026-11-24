# PAPER-REAL-READINESS-DEPLOY-PLAN-1 — real-security paper data foundation: plan and rehearsal

Mode: PLAN / VERIFY / REHEARSE ONLY. No real-Paper write, no Production write, no real-security execution.
Declaration: `declarations/deployment/paper-real-readiness-deploy-plan-1.json`.

## 1. Baseline

| Item | Value |
|---|---|
| HEAD at start | `4e88251a32df4df483945785497895c437188c3d` (PAPER-REAL-READINESS-1) |
| Real Paper | `ai_investment_paper` on 5433, cluster `7703897153962947100`, 18 migrations (`20261123152034_PaperHardening1B`), runtime policy 3 |
| Paper accounts | controlled-paper-soak-1, controlled-paper-soak-2, controlled-paper-synthetic-1 — all digest version 2 |
| Production | `ai_investment` on 5432, cluster `7678349747360292516`, 15 migrations, 55 securities |
| Full-suite baseline | 6320 passed / 0 failed / 153 skipped / 6473 total |
| Closing censuses | see Verification (taken at the end of this stage) |

## 2. Migration 19

- Exact id `20261123203502_PaperRealReadiness1`. Its predecessor is `20261123152034_PaperHardening1B`. The id is pinned by `PaperPersistenceMigration.RealReadiness1Id` and by the manifest test.
- Reviewed SQL `paper-real-readiness-1-migration-18-to-19.sql`, sha256 prefix `62f76f645a6db3cc`. Each rehearsal regenerated the SQL with `dotnet ef` and compared it: **regenerated = reviewed**.
- Down script `…-19-to-18.sql` (`5314f9424a2e1793`). It carries `PaperRealReadiness1RollbackRefused`.
- Status: **PLANNED, NOT DEPLOYED**. Applied only to disposable copies.

Migration 20 (new in this stage) is `20261124045601_PaperReferenceData1`. It adds the reference-snapshot provenance table and the point-in-time reference version table (§8–§10).
- Up script `510e6cd533cf8497`; down script `f7ecd9f5bacc59f9` (it carries `PaperReferenceData1RollbackRefused`).
- Classified CREATED_NOT_DEPLOYED.
- The shipping build still requires only migrations 16–19. When 20 is absent, the reference gate reports NotEvaluable; it never passes.

## 3. Target identity

`Assert-PaperRolloutTarget` admits only:
- port 5433 on the loopback;
- the paper cluster id;
- either `ai_investment_paper` or a name matching `^ai_investment_penv1_[0-9a-f]{12}_disposable$`.

The `-Database` parameter rejects `ai_investment` (exit 1, validation). The gated test refuses a Paper connection unless all of these hold: port 5433, the expected role, and a disposable name. The only exception is the operator import against `ai_investment_paper`, which additionally requires the token.

## 4. Backup plan

1. Quiesce the writer.
2. `-Step Backup -Label prereadiness`, then `-Step RestoreVerify -Label prereadiness`. The restore check is a deparse-normalised schema comparison plus a census.
3. `ReadinessApply19` refuses on real Paper unless a restore-verified prereadiness backup exists and its sha256 matches (exit 171).
4. After the import, take `-Label postreadiness` (expected 20 migrations) and run RestoreVerify.

The rehearsal source was `ai_investment_paper-20261123T185241Z-fd69502-posttransition.dump`, the latest restore-verified real-Paper backup (18, all accounts digest version 2).

## 5. Grants

- Policy 4 (migration 19) = policy 3 + SELECT on `paper_instruments` and `securities`.
- Policy 5 (migration 20) = policy 4 + SELECT on `paper_reference_snapshots` and `paper_security_reference_versions`. That is 47 tables.
- The runtime gets **no INSERT/UPDATE/DELETE** on the registry, the Security Master or the reference tables. Only the operator role (`paper_migrator`) imports.
- `Grant-Target` applies each policy right after its migration, and the privilege diff must be empty.
- Pinned by `PaperRuntimePrivilegeTests` and `PaperReadinessDeployPlanRuleTests.Policy_five_…`.

## 6. Security Master required fields

| Table | Fields copied | Source |
|---|---|---|
| companies | id, name, cik, created_at_utc, updated_at_utc | Production |
| securities | id, company_id, created_at_utc | Production |
| security_identifiers | id, security_id, kind, value, valid_from, valid_to, source_id | Production |
| instrument class | `Unknown` / `NoAuthoritativeInstrumentClassSource` | none exists (§11) |

Production has no listing, venue, currency or listing-status data. Those gates stay NotEvaluable, and nothing is synthesised for them.

## 7. Production read-only export

`-Step ReferenceSnapshot` → `SecurityMasterExporter.ExportAsync`:
- The connection is opened with `Options=-c default_transaction_read_only=on`. The exporter refuses unless `SHOW transaction_read_only` = `on`.
- The exporter contains no write SQL. This is pinned by a rule test.
- The Production census is taken before and after the export and must be identical (exit 169 otherwise).
- The step never overwrites an existing snapshot file (exit 168).

The rehearsal export ran on 2026-11-24:
- 55 securities, 55 companies, 94 identifiers; every instrument class `Unknown`.
- Content digest `e7f7c7b1765c93e4fc5f6829a3e695b67f69bb44df76d7df2d2c460638384d3d`.
- File sha256 `7d67839f…1cda75`.
- **production-census-unchanged=True** (15 migrations).
- The file contains no credential, username or personal identifier.

## 8. Canonical snapshot

Schema `security-master-snapshot@1`.
- Records are ordered by id, and the JSON field order is fixed.
- Each record has its own record digest.
- The content digest (SHA-256) covers: the schema, the as-of time, the source identity (cluster id, database, migration count, last migration), the counts, the companies and the records. It excludes the production time.
- Tests prove:
  - input order and production time do not change the digest;
  - any change to a ticker, the as-of time or the class does change it;
  - the JSON round-trips byte for byte.

## 9. Paper import

`SecurityMasterImporter.ImportAsync` runs as one serializable transaction under an advisory lock, as `paper_migrator`.
1. **Validate before any write.** Possible refusals: schema, digest, duplicate security/company/identifier, invalid temporal range, reserved synthetic id, company missing.
2. **Idempotency.** If the digest is already held, the outcome is AlreadyImported.
3. **Ordering.** A snapshot older than the latest import is refused.
4. **Identity checks** against what is already held: SecurityCompanyMutation, SyntheticIdentityCollision, IdentifierMutation. Only closing an open `valid_to` is accepted.
5. **Inserts.** Companies and securities are inserted verbatim (existing rows are left untouched). Identifiers are appended.
6. **Registration.** Each security is registered in `paper_instruments` as `SecurityMaster`, referencing its local security.
7. **Versions.** A reference version is appended only when the record changed. A security that disappeared gets an ended version.

A registration does not make a security eligible (§19).

## 10. Point-in-time rules

- Identifier validity intervals are kept exactly. A later snapshot may close an open interval but never rewrite one.
- Reference versions are append-only. `trg_*_append_only` refuses UPDATE and DELETE for every role (`PaperReferenceAppendOnly`). Nothing is ever deleted.
- A security missing from a later snapshot gets `present=false`. Eligibility then fails with `EndedInLatestReferenceSnapshot`. Historical paper evidence that references it stays resolvable.
- The state at time T is the latest version whose snapshot as-of is ≤ T.
- The export takes securities created ≤ as-of and identifiers valid_from ≤ as-of.

## 11. Instrument class

- Model: `InstrumentClass { Unknown, CommonEquity, PreferredEquity, Etf, Fund, Adr, Reit, Bond, Option, Other }`. Only CommonEquity is in scope. Unknown → `null` → InstrumentEligibility **NotEvaluable**.
- Source: **NONE**. Production holds no instrument-type data, so the gap code is `NoAuthoritativeInstrumentClassSource`.
- The class is never guessed from ticker format, name or CIK.
- All 55 securities are `Unknown`.
- InstrumentClassModelResolved = YES; InstrumentClassSourceResolved = **NO** (open gap).

## 12. Identity conflict rules

| Conflict | Result |
|---|---|
| Same SecurityId, different CompanyId | Refused `SecurityCompanyMutation` (whole import) |
| SecurityId already registered as Synthetic | Refused `SyntheticIdentityCollision` |
| SecurityId in the reserved `c0a7ed00-0000-0000-0000-` range | Refused `ReservedSyntheticIdentity` (validation; also a DB check) |
| Same identifier id, changed value/kind/security/from | Refused `IdentifierMutation` |
| Same identifier id, open `valid_to` now closed | Accepted (point-in-time close) |
| Ticker reused by another security | Irrelevant: identity is never matched by ticker, symbol, name or CIK. A rule test asserts that no importer SQL keys on them |
| Arbitrary unregistered GUID | Not in the Security Master → `NotInSecurityMaster` Fail |

## 13. Dedicated account design

`RealSecurityPaperAccountPolicy`:
- Account id `controlled-real-security-paper-1`, currency USD.
- Provisioning is `CapitalOwnerDecisionRequired` until owner-approved capital > 0 exists. Any other id is `NotTheDedicatedAccount`.
- The account accepts only instruments registered as `SecurityMaster` that are not in the reserved range. It never accepts synthetic instruments.
- It accepts only owner-approved strategies, and none are approved.
- `AuthorizesExecution` is a constant `false`.
- The controlled synthetic accounts stay synthetic-only.

**Not created** on real Paper.

## 14. Capital owner decision

`InitialPaperCapital = OWNER_DECISION_REQUIRED`. No amount was invented. The rehearsal used an explicitly test-labelled 1000 USD on a test-only account id, on a disposable copy only.

## 15. Strategy owner decisions

- Real strategies: `DEFINED_NOT_ENABLED`.
- Risk-cap values: `OWNER_DECISION_REQUIRED`; none were invented.
- The rehearsal strategy is labelled `TEST-ONLY-NOT-OWNER-APPROVED` and existed only on the disposable copy.
- The controlled synthetic strategy stays synthetic-only and is rejected by the dedicated-account policy.

## 16. Project contact owner input

`ProjectContactDeploymentValue = OWNER_INPUT_REQUIRED`. No email or domain was invented, and there is no fallback to developer, OS or git identity. The provider stays fail-closed (PAPER-REAL-READINESS-1).

## 17. Shari'ah blocker

`QualifiedExternalShariahApproval = PENDING`. The Shari'ah gate has no passing branch; a rule test pins that. No security was registered as approved, and no determination was created. In the rehearsal, all 55 securities failed this gate with `QualifiedExternalShariahApprovalPending`.

## 18. Disposable rehearsal

Command: `-Step RehearseReadinessDeploy -File <posttransition dump> -Snapshot <export>`. Each run restores two disposable copies and drops both afterwards. It ran **twice: GREEN both times**.

1. Policy 3 grants; then a "pre" record of every existing piece of paper state: headers, snapshots, anchors, fills, ledger, positions, audit, orders, assessments.
2. On each copy: reviewed 18→19 (policy 4), then 19→20 (policy 5). The regenerated SQL equals the reviewed SQL. 19 applied in 203–351 ms; 20 in 107–163 ms.
3. Existing state is **unchanged**. The risk projection is healthy and history verified GREEN for all three accounts. There are 3 Synthetic registrations and 0 SecurityMaster registrations.
4. Import of the real snapshot: **Imported — 55 securities, 94 identifiers, 55 versions, 55 registrations**. A re-import returned **AlreadyImported**.
5. All 55 registrations reference their local security. There are no reserved ids, no orphans and no synthetic collisions, and the four registry foreign keys are validated. Existing paper state is still unchanged.
6. 55-security wall (§19): **0 executable**.
7. A TEST-ONLY account `rehearsal-test-only-real-security-paper` was funded with test-labelled 1000 USD, with a TEST-ONLY strategy. The real-security order was **refused**, and 0 orders were written. The refusal code was `InvalidRequest`, because the shipping instrument source does not quote real securities. The order never reached a venue.
8. Rollback: 20→19 after the import was **refused** (`PaperReferenceData1RollbackRefused`) and the copy stayed at 20. On the clean copy, 20→19→18 succeeded and the recorded state was identical.

A first attempt exposed a rehearsal-harness defect: the test clock had sub-microsecond ticks, which the store refuses with `PrecisionExceeded`. The fix was in the test, not the store; the store's refusal is correct.

Integration tests on the shared test DB (`PaperReferenceDataTests`) cover:
- canonicalisation and every validation refusal;
- import, idempotency, closing an identifier, ending a security, each mutation refusal, the older-snapshot refusal and the append-only refusals;
- readiness facts: Pass identity, NotEvaluable class, Fail Shari'ah, Fail switch, Fail for an ended security, Fail for an arbitrary GUID.

## 19. 55-security wall

- Production (read-only session), `ControlledPaperRealSecurityWallTests`: **55 checked, 0 eligible, 55 refused**.
- Disposable copy after the import, read as `paper_runtime`: **55 checked, 0 executable**. Every security has:
  - SecurityMasterIntegrity Pass;
  - InstrumentEligibility NotEvaluable (`InstrumentClassNotRecorded`);
  - Shari'ah Fail (pending);
  - RealSecurityPaperSwitch Fail (disabled).

RealSecurityWall55Of55 = YES.

## 20. Rollback

- **Before the import:** the reviewed down scripts 20→19→18 are clean. This was proven on the copy, and the state matched the pre-record.
- **After the import:** both 20 and 19 refuse to roll back, because the reference evidence and the SecurityMaster registrations are append-only evidence. The only route is a forward fix.
- **Last resort:** restore the prereadiness backup. That discards the import, which is acceptable because no economic row references a real security; the wall holds.

## 21. Approvals

| Token | Covers | Does not cover |
|---|---|---|
| `AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19` | migrations 19 and 20, policy 4/5 grants, Security Master reference import | dedicated account creation/funding, real-security execution, network acquisition, Shari'ah approval, RealSecurityPaperEnabled |

The token is enforced at script load, before any connection. These cases were exercised:
- `ReadinessApply19` without the token: exit 9.
- `ReadinessApply20` with the wrong token: exit 9.
- `ReadinessImportReference` without the token: exit 9.
- `-Database ai_investment`: rejected by validation.

## 22. Blocker matrix

| Blocker | Status | Owner action |
|---|---|---|
| Migration 19/20 on real Paper | BLOCKED (planned, rehearsed) | `AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19` |
| Security Master reference import on real Paper | BLOCKED (rehearsed) | same token |
| Instrument-class source | BLOCKED — no authoritative source | choose/approve a source (no network acquisition authorised) |
| Listing/venue/currency status | NOT_EVALUABLE — no source | owner decision |
| Dedicated account | DESIGNED, NOT CREATED | InitialPaperCapital decision + separate authorisation |
| Real strategy risk caps | OWNER_DECISION_REQUIRED | owner values |
| Project contact | OWNER_INPUT_REQUIRED | owner value |
| Qualified external Shari'ah approval | PENDING | external approval |
| RealSecurityPaperEnabled | FALSE | separate, later stage |
| Live venue | DISABLED | out of scope |

## 23. Exact future execution sequence

This runs only after the owner gives `AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19`.

1. `-Step HardeningPreflight`; read-only census. Expect 18 migrations and policy 3.
2. Quiesce the writer.
3. `-Step Backup -Label prereadiness`, then `-Step RestoreVerify -Label prereadiness`.
4. `-Step ReadinessApply19 -ReadinessApproval <token>`: 18→19, policy 4, privilege diff empty.
5. `-Step ReadinessApply20 -ReadinessApproval <token>`: 19→20, policy 5, privilege diff empty.
6. `-Step ReferenceSnapshot`: a fresh read-only Production export. The Production census must be unchanged.
7. `-Step ReadinessImportReference -Snapshot <file> -ReadinessApproval <token>`.
8. `-Step Backup -Label postreadiness`, then `-Step RestoreVerify -Label postreadiness`.
9. Read-only verification:
   - census at 20;
   - history GREEN for all three accounts;
   - registry 3 Synthetic + 55 SecurityMaster;
   - wall 55 checked / 0 executable.
10. `-Step AppStart`. RealSecurityPaperEnabled stays false.

Stop on any non-zero exit. Steps 4–7 are idempotent: each reports ALREADY or AlreadyImported when repeated.

## 24. Readiness flags

| Flag | Value |
|---|---|
| PlanOnly | YES |
| Migration19ExactIdVerified | YES |
| Migration19ReviewedSqlVerified | YES |
| SecurityMasterExportDesigned | YES |
| SecurityMasterImportDesigned | YES |
| SecurityMasterPointInTimePreserved | YES |
| ProductionReadOnlySource | YES |
| InstrumentClassModelResolved | YES |
| InstrumentClassSourceResolved | NO |
| DedicatedRealSecurityPaperAccountDesigned | YES |
| RealStrategyPolicyDesigned | YES |
| DisposableMigration19RehearsalGreen | YES |
| SecurityMasterImportRehearsalGreen | YES |
| RealSecurityWall55Of55 | YES |
| RealPaperWrite | NO |
| ProductionWrite | NO |
| DedicatedRealSecurityPaperAccountCreated | NO |
| RealStrategyRiskValuesApproved | NO |
| ProjectContactDeploymentValueAvailable | NO |
| RealSecurityPaperEnabled | NO |
| LiveVenueEnabled | NO |
| QualifiedExternalShariahApproval | PENDING |

## Verification

**Verdict: GREEN (plan / verify / rehearse).** Nothing was deployed. Real-security execution remains BLOCKED, and every remaining blocker (§22) is explicit and fails closed.

All of the following were executed on 2026-11-24 against the working tree that this stage commits (parent `4e88251`, SDK 8.0.417, no installer running):

- **`scripts\build-check.cmd`:** Build succeeded, 0 warnings, 0 errors.
- **Focused tests:**

  | Scope | Result |
  |---|---|
  | Domain `PaperRealReadiness*` | 12 passed |
  | Architecture: `PaperReadinessDeployPlanRuleTests` and the updated Paper* rule pins | 43 passed |
  | Api: `PaperApplicationCompatibilityTests`, `ProductionDeploymentDom5cTests` | 17 passed |
  | Integration: `PaperReferenceDataTests` and the deploy-rehearsal guard | 5 passed, 1 gated skip (the rehearsal itself, run through the script in §18) |
  | Integration: `PaperRuntimePrivilege*` | 2 passed, 1 gated skip |

- **Per project** (`dotnet test <csproj> -c Release`): every project passed with 0 failures. Domain 1,777; Architecture 484; Dashboard 145; Api 1,876 (+112 skipped); Integration 910 (+42 skipped).
- **`scripts\run-full-suite.cmd`:** **6,332 passed / 0 failed / 154 skipped / 6,486 total.**

  | Project | Passed | Skipped |
  |---|---:|---:|
  | Domain | 1,777 | |
  | Application | 746 | |
  | Dashboard | 145 | |
  | Safety | 394 | |
  | Architecture | 484 | |
  | Api | 1,876 | 112 |
  | Integration | 910 | 42 |

  Against the 6,320 / 153 / 6,473 baseline:
  - Domain +2, Architecture +5, Integration +5 passed and +1 skipped (the gated readiness-deploy rehearsal);
  - that is +12 passed and +1 skipped, all of them this stage's new tests.

  Every skipped test is behind a named `AIINV_*` switch. This was checked from the TRX results; the three DOM-5A messages are gated by `AIINV_GATE6_REHEARSAL_DOM5A` and are unchanged since the parent commit.

- **Test database first:** before the suite ran, a read-only exact row count of `ai_investment_tests` found no landed evidence: 47 tables; rows only in `__EFMigrationsHistory` (20), `determinations` (1) and `paper_instruments` (23).
- **Disposable readiness-deploy rehearsal** (§18): GREEN in two runs, recorded in `paper-real-readiness-deploy-plan-1/rd-*.log`.
- **Real-security wall** (read-only Production session, `ControlledPaperRealSecurityWallTests`): 55 checked, 0 eligible, 55 refused.
- **Semantic replay** (`scripts\run-semantic-replay.ps1`, two fresh runs): ALL RECEIPTS REPRODUCED both times. The 23/23 generated files are byte-identical run to run; only the 12 timestamped logs differ.
- **Security** (`dotnet list package --vulnerable --include-transitive`): Critical 0, High 0. AngleSharp 1.1.2 is Moderate and test-only (Dashboard.Tests), unchanged from the baseline.
- **Credential and personal-identifier scan of the 36 changed files:** 0 values. The only `Password=` occurrences are variable interpolations in the rollout script.
- **Closing read-only census:**
  - real Paper (`-Step HardeningPreflight`): 18 migrations (`20261123152034_PaperHardening1B`), digest `29f32a67…`, identical to the closing census of PAPER-HARDENING-ROLLOUT-CLOSE. All 3 accounts are Normal, risk is Healthy (469/469), there are 0 unmarked rows, 0 writer sessions and 0 API processes;
  - `-Step Census`: `4392bfc9…`, identical at the start (05:41Z) and the end (10:02Z) of this stage;
  - Production: 15 migrations, `322e9554…`, unchanged; 0 paper roles and 0 paper databases.
- **Not executed in this stage, by design:** migrations 19 and 20 on real Paper, the reference import on real Paper, and account creation. All of these wait for `AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19` and the owner decisions in §22.

Production migration count 15; real Paper migration count 18. RealPaperWrite NO; ProductionWrite NO.
