# PAPER-REAL-READINESS-1 — real-security paper readiness engineering

Stage: READINESS ENGINEERING ONLY. Parent: PAPER-HARDENING-ROLLOUT-CLOSE (`c57b1792e74161409415ab447dfb0c38eeea7281`).
Declaration: `declarations/deployment/paper-real-readiness-1.json`. Migration manifest: `declarations/deployment/paper-real-readiness-1-manifest.json`.

**Verdict: see §24.** Real-security execution remains **BLOCKED**: the Shari'ah gate fails for every security (qualified external approval pending), `RealSecurityPaperEnabled` is false, and Live is disabled. Nothing was written to `ai_investment_paper` or Production.

## 1. Baseline

| Item | Value |
|---|---|
| HEAD at start | `c57b179`, clean |
| Real Paper | 18 migrations, 3/3 accounts @2, 2 marker-guard triggers, risk Healthy (469/469), census `29f32a67…` |
| Production | 15 migrations, census `322e9554…`, 55 securities |
| Test baseline | 6,285 passed / 0 failed / 152 skipped / 6,437 total |
| Security | Critical 0, High 0; one test-only Moderate (AngleSharp 1.1.2, `AI.Investment.Dashboard.Tests`) |

## 2. SecurityId inventory

See `SecurityIdInventory` in the declaration. Summary:

- **Authoritative SecurityId:** orders, fills, paper position events, positions, RK-1 assessments, reconciliation subjects, snapshot positions and dashboard views.
- **Display only:** `display_instrument`, `instrument` and `DisplayTicker`, which decide nothing.
- **Synthetic controlled id:** the reserved `c0a7ed00-0000-0000-0000-<12 hex>` namespace from the controlled declaration.
- **Legacy / nullable:** `position_events.security_id` for non-paper book rows.
- **Before this stage:** no paper column had a database constraint to the Security Master, and the decision was recorded as `PaperSecurityIdForeignKey` deferred.

## 3. Chosen identity model

**Option A, a typed instrument registry:** `paper_instruments` (migration 19).

- Each SecurityId a paper row may carry is registered as exactly one kind:
  - **Synthetic:** `master_security_id` is NULL, and a kind guard refuses an id that exists in `securities`.
  - **SecurityMaster:** `master_security_id = security_id`, a foreign key to `securities`. It may never use the reserved namespace.
- The ticker is never authoritative. Synthetic ids are never inserted into the Security Master.
- Registration is an operator act; `paper_runtime` has SELECT only.

## 4. Database integrity

- `paper_orders`, `paper_fills` and `risk_assessments` have foreign keys from `security_id` to `paper_instruments`.
- Paper position events get the guard trigger `trg_position_events_paper_instrument_guard`. It is SECURITY DEFINER with `search_path` pinned to public, so writes need no registry grant.
- The keys are added NOT VALID, so no existing row is re-judged or rewritten. They are validated in the same migration wherever every existing row is registered. On the copy of the real paper data, all three were validated (§16).
- Tested on PostgreSQL:

  | Case | Result |
  |---|---|
  | Unregistered GUID in an order or a position event | refused (23503) |
  | SecurityMaster id not in `securities` | refused (23503) |
  | SecurityMaster without a self-reference | refused (23514) |
  | Reserved id registered as SecurityMaster | refused (23514) |
  | Security Master id registered as Synthetic | refused (23514) |
  | Unknown kind | refused (23514) |
  | Valid SecurityMaster registration | accepted |

## 5. Synthetic / real separation

- In the database: the kind guard, the reference check and the reserved-namespace check described in §3–4.
- In the application: `ControlledPaperInstrument.Declare` accepts reserved ids only, and every non-declared id receives the blocking gate's answer.
- A synthetic id presented as real fails `SecurityMasterIntegrity` with `SyntheticIdentityPresentedAsReal`.
- A real id presented as synthetic is blocked by the eligibility gate and refused by the kind guard.

## 6. StrategyId

`Domain.Strategies.StrategyId` is a GUID declared once. It is never derived from a key, a name, a ticker or a description.

