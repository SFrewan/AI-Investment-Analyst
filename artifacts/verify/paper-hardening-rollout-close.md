# PAPER-HARDENING-ROLLOUT-CLOSE: post-rollout closure

Stage: DECLARATION / SAFETY-PIN / POST-ROLLOUT CLOSURE ONLY. Parent: PAPER-HARDENING-ROLLOUT-1 (`5a5e76a30af84d4f09054209f8006b23173d76b0`).

**Verdict: GREEN.** The tracked declarations, manifests, rollout-script guards and rule tests now agree with the executed rollout. Nothing was written to `ai_investment_paper`, nothing to Production, and no `src/` file changed.

## 1. Executed rollout reference

PAPER-HARDENING-ROLLOUT-1:

- execution commit `5a5e76a30af84d4f09054209f8006b23173d76b0`;
- plan commit `fd69502bf9a483b52598cdbe921f39df68a7176a`;
- executed 2026-11-23;
- evidence in `declarations/deployment/paper-hardening-rollout-1.json` (`EXECUTED_GREEN`).

That execution evidence was used as authoritative and was **not modified**.

## 2. Actual current real state (read-only preflight, unchanged at the final census)

| Property | Value |
|---|---|
| Target | `ai_investment_paper`, 127.0.0.1:5433, `postgresql-x64-16-paper`, cluster 7703897153962947100 |
| Migrations | 18 (`20261123152034_PaperHardening1B`) |
| Schema | `e11c89f06a01a7504971ef3d04950cae74bb7e781d6ad90a4c3cdabd1e1efa0f` |
| Rows | 12,946 |
| Census digest | `29f32a6785421cdeaf9c8f09594aa46a417c5521c22234e4bd0bff01d4d62d0e` (identical to the closing census of ROLLOUT-1) |
| Accounts | 3, all `digest_version` 2 |
| Transition anchors / snapshots | 3 / 3 |
| Risk | Healthy (469/469) |
| Unmarked rows | 0 |
| V2 reconciliation summaries | 0 |
| Writer sessions / API processes | 0 / 0 |
| Production | 15 migrations, census `322e95544e553d1b7b7af330cb624ff4c0383015a01b4a83821d3b272f7d8186` |

## 3. Stale declarations found

| File | Stale content |
|---|---|
| `declarations/deployment/paper-hardening-1a-manifest.json` | `CREATED_NOT_DEPLOYED`; `Migration17AppliedToRealPaper: false`; "future rollout" fields; deployed policy said to be policy 1; "real environment keeps running the PAPER-SOAK-1 build" |
| `declarations/deployment/paper-hardening-1b-manifest.json` | `CREATED_NOT_DEPLOYED`; `Migration18AppliedToRealPaper` and `Migration17AppliedToRealPaper` false; no current @2/no-return state |
| `declarations/deployment/paper-rollout-1.json` | records schema 16 (PAPER-ROLLOUT-1) and has no current state |
| `scripts/rollout-paper-environment.ps1` | `Get-Manifest17/18` refused any manifest that was not created-not-deployed; the obsolete steps had no completed-state guard |
| Rule tests (1A, 1B, plan) | pinned "not applied to real Paper" |

These were left as they are, because they are historical:

- **Stage reports and stage declarations.** For example, `paper-hardening-1b-implementation.json` (its readiness flags were true at that stage), `paper-hardening-rollout-plan-1.json` and `paper-environment-1.json` (the PAPER-ENV-1 creation target, 16).
- **Migration source files.** Their doc comments say "CREATED_NOT_DEPLOYED", but changing a migration file is forbidden and would change the manifest file digests.

## 4. Manifest updates

Digests, IDs and economic semantics are unchanged. The rule tests re-verify every file digest:

- migration 17: file `b7862211…`, designer `a967ea0f…`, up `a662c9f2…`, down `1f47742b…`, policy 2 `cc7af907…`;
- migration 18: up `a6d496fd…`, down `610dc3b4…`, policy 3 `04ce92b0…`.

**Migration 17** (`paper-hardening-1a-manifest.json`):

- `Classification: DEPLOYED_REAL_PAPER`, with `ClassificationHistory` (created by 10454ef, deployed by 5a5e76a);
- `Migration17AppliedToDisposable: true`, `Migration17AppliedToRealPaper: true`, `Migration17AppliedToProduction: false`;
- `RealPaperCurrentMigrationCount: 18`;
- `RealPaperDeployment` records the stage, commit, plan commit, date, evidence and the consumed owner approval;
- `Rollback.RealPaper: NOT ALLOWED`, `Rollback.RollbackAllowed: false`;
- `ProductionApplyAuthorized: false`; `RealPaperApplyAuthorized: false` (no further apply is authorised);
- the deployed-policy text and the build note are now marked historical.