**How it propagates:**
- command → `RiskAssessmentRequest.Strategy` → `RiskAssessment.StrategyId` / `risk_assessments.strategy_id`;
- → `OrderIntent.StrategyId` / `paper_orders.strategy_id`;
- → the `IntentAdmitted` audit detail and the @2 history record (`strategy@1`);
- → fills, through their order.

**Backward compatibility and idempotency:**
- The strategy is appended to the fingerprint and to the encoded history record only when present. Legacy fingerprints and record bytes are byte-identical: the 1B golden vectors are unchanged, and a domain test proves the prefix.
- The same key under another strategy gives `IdempotencyConflict`. The intent id still derives from the account and the key.

**Required:** the shipping composition always sets the registry. The runtime refuses `StrategyRequired`, `StrategyUnknown`, `StrategyDisabled` and `StrategyNotPaperEligible` before anything is written.

## 7. Strategy registry

The registry is the `Strategies` section of `declarations/deployment/paper-enablement-1-controlled-paper.json`. Each entry has:
- StrategyId, StrategyKey and Version;
- a DisplayNameKey;
- Enabled and PaperEligible flags;
- LiveEligible, which the code refuses to set to true;
- a RiskPolicyReference and Limits.

It contains one shipping strategy: `controlled-synthetic@1` (`5a7e6100-c0a7-4ed0-8000-000000000001`). Its limits are synthetic-only test values bounded by the synthetic capital of 100,000.

## 8. Per-strategy risk

The RK-1 deferred per-strategy cap now exists as six appended limit kinds:

| Limit kind | Required |
|---|---|
| `StrategyMaxGrossNotional` | core |
| `StrategyMaxOpenPositions` | core |
| `StrategyMaxSingleSecurityExposure` | core |
| `StrategyMaxDailyNewNotional` | core |
| `StrategyMaxNetNotional` | only when configured |
| `StrategyMaxLiquidityParticipation` | only when configured; NotEvaluable without an average daily volume |

**Evaluation:**
- An unconfigured core limit is NotEvaluable, never unlimited.
- Strategy limits are evaluated inside the same RK-1 assessment as the account limits, under the unchanged `RiskAssessor.Decide` rule: Fail > NotEvaluable > Accepted. Account limits and strategy limits are both required.

**Exposure:**
- Measured from every persisted order carrying the strategy (`EfPaperStrategyExposureSource`), through the one shared `StrategyExposure.From`, at minimal scale.
- Equal to the in-memory measurement over the same orders; this was tested on PostgreSQL.

**Cross-strategy safety:**
- A strategy may sell only what it holds (`StrategySellExceedsStrategyHolding`).
- There is no reservation model. Strategy limits bound each strategy, and account limits bound the total.

## 9. Legacy strategy treatment

**Option B, null legacy.** Existing orders and assessments keep `strategy_id` NULL, and no attribution is fabricated. Legacy holdings are never counted in a strategy's exposure and cannot be sold by a strategy. This is tested on PostgreSQL and on the copy of the real data.

## 10. Eligibility chain

`RealSecurityEligibilityEvaluator` is an AND-gate of eleven independent gates:

- SecurityMasterIntegrity
- InstrumentEligibility
- MarketData
- AccountRisk
- StrategyRisk
- SafetyState
- Reconciliation
- Shariah
- RealSecurityPaperSwitch
- LiveSwitch
- KillSwitch

Any Fail refuses; otherwise any NotEvaluable makes the result NotEvaluable. There is no AI input and no override.

**Execution path:** Research → ActionProposal → Security Master/registry (database) → Shari'ah gate → RK-1 account risk → strategy risk (the same assessment) → environment and execution eligibility → paper adapter.

**Observability:**
- read-only `GET api/observability/eligibility/{securityId}` and dashboard `/eligibility/{securityId}`, gate by gate, in English and Arabic;
- read-only `GET api/observability/strategies` and dashboard `/strategies`;
- the page never shows Halal, Compliant or Investable.

## 11. Shari'ah gate

- `QualifiedExternalShariahApproval = PENDING`.
- The Shari'ah gate has no passing branch for any existing basis. Neither a controlled-paper declaration nor a test fixture is a real-security basis.
- `RealSecurityExecutionBlockedByShariah = YES`.
- An owner research interpretation, an AI classification, a commercial screener or a developer decision is never treated as religious authority.

## 12. Market-data readiness

The rule is defined and fails closed. A future real-security order requires all of the following:
- a positive price in a known currency;
- a source/evidence binding;
- an observation time within MaxAge (otherwise NotEvaluable) and not in the future (Fail);
- known corporate-action adjustment semantics.

Unknown is NotEvaluable. No acquisition was enabled.

## 13. Project-contact configuration

`ProjectContactPolicy` requires a project name and a project mailbox. If a project website is given, it must be https on the same domain.

**Refused:**
- public personal-mailbox domains;
- missing or invalid values;
- an address inside the name.

There is no fallback to a developer, OS, machine or git identity.

**Enforcement:**
- `SecEdgarOptions.Validate` refuses a non-configured contact.
- The SEC connector is not registered without one, so the gateway refuses with `ingestion.provider-available@1`.
- Values come from environment variables, user-secrets or a deployment configuration provider, never from source, and are never echoed.

The blocker moves to `ENGINEERING_RESOLVED_DEPLOYMENT_VALUE_REQUIRED`. The provider network stays disabled.

## 14. Personal-identifier audit

**Outbound HTTP:**
- SEC EDGAR is the only path that sends a contact (User-Agent).
- EODHD sends none. Its default HttpClient loggers, which wrote the request URI including `api_token` at Information, are removed (`RemoveAllLoggers`).
- The AAOIFI methodology request uses a fixed generic User-Agent behind `UserAgentPrivacyGuard`.

**Scripts:** the two SEC scripts refuse a personal mailbox in `AIINV_SEC_CONTACT` before any request.

**Tests:**
- A rule test scans `src`, `tests`, `declarations`, `scripts`, `docs` and `tools` for personal-mailbox literals and finds 0. The git-ignored local settings file is excluded; it is never tracked.
- A second rule bans identity-fallback APIs in the configuration and ingestion code.

**Residual:** the gated SEC network tests, which need `=1` gate variables, still read `AIINV_SEC_CONTACT` as given. They make no request in the suite, and a deployment must supply a project contact before any network stage.

## 15. Real-security paper account decision

**DEDICATED_ACCOUNT**, to keep the audit chain, the RK-1 book and strategy exposure free of synthetic history. It was not created in this stage. An account may host several strategies, each measured independently.

## 16. Migration and rehearsal

**Migration:** `20261123203502_PaperRealReadiness1` (19), previous 18. It is `CREATED_NOT_DEPLOYED`:
- applied to disposable copies only, not to real Paper, not to Production;
- reviewed scripts generated with `dotnet ef`;
- runtime policy 4 is policy 3 plus SELECT on `paper_instruments` and `securities`, derived from measured commands.

**Rehearsal:** `-Step Rehearse19` on two disposable restores of the restore-verified post-transition backup of real Paper (`…185241Z-fd69502-posttransition.dump`):

1. Regenerated script equals the reviewed script.
2. Applied 18 → 19 in 146 ms and 157 ms.
3. @2 headers, snapshots, anchors and every economic row unchanged.
4. Registry backfilled only with the reserved identities the rows carried.
5. All three keys validated; all four guard triggers active.
6. No strategy fabricated.
7. Every @2 account loads as `paper_runtime` and deep-verifies; risk Healthy.
8. A strategy order placed as `paper_runtime` on a fresh @2 account; a legacy sell refused; an order without a strategy refused.
9. Downgrade refused after strategy data (`PaperRealReadiness1RollbackRefused`). On the second copy the downgrade is clean and returns exactly the 18 state.
10. Both copies dropped.

## 17. Synthetic regression

- The whole paper integration set is green at migration 19: persistence, hardening 1A/1B, scenario, deploy rehearsal, privilege derivation and operator. Staged-migration tests use a pre-19 model view for fixtures written at 17/18.
- Domain, Application, Safety and Dashboard suites are unchanged.
- The @2 golden vectors are unchanged.

## 18. Real-security wall