**Migration 18** (`paper-hardening-1b-manifest.json`):

- `Classification: DEPLOYED_REAL_PAPER`, with history;
- `Migration18AppliedToDisposable: true`, `Migration18AppliedToRealPaper: true`, `Migration18AppliedToProduction: false`, `Migration17AppliedToRealPaper: true`;
- `RealPaperCurrentMigrationCount: 18`;
- `RealPaperCurrentState`: all existing accounts at digest version 2, @2 data exists, 3 accounts, 3 anchors, 3 transition snapshots, grant policy 3;
- `Rollback.Code: PaperHardening1BRollbackRefusedAfterV2Transition`, `RollbackAllowed: false`, reason "@2 transitions committed";
- a `NoReturn` block (§6) and `RealPaperDeployment`;
- `ProductionApplyAuthorized: false`.

## 5. Current Paper state declaration (`paper-rollout-1.json` → `CurrentState`)

| Field | Value |
|---|---|
| EnvironmentClass | ControlledPaperEnvironment |
| Database | ai_investment_paper |
| MigrationCount | 18 (`20261123152034_PaperHardening1B`) |
| SchemaFingerprint | `e11c89f0…` |
| DigestVersion | 2 |
| AllExistingAccountsTransitioned | true |
| RuntimeGrantPolicy | 3 |
| RuntimeBuildFamily | `0a17ad2b5152e7c4e9230f46cba1d754a40adfec` |
| SyntheticOnly | true |
| RealSecurityPaperEnabled | false |
| LiveVenueEnabled | false |
| DatabasePaperMarkerGuard | ACTIVE |
| RiskPersistenceAtomic | true |
| RiskProjectionConsistency | Healthy |
| ReconciliationPersistenceVersion | reconciliation-persistence@2 |
| SnapshotArchitecture | ACTIVE |
| ProductionMigrationCount | 15 |

`CurrentState` also records the pre-no-return and post-transition backups, which are both restore-verified.

The top-level PAPER-ROLLOUT-1 fields (`MigrationBefore/Checkpoint/After` 0/15/16, backups, `ExecutionMode` and similar) are explicitly marked historical inside `CurrentState.Note`. They are not rewritten. The guard-identity fields (port, service, cluster) are unchanged.

The historical build matrix (16 → `a075b89`, 17 → `10454ef`, 18 → `0a17ad2`) stays in the plan declaration and in the script constants.

## 6. No-return and rollback state

Recorded in `paper-rollout-1.json` `CurrentState` and in the 1B manifest's `NoReturn` block, word for word:

- `NoReturnPointCrossed = true`
- `RollbackTo17Allowed = false`
- `RollbackTo16Allowed = false`
- `Migration18RollbackAllowed = false`
- `PreferredRecovery = FORWARD_FIX`
- `EmergencyHistoricalRecovery = RESTORE_PRE_NO_RETURN_BACKUP_REQUIRES_EXPLICIT_OWNER_APPROVAL`
- pre-no-return backup: `ai_investment_paper-20261123T184213Z-fd69502-prenoreturn.dump`, sha256 `bab28615…`

## 7. Rollout script after completion

1. `Get-Manifest17/18` accept a manifest only as `CREATED_NOT_DEPLOYED` with AppliedToRealPaper false, or as `DEPLOYED_REAL_PAPER` with AppliedToRealPaper true. For 18, the deployed form must also have `RollbackAllowed false`. Production must always be not-applied and not-authorised.
2. `Get-RolloutCompletion` (read only) reports the migration count and the number of @2 accounts and anchors.
3. Against a completed database, every obsolete step stops before any quiesce, regeneration, grant or SQL:

| Step | Behaviour |
|---|---|
| HardeningApply17 / HardeningApply18 | `ALREADY APPLIED (completed rollout) … applies nothing`, exit 0 |
| HardeningValidate18 | `REFUSED_COMPLETED_STATE`, exit 171 |
| HardeningTransition of an @2 account | `REFUSED_COMPLETED_STATE … already @2`, exit 172 |
| HardeningRollback17 / HardeningRollback18 | `REFUSED_COMPLETED_STATE … forward fix only`, exit 173 |
| Backup `prenoreturn` | refused by its existing precondition (exit 23) |

**Exercised** on a disposable restore of the real post-transition backup:

- every row above produced its expected exit code;
- the copy's paper content was `610453aa…` before and after (unchanged);
- the copy was dropped.

Against real Paper without the approval token, every mutating step still refuses at load (exit 9) before connecting.