`ControlledPaperRealSecurityWallTests` runs read-only against Production with `default_transaction_read_only=on`. Every security is refused by execution eligibility and by the AND-gate; the result count is recorded in §24.

## 19. Semantic replay

See §24.

## 20. Security

See §24.

## 21. Tests

New:
- `PaperRealReadinessDomainTests` (10)
- `ReadinessObservatoryTests` (4)
- `PaperRealReadinessRuleTests` (16 cases)
- `PaperRealReadinessTests` (4, PostgreSQL)
- `PaperRealReadinessRehearsalTests` (1 guard + 1 gated)

Updated pins, each from a direct consequence of this stage:
- migration count 19;
- limit-kind append;
- the paper-record strategy wall, narrowed to the identity column;
- the risk wall, allowing the read-only exposure port;
- observatory constructors and read members;
- controller GETs;
- dashboard read routes;
- blocker codes;
- table count 45;
- Production manifest order;
- the contact blocker status.

## 22. Blocker matrix

| Category | Item | Status | Reason |
|---|---|---|---|
| Identity | SecurityId integrity | READY | IdentityRegistryEnforcedAtMigration19 |
| Identity | Migration 19 on ai_investment_paper | BLOCKED | Migration19CreatedNotDeployed |
| Identity | Security Master in the paper database | BLOCKED | SecurityMasterReferenceDataNotReplicatedToPaper |
| Identity | Instrument class | NOT_EVALUABLE | InstrumentClassNotRecorded |
| Market Data | Eligibility rule | READY | MarketDataRuleDefinedFailClosed |
| Market Data | Acquisition | BLOCKED | ProviderNetworkDisabled |
| Risk | RK-1 account risk | READY | Rk1AccountRiskActive |
| Strategy Risk | Limits and exposure | READY | StrategyRiskImplemented |
| Strategy Risk | Real-security cap values | BLOCKED | OwnerRiskCapValuesRequired |
| Portfolio Safety | State, kill switch, reconciliation | READY | SafetyGatesFailClosed |
| Reconciliation | reconciliation-persistence@2 | READY | ReconciliationV2Active |
| Shari'ah | Qualified external review | BLOCKED | QualifiedExternalShariahApprovalPending |
| Environment | RealSecurityPaperEnabled | BLOCKED | RealSecurityPaperSwitchFalse |
| Environment | LiveVenue | BLOCKED | LiveVenueDisabled |
| Environment | Dedicated real-security account | BLOCKED | AccountNotCreated |
| Network Configuration | Project contact policy | READY | ProjectContactPolicyFailClosed |
| Network Configuration | Project contact deployment value | BLOCKED | ProjectContactDeploymentValueRequired |
| Network Configuration | Outbound provider network | BLOCKED | OutboundProviderNetworkDisabled |
| Broker/Execution | Broker execution | NOT_APPLICABLE | BrokerExecutionNotConfigured |
| Operations | Strategy and eligibility observability | READY | ReadOnlyViewsLocalized |
| Operations | Migration 19 rollout plan | BLOCKED | RolloutStageNotYetPlanned |

## 23. Owner decisions still required

1. Qualified external Shari'ah approval. This is mandatory and external.
2. Real-security strategy definitions and their cap values:
   - MaxGrossNotionalPerStrategy
   - MaxNetNotionalPerStrategy
   - MaxOpenPositionsPerStrategy
   - MaxSingleSecurityExposurePerStrategy
   - MaxDailyNewNotionalPerStrategy
   - MaxLiquidityParticipationPerStrategy
3. The non-personal project contact deployment value.
4. Whether and when to roll out migration 19 and policy 4 to `ai_investment_paper`, in a separate approved stage.
5. Security Master reference-data replication into the paper environment, and an instrument-class source.
6. Creation of the dedicated real-security paper account, later and separately approved.

## 24. Verification and readiness flags

**Verdict: GREEN (readiness engineering).** Real-security execution remains BLOCKED. Every remaining blocker is explicit and fails closed.

All of the following were executed:

- **`scripts\build-check.cmd`:** Build succeeded, 0 warnings, 0 errors.
- **`scripts\run-full-suite.cmd`:** **6,320 passed / 0 failed / 153 skipped / 6,473 total.**

  | Project | Passed | Skipped |
  |---|---:|---:|
  | Domain | 1,775 | |
  | Application | 746 | |
  | Dashboard | 145 | |
  | Safety | 394 | |
  | Architecture | 479 | |
  | Api | 1,876 | 112 |
  | Integration | 905 | 41 |

  Against the 6,285 / 152 / 6,437 baseline: Domain +10, Application +4, Architecture +16, Integration +5 passed and +1 skipped (the gated rehearsal). That is +35 passed and +1 skipped, all of them this stage's new tests.

- **Semantic replay** (`scripts\run-semantic-replay.ps1`, two fresh runs): ALL RECEIPTS REPRODUCED both times. The 23/23 generated files are byte-identical run to run, and identical to the PAPER-HARDENING-1B replay workspace. No Rule344 V3, and no research or Shari'ah drift.
- **Real-security wall** (read-only Production session): 55 checked, 0 eligible. The AND-gate refuses 55/55.
- **Migration-19 rehearsal** (`-Step Rehearse19`, disposable copies of the real data): green (§16).
- **Security** (`dotnet list package --vulnerable --include-transitive`): Critical 0, High 0. AngleSharp 1.1.2 is Moderate and test-only (Dashboard.Tests), unchanged from the baseline.
- **Credential and personal-identifier scan of the changed files:** 0 values.
- **Closing read-only census:**
  - real Paper: 18 migrations, census `29f32a67…`, unchanged; risk Healthy; 0 writer sessions;
  - Production: 15 migrations, `322e9554…`, unchanged.
- **Test database note:** while reworking migration 19 during development, the shared test database `ai_investment_tests` was rolled back from 19 to 18 twice through the generated down script. Before the second rollback its paper-registry fixture rows were truncated; the CASCADE also emptied the paper order, fill and assessment tables, which the fixture truncates between tests anyway. No evidence table was touched.

| Flag | Value |
|---|---|
| SecurityIdIntegrityModelResolved | YES |
| RealSecurityDatabaseIntegrityEnforced | YES |
| SyntheticSecurityIntegrityEnforced | YES |
| ArbitraryGuidExecutable | NO |
| StrategyIdImplemented | YES |
| StrategyIdRequiredForNewExecution | YES |
| HistoricalStrategyFabrication | NO |
| StrategyRegistryImplemented | YES |
| PerStrategyRiskImplemented | YES |
| StrategyExposureQueryable | YES |
| AccountAndStrategyRiskBothRequired | YES |
| RealSecurityEligibilityMatrixImplemented | YES |
| RealSecurityExecutionStillBlocked | YES |
| QualifiedExternalShariahApproval | PENDING |
| RealSecurityBlockedByShariah | YES |
| ProjectContactConfigurationImplemented | YES |
| PersonalIdentifierFallbackAllowed | NO |
| ExternalProviderNetworkEnabled | NO |
| MarketDataEligibilityDefined | YES |
| RealSecurityPaperAccountModelDecided | YES (dedicated account) |
| RealSecurityPaperEnabled | NO |
| LiveVenueEnabled | NO |
| MigrationCreated | YES (`20261123203502_PaperRealReadiness1`) |
| MigrationAppliedToDisposable | YES |
| MigrationAppliedToRealPaper | NO |
| MigrationAppliedToProduction | NO |
| SyntheticPaperRegressionGreen | YES |
| RealSecurityWall55Of55 | YES |
| SemanticReplayRunToRun22Of22 | YES (23/23 files) |
| CriticalVulnerabilities | 0 |
| HighVulnerabilities | 0 |
| FullSuiteGreen | YES |
| ProductionWrite | NO |
| ProductionMigrationCount | 15 |
| RealPaperMigrationCount | 18 |

## 25. Next stage

This is **not** real-security execution. Every remaining blocker is external or a policy decision (§23), so the stage stops for those decisions. Only after every mandatory blocker is resolved may **PAPER-REAL-SECURITY-CONTROLLED-PILOT-PLAN** be designed. That stage is still Paper-only and requires its own explicit approval.