## 8. Tests and rules

New: `PaperHardeningRolloutCloseRuleTests` (4 tests). They cover:

- the current-state declaration;
- the no-return wording, pinned exactly;
- agreement with the execution evidence, with no further authorisation;
- the script's completed-state guards: order, exit codes, and the manifest-acceptance conditions.

Updated:

- `PaperHardening1ARuleTests` and `PaperHardening1BRuleTests`: deployed to real Paper only, current count 18, rollback refused, no-return block, all file digests re-verified;
- `PaperHardeningRolloutPlanRuleTests`: the manifests now declare 17 and 18 applied to real Paper, never to Production.

Results:

| Check | Result |
|---|---|
| Architecture tests | **463/463** (459 + 4) |
| `scripts\build-check.cmd` | Build succeeded, 0 warnings, 0 errors |
| `scripts\run-full-suite.cmd` | **6,285 passed / 0 failed / 152 skipped / 6,437 total** (§12) |
| Credential scan of changed tracked files | 0 values |
| `src/` changes | 0, so no global semantic replay is required |

## 9. Final census (read only)

Real Paper:

| Property | Value |
|---|---|
| Migrations | 18 |
| Accounts | 3, all @2 |
| Anchors / transition snapshots | 3 / 3 |
| Risk | Healthy (469/469) |
| Unmarked rows | 0 |
| Census digest | `29f32a67…` (unchanged from the preflight) |
| Economic digest | `08776b7c…` |
| Content | `b2afb083…` |

@2 state digests:

| Account | State digest @2 |
|---|---|
| soak-1 | `1abd4ab302000434…` |
| soak-2 | `f078885ace76aa67…` |
| synthetic-1 | `2c1b320e620074fd…` (after the ROLLOUT-1 smoke, sequence 193) |

## 10. Production isolation

| Property | Value |
|---|---|
| Migrations | 15 |
| Census | `322e9554…`, unchanged |
| Paper roles / databases on 5432 | 0 / 0 |

Nothing in this stage connects to Production except the census and the read-only wall check (`default_transaction_read_only=on`).

## 11. Real-security wall

`ControlledPaperRealSecurityWallTests` ran against Production in a `default_transaction_read_only=on` session. Every real security in the Production master was checked: **55, eligible 0 (55/55 refused)**. Passed 1/1. The Shari'ah gate is unchanged.

## 12. Full suite

| Project | Passed | Skipped |
|---|---:|---:|
| Domain | 1,765 | |
| Application | 742 | |
| Dashboard | 145 | |
| Safety | 394 | |
| Architecture | 463 | |
| Api | 1,876 | 112 |
| Integration | 900 | 40 |
| **Total** | **6,285** (0 failed) | **152** |

Against the 6,281 / 152 / 6,433 baseline, the delta is exactly +4: the new `PaperHardeningRolloutCloseRuleTests`.

## 13. Readiness flags

| Flag | Value |
|---|---|
| ClosureOnly | YES |
| RealPaperWrite | NO |
| ProductionWrite | NO |
| RealPaperMigrationCount | 18 |
| ProductionMigrationCount | 15 |
| Migration17ManifestCurrent | YES |
| Migration18ManifestCurrent | YES |
| PaperEnvironmentDeclarationCurrent | YES |
| Migration17AppliedToRealPaper | YES |
| Migration18AppliedToRealPaper | YES |
| AllPaperAccountsV2 | YES |
| NoReturnPointCrossed | YES |
| Migration18RollbackAllowed | NO |
| DatabasePaperMarkerGuardActive | YES |
| RiskPersistenceAtomic | YES |
| RiskProjectionHealthy | YES |
| ReconciliationV2Active | YES |
| SnapshotArchitectureActive | YES |
| RolloutScriptSafeAfterCompletion | YES |
| ObsoleteApplyStepsCannotReapply | YES |
| TransitionStepsRefuseAlreadyV2 | YES |
| SyntheticOnly | YES |
| RealSecurityPaperEnabled | NO |
| LiveVenueEnabled | NO |
| CredentialValuesFound | 0 |
| BuildGreen | YES |
| FullSuiteGreen | YES |

## 14. Next stage

**PAPER-REAL-READINESS-1** closes the remaining engineering prerequisites for considering real-security Paper:

- the SecurityId integrity / foreign-key strategy;
- StrategyId and per-strategy risk limits;
- an architecture review of real-security Paper eligibility;
- the final outbound HTTP project-contact configuration;
- the final execution-readiness checklist.

It does **not** enable real-security execution. External qualified Shari'ah approval remains mandatory before real-security Paper can be authorised.
