# PAPER-HARDENING-ROLLOUT-PLAN-1 — controlled paper hardening rollout plan

Stage: PLAN / VERIFY / PREPARE ONLY. Parent: `0a17ad2b5152e7c4e9230f46cba1d754a40adfec` (PAPER-HARDENING-1B-IMPLEMENTATION).
Declaration: `declarations/deployment/paper-hardening-rollout-plan-1.json`. Script: `scripts/rollout-paper-environment.ps1` (11 new `Hardening*` steps).
Operator actions: `tests/AI.Investment.Integration.Tests/Paper/PaperHardeningRolloutOperatorTests.cs` (gated; run only by the script).

**Verdict: PLAN READY — dress-rehearsed end to end on disposable copies of the real data. STOP FOR EXPLICIT OWNER ROLLOUT APPROVAL.**

Nothing was written to `ai_investment_paper` and nothing to Production. Against the real Paper database this stage ran only the read-only `HardeningPreflight`, plus refusal tests that exit before any connection.

---

## 1. Scope and authorization boundary

This stage delivered:

- a plan;
- a read-only real census;
- a target guard and owner-approval gates;
- the future script steps;
- a dress rehearsal on disposable copies;
- this report and the declaration.

This stage did NOT:

- apply Migration 17 or 18 to `ai_investment_paper`;
- change real grants;
- transition any real account;
- create a snapshot in the real database;
- run the new writer against the real database;
- touch Production;
- enable real-security Paper or Live;
- call any network service.

## 2. Preflight (read only, `-Step HardeningPreflight`, real target)

```
GUARD PASS  ControlledPaperEnvironment  service=postgresql-x64-16-paper  127.0.0.1:5433/ai_investment_paper  user=paper_migrator  cluster=7703897153962947100  production-cluster=7678349747360292516:5432
MANIFESTS   17=20261122131100_PaperHardening1A 18=20261123152034_PaperHardening1B reviewed-digests=verified policy2=cc7af907014cb911 policy3=04ce92b0c506836f
TARGET      ai_investment_paper owner=paper_migrator size=15186967 roles: paper_migrator:super=false,createdb=false,createrole=false,replication=false,bypassrls=false,login=true; paper_runtime:(same)
CENSUS      migrations=16 last=20261103075910_PaperPersistence1 schema=7d9ec16b… rows=12937 content=e80cb81a… economic=63a353f0…
RISK        authoritative=469 projection=469 missing=0 -> Healthy
RECON       v1-items=4092 v2-summaries=absent  MARKERS unmarked=0  WRITERS sessions=0 api-processes=0
BACKUPS     6, all restore-verified (newest: ai_investment_paper-20261123T162415Z-bfdfe0a-hardening1b.dump)
PRODUCTION  migrations=15 census=322e9554… paper-roles=0 paper-dbs=0
```

## 3. Target identity

| Property | Value |
|---|---|
| Environment class | ControlledPaperEnvironment |
| Service | `postgresql-x64-16-paper`, data directory `C:\PostgreSQL\paper-16\data` |
| Listener | 127.0.0.1:5433, loopback only |
| Database | `ai_investment_paper`, owner `paper_migrator` |
| Cluster system identifier | 7703897153962947100 |
| Production cluster | 7678349747360292516 on 5432 (a different cluster) |

## 4. Current real Paper census

| Property | Value |
|---|---|
| Migrations | 16 (`20261103075910_PaperPersistence1`) |
| Schema fingerprint | `7d9ec16b87bf167f64c2f204d82ff63089d6cc31dc9e1fc4a3075c2cdc8a3abd` |
| Rows | 12,937 |
| Paper content | `e80cb81af6b56e2eec14622ce092f1bc9879286995e174bbff2be600cb692931` |
| Database size | 15,186,967 bytes |

The real paper content equals the content of the latest restore-verified backup (`hardening1b`, sha256 `864c8eae…`). The real database is therefore unchanged since that backup, and the dress rehearsal ran on a faithful copy of it.

## 5. Accounts (current, @1)

| AccountId (transition order) | Sequence | Ledger | State | V1 StateDigest | V1 AuditDigest |
|---|---|---|---|---|---|
| controlled-paper-soak-1 | 3146 | 238 | Normal | `b5f8cb3ba2f0d32cc44d515462ca2744db53980327e9567c31f87f051a089eea` | `ab9467cc0a6afc773be90bafcb7f411dcf75b72302c87d2dc2c1794bc8eb499e` |
| controlled-paper-soak-2 | 2959 | 223 | Normal | `67357acf75d999408331273287114cd565baab52bf11c04896a1be7321619581` | `3bf3a32168a7324c2bf81e5d9308516937effa3d7f557a52c6fdd5a2e265be0c` |
| controlled-paper-synthetic-1 | 192 | 13 | Normal | `76edb3a9f452c025ca1694a9188bffd00fc5d7f1527917c4b336ca7f122483da` | `410e6f879a1fb9e4942c988f08f876aaf83590e973e9ac56c65288bfdcfc5188` |

All three accounts have `ReconciliationRequired = false`.

## 6. Exact migration IDs (mechanically verified)

| # | MigrationId | Reviewed up script (sha256) | Reviewed down script (sha256) |
|---|---|---|---|
| 16 | `20261103075910_PaperPersistence1` | (deployed) | — |
| 17 | `20261122131100_PaperHardening1A` | `a662c9f2eee8c9a9b376f5dbe9aded1cfeb359c16f2446508af59d64e77ed370` | `1f47742b09826adbf1f2ca49fadb8cc3d5d4026c154b7953bea894b8eb93f853` |
| 18 | `20261123152034_PaperHardening1B` | `a6d496fd4193a244c636c95e7a876fe0acb57cfffcec0d0b2517331f3b6c5f13` | `610dc3b4742ce035abb4d99d1bdf67341f24ecbb346d9b60a8a5e663ae862820` |

`HardeningApply17` and `HardeningApply18` each regenerate their script with `dotnet ef migrations script <from> <to>`. Each refuses unless the regenerated script equals the reviewed file and that file's manifest digest (exit 160/161/162). In the rehearsal both printed `regenerated = reviewed`.

## 7. Build / schema compatibility matrix (verified from each commit's migrations and `EfPaperSources`)

| Schema | Build | Migrations in build | `EfPaperSources` requires |
|---|---|---|---|
| 16 | `a075b89c5a73fd6d9d4c965dbddf2dbfaf98031e` (PAPER-SOAK-1) | 16 | 16 |
| 17 | `10454efb3596b6d4721ac016825576b2813c7d36` | 17 | 16 + 17 |
| 18 | `0a17ad2b5152e7c4e9230f46cba1d754a40adfec` | 18 | 16 + 17 + 18 |

Only two commits came after 10454ef (`bfdfe0a` docs, `0a17ad2`), and only `0a17ad2` touched migrations.

Rules:

- A newer build against an older schema reports `SchemaNotDeployed` and writes nothing.
- An older build is never started against a newer schema.
- This plan commit changes no `src/` file. `HardeningPreflight` prints `src-equals-schema18-build`, so the Release build that resumes the writer is byte-for-byte the schema-18 source.

## 8. Target hard guard

Every new step begins with `Assert-PaperRolloutTarget` (pinned by `PaperRolloutRuleTests`). The guard checks:

- the shape: loopback host, port 5433, `ai_investment_paper`, `paper_migrator`, and not `ai_investment` or 5432;
- the declaration;
- the Windows service and its data directory;
- a loopback-only listener owned by the paper postmaster;
- the server identity;
- the cluster id against the declared one and against Production's.

`-Database` accepts only `ai_investment_paper` or `ai_investment_penv1_<12 hex>_disposable`.

Tested refusals in this stage (all before connecting):

| Input | Result |
|---|---|
| migrator → 5432/`ai_investment` | exit 10 (Production) |
| migrator → `postgres` database | exit 10 |
| migrator → remote host | exit 10 |
| migrator → wrong role | exit 10 |
| `-Database ai_investment` or `ai_investment_tests` | parameter validation refusal |

The operator process has its own pure guard (`PaperHardeningRolloutOperatorTests.Refusal`, unit-tested). It requires:

- port 5433, loopback;
- `paper_runtime` and `paper_migrator` on one database;
- that database is real or disposable;
- the token for a real transition or smoke;
- that the continuation runs on a disposable copy only.

## 9. Owner approval gates

| Token | Required for (against `ai_investment_paper`) |
|---|---|
| `AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT` | `HardeningApply17`, `HardeningRollback17`, `HardeningApply18`, `HardeningRollback18`, `HardeningValidate18`, `HardeningTransition`, `HardeningSmoke` |
| `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION` (separate) | `HardeningTransition`, in addition to the rollout token |

The tokens are checked at script load before anything connects. A missing or wrong token gives exit 9, and the comparison is case-sensitive. The operator process checks the transition and smoke tokens again.

Tested refusals (exit 9):

- no token;
- the wrong case;
- the rollout token alone for a transition;
- the transition token alone;
- the transition token passed as the rollout token.

## 10. Maintenance quiesce design

Quiesced means:

- `ActivePaperWriterSessions = 0`, counted in `pg_stat_activity` as `usename = 'paper_runtime'` on the target database;
- no `AI.Investment.Api` process on the host.

`HardeningQuiesce` asserts this, and every mutating step asserts it again first (exit 140). The writer is stopped by the operator before phase A and is not started again until `HardeningSmoke` is green.

## 11. Backup plan

| Label | When | Expected migrations | Required | Restore-verified |
|---|---|---|---|---|
| `pre17` | phase A, after quiesce | 16 | YES | YES |
| `post17` | phase B | 17 | optional | YES if taken |
| `prenoreturn` | phase C, after `HardeningValidate18` | 18, every account @1, M18 validation recorded | **MANDATORY** | **MANDATORY** — `HardeningTransition` refuses without a recorded, unchanged, restore-verified one (exit 159) |
| `posttransition` | phase D, after `HardeningDeepVerify` | 18, every account @2 | YES | YES, plus continuation (§13) |

Rules:

- Backups are never overwritten: an existing path refuses (exit 25).
- A retaken label keeps the earlier record as `<key>_superseded_<utc>`.
- Rehearsal dumps go to `backups\rehearsal` only.
- `-Step Retention` must not run during the window.

## 12. Restore verification

`RestoreVerify` does the following:

1. restores into a fresh disposable database on the paper cluster;
2. compares migrations, census, schema fingerprint and paper content;
3. drops the copy.

**Plan defect found and fixed by the dress rehearsal.** After a dump/restore round trip, PostgreSQL re-deparses `IN (...)` checks and partial-index predicates that were created by DDL. The form `((ARRAY['a'::varchar,…])::text[])` comes back as `ARRAY[('a'::varchar)::text,…]`. The meaning is the same, but the text differs. Affected objects:

- migration 18's `ck_paper_account_snapshots_kind` and `ix_paper_orders_account_active`;
- migration 17's `ck_paper_reconciliations_kind`.

With the old strict comparison, the **mandatory pre-no-return restore verification would have failed** on the real rollout.

The fix: a restore is now schema-equal when the strict fingerprint matches, or when the deparse-normalised fingerprint matches. In the second case it prints how many lines differed only by that form (3 at 18, 1 at 17). Census and content remain strict. Rehearsed green at post17, prenoreturn and posttransition.

## 13. Restore continuation (post-transition)

`HardeningRestoreContinuation -File <posttransition>`:

1. restores into a disposable copy and grants policy 3;
2. requires every account @2 and deep-verified, with history head, sequence, economics and state digest @2 identical to the source's `HardeningDeepVerify` record;
3. runs 100 synthetic attempts on a fresh account, crossing the snapshot threshold, with zero unexpected outcomes and no duplicate effect;
4. redelivers a historical fill on each transitioned account (recognised, zero effect) and runs a matching reconciliation;
5. runs the deep verifier again;
6. drops the copy.

Rehearsed green in 146 s.

## 14. Migration 17 plan (`HardeningApply17`)

Preconditions:

- the guard passes;
- the rollout token is given;
- the target is quiesced;
- the regenerated script equals the reviewed one;
- the target is exactly at 16 (`20261103075910_PaperPersistence1`);
- the pre-17 census is Healthy with 0 unmarked rows.

Steps:

1. Apply the reviewed script, which is one transaction, as `paper_migrator`, and time it.
2. Apply the policy-2 grants.

Validation (all must hold; otherwise `M17ValidationGreen = NO` and exit 144):

- migrations = 17;
- paper content unchanged;
- every @1 header unchanged;
- risk Healthy;
- unmarked rows = 0;
- both marker-guard triggers enabled;
- 0 V2 summaries;
- effective `paper_runtime` privileges equal policy 2 exactly (table and column level);
- 6 denial probes as `paper_runtime` all refused (DELETE, TRUNCATE, DDL, trigger control, unmarked ledger insert, unmarked position insert), each inside BEGIN … ROLLBACK.

Idempotency: a re-run at 17 with a recorded apply verifies only. Rehearsed: the SQL took 134 ms and 235 ms; the whole step about 50 s, mostly EF script regeneration.

## 15. Migration 18 plan (`HardeningApply18`)

Preconditions:

- `M17ValidationGreen = YES` is recorded for this database (exit 147 otherwise; rehearsed);
- the regenerated script equals the reviewed one;
- the target is exactly at 17.

Steps:

1. Apply the reviewed script.
2. Apply the policy-3 grants.

Validation:

- migrations = 18;
- economic content unchanged;
- every @1 header unchanged;
- all 3 accounts at `digest_version` 1, `last_snapshot_sequence` 0, no history head;
- **0 snapshots and 0 anchors** (nothing fabricated);
- both guard triggers enabled;
- risk Healthy;
- unmarked rows = 0;
- effective privileges equal policy 3 exactly;
- 10 denial probes as `paper_runtime` all refused: the 6 above plus `digest_version` UPDATE, @1 digest UPDATE, anchor INSERT and snapshot DELETE.

Idempotent re-run verifies only. Rehearsed: the SQL took 215 ms; the step 35 s.

## 16. Grants plan

| Point | Policy | File (sha256) |
|---|---|---|
| at 16 (today) | 1 | `paper-rollout-1-runtime-privileges.json` |
| after 17 | 2 | `paper-hardening-1a-runtime-privileges.json` (`cc7af907014cb91105cda8c88fec1579bb262dbc9c7d734750a7e1ea2f6c7b91`) |
| after 18 | 3 | `paper-hardening-1b-runtime-privileges.json` (`04ce92b0c506836f7a32eca54d5d6c8b490c2b6e2be9e7f3cba5aa71633bc11b`) |
| after a rollback | the policy of the schema it returns to | applied by the rollback step |

Under policy 3, `paper_runtime` cannot:

- insert anchors;
- update `digest_version`;
- update frozen @1 digests;
- delete anything.

Transitions run as `paper_migrator` through `PaperDigestTransitionOperator`.

## 17. @1 validation at 18 (`HardeningValidate18`)

The checks:

- every account is @1 and readable;
- an execution write is refused before any statement (`AccountRequiresDigestTransition`);
- the bounded dashboard read returns `Persisted` with the right cash;
- the @1 deep verifier is green;
- the row totals are unchanged;
- risk is Healthy;
- unmarked rows = 0.

It records `V1Validation`. Rehearsed: 15 s.

## 18. No-return model

| Phase | Content | Return path |
|---|---|---|
| A | quiesce, `pre17` backup, restore-verify | nothing changed |
| B | Migration 17, policy 2, validation (optional `post17` backup) | `HardeningRollback17` (clean; no writer runs, so no V2 evidence) |
| C | Migration 18, policy 3, `HardeningValidate18`, **mandatory `prenoreturn` backup + restore verification** | `HardeningRollback18` then `HardeningRollback17`. Rehearsed: returns **exactly** schema `7d9ec16b…` and content `e80cb81a…` |
| **OWNER GO/NO-GO** | owner reviews the C evidence and gives `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION` — or NO-GO | NO-GO → roll back to 16 and resume on `a075b89` (recommended), or stay at 18 with every account @1 (read-only, writes refused) |
| **D — NO-RETURN POINT at the first transition** | transitions, deep verify, `posttransition` backup, restore continuation, smoke, resume | none. Migration 18 downgrade is refused by the migration itself (`PaperHardening1BRollbackRefusedAfterV2Transition`, rehearsed: exit 152); no @1-only build may run. Forward fix only, or an owner-approved restore of the `prenoreturn` backup (§22) |

## 19. Account transition order and per-account validation

Order (ascending ordinal AccountId):

1. `controlled-paper-soak-1`
2. `controlled-paper-soak-2`
3. `controlled-paper-synthetic-1`

`HardeningTransition` refuses an account while an earlier one is still @1 (exit 156; rehearsed). One account runs per invocation, in its own process.

Per account, all of the following must pass before the next account:

1. risk Healthy;
2. the @1 deep verifier is green;
3. the @1 state and audit digests are captured;
4. the operator transition returns `Transitioned`, or `AlreadyApplied` on a re-run (rehearsed);
5. the anchor binds exactly the captured @1 digests;
6. a reload as `paper_runtime` gives `digest_version` 2, with cash, positions at cost, fees, realised P&L, per-security positions, open orders and reconciliation state all identical;
7. the @2 deep verifier is green;
8. the first historical idempotency key and fill are found through the bounded lookups;
9. risk is still Healthy.

The output JSON for each account is kept in `artifacts/verify/paper-hardening-rollout/`.

## 20. Deep verification (`HardeningDeepVerify`)

The checks:

- every account is @2;
- `PaperHistoryVerifier` is green per account (chunked, from genesis);
- the bounded dashboard read returns `Persisted` with matching cash;
- risk is Healthy;
- unmarked rows = 0.

It records the history head, sequence, economics and state digest @2 per account. That record is the expectation the restore continuation checks against.

## 21. Runtime smoke (`HardeningSmoke`)

Requires every account @2 and the target quiesced. Through the real runtime composition, as `paper_runtime`, it redelivers one historical fill of the last account (or `-Account`). The checks:

- the outcome is `Persisted` / `duplicate ignored`;
- the sequence goes up by exactly 1 (the audit record is on the @2 chain);
- the economics are unchanged;
- the deep verifier is green;
- risk is Healthy;
- unmarked rows = 0.

Rehearsed: 18 s.

## 22. Recovery matrix

| # | Failure point | State left | Action | Return possible |
|---|---|---|---|---|
| 1 | Guard, preflight, quiesce, approval refused | unchanged | fix the input or the environment; nothing to undo | n/a |
| 2 | `pre17` backup or restore verification fails | unchanged | stop; investigate the backup path or disk; retake | n/a |
| 3 | 16→17 SQL fails | 16 (one transaction, rolled back) | stop; resume on `a075b89` if needed | yes |
| 4 | M17 validation red | 17 | `HardeningRollback17` (clean), check fingerprint `7d9ec16b`/content `e80cb81a`, resume on `a075b89` | yes |
| 5 | Regeneration ≠ reviewed (17 or 18) | unchanged at that step | stop; the build is not the reviewed one; rebuild from the pinned commit | yes |
| 6 | 17→18 SQL fails | 17 (one transaction) | `HardeningRollback17`, or stay at 17 (only `10454ef` may run) | yes |
| 7 | M18 validation or `HardeningValidate18` red | 18, all @1 | `HardeningRollback18` then `HardeningRollback17` (rehearsed clean) | yes |
| 8 | `prenoreturn` backup or restore verification fails | 18, all @1 | retake; if it fails again, roll back 18→17→16 | yes |
| 9 | Owner NO-GO at the checkpoint | 18, all @1 | roll back to 16 and resume on `a075b89` (recommended), or hold at 18 read-only | yes |
| 10 | Transition of account N fails before commit (Conflict, error) | N still @1 (atomic); earlier accounts @2 if N > 1 | stop; no further account; diagnose; re-run N once the cause is fixed (idempotent) | only via §22-R |
| 11 | Transition of account N commits, post-validation red | N @2 | stop; operator `PaperSnapshotMaintenance.RebuildAsync` if a snapshot is invalid, then re-verify; otherwise §22-R | only via §22-R |
| 12 | Deep verify red after all transitions | all @2 | writer stays stopped; forward fix (rebuild, verifier findings) | only via §22-R |
| 13 | `posttransition` backup, restore or continuation red | all @2 | writer stays stopped; retake; investigate; do not resume without a verified backup | only via §22-R |
| 14 | Smoke red | all @2 | writer stays stopped; forward fix | only via §22-R |
| 15 | A paper writer session appears mid-window | any | every mutating step refuses (exit 140); stop the writer; re-run the preflight census and compare | per phase |
| 16 | Production census or identity differs at any point | any | stop immediately; nothing in this rollout writes to 5432; investigate | per phase |

**§22-R.** After the no-return point the only way back to @1 is an owner-approved restore of the restore-verified `prenoreturn` backup into `ai_investment_paper`, followed by Migration 18 rollback to 16 and a resume on `a075b89`. Because the writer stays quiesced from the backup through the window, this loses no paper activity. This rollout script does not do it and cannot do it: it never drops or recreates `ai_investment_paper`. The documented reset is rehearsed on disposable copies only (`ResetDisposable`). It needs its own owner-approved recovery stage.

## 23. Stop rule

Any exit code other than 0 stops the rollout at that step, unless it is a refusal the checklist expects. When that happens:

- nothing further runs;
- the writer stays stopped;
- the recovery-matrix row for that step applies;
- no step is retried with different inputs without the owner.

## 24. Measured timing (dress rehearsal on a copy of the current real data)

| Step | Seconds | | Step | Seconds |
|---|---:|---|---|---:|
| HardeningPreflight | 8.4 | | Transition soak-1 | 12.4 |
| HardeningQuiesce | 3.5 | | Transition soak-2 | 13.4 |
| Backup pre17 | 5.5 | | Transition synthetic-1 | 14.4 |
| RestoreVerify pre17 (restore 985 ms) | 7.2 | | HardeningDeepVerify | 13.8 |
| HardeningApply17 (SQL 134 ms) | 49.6 | | Backup posttransition | 4.8 |
| Backup post17 / RestoreVerify | 5.6 / 7.6 | | RestoreVerify posttransition (restore 1,788 ms) | 7.0 |
| HardeningApply18 (SQL 215 ms) | 35.0 | | HardeningRestoreContinuation | 146.4 |
| HardeningValidate18 | 15.4 | | HardeningSmoke | 17.7 |
| Backup prenoreturn | 6.9 | | DeepVerify after smoke | 12.9 |
| RestoreVerify prenoreturn (restore 1,878 ms) | 9.0 | | Rollback18 / Rollback17 (if needed) | 5.0 / 6.0 |

Forward path machine time: **≈ 397 s (6.6 min)**. Most of each step's time is EF regeneration and test-host startup; the SQL itself takes milliseconds.

## 25. Downtime model

- **Writer downtime** runs from `HardeningQuiesce` to resume after a green smoke. That is about 7 minutes of machine time, plus the owner's decision time at the GO/NO-GO checkpoint, plus the operator's reading of each result.
- **Planned window:** 30 minutes. **Abort** if the window passes 60 minutes before phase D (roll back to 16). Past D, keep the writer stopped until green rather than abort.
- The real database is 15 MB and 12,937 rows. Every step is dominated by fixed costs, so the rehearsal timing is representative.

## 26. Exact future commands (PAPER-HARDENING-ROLLOUT-1 only; NOT run in this stage)

```powershell
$s = '.\scripts\rollout-paper-environment.ps1'
$go = 'AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT'
# 0. build: clean tree, src equals 0a17ad2, Release
git status --porcelain; git diff --quiet 0a17ad2b5152e7c4e9230f46cba1d754a40adfec HEAD -- src
dotnet build AI-Investment-Analyst.sln -c Release
# A. stop the paper writer (API) first, then:
pwsh -File $s -Step HardeningPreflight
pwsh -File $s -Step HardeningQuiesce
pwsh -File $s -Step Backup -Label pre17
pwsh -File $s -Step RestoreVerify -File <pre17 file printed above>
# B.
pwsh -File $s -Step HardeningApply17 -RolloutApproval $go
pwsh -File $s -Step Backup -Label post17                                 # optional
pwsh -File $s -Step RestoreVerify -File <post17 file>                    # if taken
# C.
pwsh -File $s -Step HardeningApply18 -RolloutApproval $go
pwsh -File $s -Step HardeningValidate18 -RolloutApproval $go
pwsh -File $s -Step Backup -Label prenoreturn
pwsh -File $s -Step RestoreVerify -File <prenoreturn file>
# ---- OWNER GO/NO-GO: separate AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION ----
$noReturn = 'AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION'
# D. (NO-RETURN at the first line)
pwsh -File $s -Step HardeningTransition -Account controlled-paper-soak-1      -RolloutApproval $go -TransitionApproval $noReturn
pwsh -File $s -Step HardeningTransition -Account controlled-paper-soak-2      -RolloutApproval $go -TransitionApproval $noReturn
pwsh -File $s -Step HardeningTransition -Account controlled-paper-synthetic-1 -RolloutApproval $go -TransitionApproval $noReturn
pwsh -File $s -Step HardeningDeepVerify
pwsh -File $s -Step Backup -Label posttransition
pwsh -File $s -Step RestoreVerify -File <posttransition file>
pwsh -File $s -Step HardeningRestoreContinuation -File <posttransition file>
pwsh -File $s -Step HardeningSmoke -RolloutApproval $go
pwsh -File $s -Step AppStart -WriterEnabled          # health + dashboard read on the schema-18 build, then resume normal operation
pwsh -File $s -Step HardeningPreflight               # closing census
# NO-GO / rollback (before D only):
pwsh -File $s -Step HardeningRollback18 -RolloutApproval $go
pwsh -File $s -Step HardeningRollback17 -RolloutApproval $go
```

## 27. Operator checklist

1. [ ] Owner's `AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT` received in writing for this window.
2. [ ] `git status` clean; `src` equals `0a17ad2`; Release build succeeds; `HardeningPreflight` prints `src-equals-schema18-build(0a17ad2)=True`.
3. [ ] Preflight census equals §4/§5: 16 migrations, content `e80cb81a…`, the three @1 digests, risk Healthy, 0 unmarked, Production 15 and `322e9554…`. Any difference: STOP and re-plan.
4. [ ] Writer stopped; `HardeningQuiesce` green (0 sessions, 0 API processes).
5. [ ] `pre17` backup taken and restore-verified (`census-equal`, `schema-equal`, `content-equal` all True).
6. [ ] `HardeningApply17` prints `regenerated = reviewed`, `APPLIED`, `VERIFY-17 …` and `M17ValidationGreen = YES`.
7. [ ] (Optional) `post17` backup restore-verified.
8. [ ] `HardeningApply18`: `regenerated = reviewed`, `snapshots+anchors=0`, `accounts-@1=3/3`, `policy3-diff=0`, `denial-probes=True`, `M18ValidationGreen = YES`.
9. [ ] `HardeningValidate18` passed (1/1).
10. [ ] `prenoreturn` backup taken and **restore-verified**; record its file name and sha256.
11. [ ] **STOP. Present the evidence for items 5–10 to the owner. Obtain the separate `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION`, or NO-GO** (NO-GO: Rollback18, then Rollback17, then preflight equals §4, then resume on `a075b89`).
12. [ ] Transition `controlled-paper-soak-1`: passed; outcome `Transitioned`. **The no-return point is now crossed.**
13. [ ] Transition `controlled-paper-soak-2`: passed.
14. [ ] Transition `controlled-paper-synthetic-1`: passed.
15. [ ] `HardeningDeepVerify` passed.
16. [ ] `posttransition` backup taken and restore-verified.
17. [ ] `HardeningRestoreContinuation` passed (verify plus continuation, copy dropped).
18. [ ] `HardeningSmoke` passed.
19. [ ] Resume the writer on the schema-18 build; `AppStart` health and dashboard reads are green.
20. [ ] Closing `HardeningPreflight`: 18 migrations, all accounts @2, risk Healthy, Production unchanged.
21. [ ] Update the manifests and declarations to deployed state in the closing commit of PAPER-HARDENING-ROLLOUT-1. (`Get-Manifest17`/`Get-Manifest18` refuse until then, by design.)

## 28. Dress rehearsal (disposable copies only)

Source: the restore-verified `hardening1b` backup, whose content equals the current real database. Main copy: `ai_investment_penv1_1eb4837597b6_disposable`.

1. Disposable created at 16, preflight run, quiesced.
2. `pre17` backup taken and restore-verified.
3. Apply18 before 17 refused (147).
4. Apply17 applied, then re-run: verify only.
5. `post17` backup taken.
6. Apply18 applied, then re-run: verify only.
7. Transition attempted before the `prenoreturn` backup: refused (159).
8. Validate18 passed.
9. `prenoreturn` backup taken. The first restore verification failed on the deparse form (see §12). After the fix, the backup was retaken and restore-verified.
10. Out-of-order transition refused (156).
11. Three transitions done; a re-run returned AlreadyApplied.
12. Rollback18 refused after @2 (152).
13. DeepVerify passed.
14. `posttransition` backup taken and restore-verified.
15. RestoreContinuation passed.
16. Smoke passed, then DeepVerify passed again.
17. Clean-rollback rehearsals:
    - a copy of `prenoreturn`: Rollback18, then Rollback17, then preflight shows schema `7d9ec16b…` and content `e80cb81a…` (identical to the original 16);
    - a fresh copy of `pre17`: Apply17, then a new `post17` backup restore-verified, then a clean Rollback17.
18. All five disposable copies dropped.

Rehearsal dumps are kept in `C:\PostgreSQL\paper-16\backups\rehearsal`. Logs and JSON records are in `artifacts/verify/paper-hardening-rollout/`.

## 29. Changes in this stage

- `scripts/rollout-paper-environment.ps1`:
  - the 11 `Hardening*` steps;
  - the parameters `-Account`, `-RolloutApproval` and `-TransitionApproval`;
  - the load-time approval gate;
  - the build-matrix constants;
  - `Backup` labels `pre17`, `post17`, `prenoreturn` and `posttransition`, which can also target a disposable copy and never overwrite;
  - the deparse-normalised restore schema comparison;
  - the helpers `Assert-WriterQuiesced`, `Assert-ReviewedScript`, `Grant-Target`, `Get-PrivilegeDiff`, `Invoke-DenialProbes`, `Get-HardeningCensus`, `New-DisposableFrom`, `Invoke-RolloutOperator` and `Get-BackupKey`.
- `tests/…/Paper/PaperHardeningRolloutOperatorTests.cs`: the gated operator actions, and the pure operator guard with its unit test.
- `tests/AI.Investment.Architecture.Tests/PaperRolloutRuleTests.cs`: pins updated (3 parameters, 37 steps).
- `tests/AI.Investment.Architecture.Tests/PaperHardeningRolloutPlanRuleTests.cs`: plan rules.
- This report and the declaration.

No shipping runtime source (`src/`) changed, so global semantic replay is not required.

## 30. Verification

All of the following were executed:

- **`scripts\build-check.cmd`:** Build succeeded, 0 warnings, 0 errors.
- **Focused:** `PaperHardeningRolloutOperatorTests`, 1 passed + 1 skipped (the gated action, which runs only via the script). Architecture tests: 459/459, including `PaperRolloutRuleTests` (updated pins) and 8 new `PaperHardeningRolloutPlanRuleTests`.
- **`scripts\run-full-suite.cmd`:** **6,281 passed / 0 failed / 152 skipped / 6,433 total**:

  | Project | Passed | Skipped |
  |---|---:|---:|
  | Domain | 1,765 | |
  | Application | 742 | |
  | Dashboard | 145 | |
  | Safety | 394 | |
  | Architecture | 459 | |
  | Api | 1,876 | 112 |
  | Integration | 900 | 40 |

  Compared with 1B (6,273 / 151): +8 rule tests and the operator-guard test, and +1 skip (the gated operator action).
- **Script:** PowerShell parser reports 0 errors. Every guard and approval refusal was exercised (§8, §9). The whole plan was dress-rehearsed (§28).
- **Real target:** the closing read-only `HardeningPreflight` census digest `153adfd3e1aafe9c3e9c1cb65057305c12ed0702b3b70e8c249b563fba082247` is identical to the opening one. No disposable databases are left on the paper cluster (`ai_investment_paper`, `postgres` only). Production: 15 migrations, census `322e9554…`, unchanged.
- **No `src/` change,** so the global semantic replay is not required.

## 31. Readiness flags

| Flag | Value |
|---|---|
| PlanOnly | YES |
| RealPaperWrite | NO |
| ProductionWrite | NO |
| Migration17ExactIdVerified | YES |
| Migration18ExactIdVerified | YES |
| Schema17BuildPinned | YES |
| Schema18BuildPinned | YES |
| Pre17BackupPlanned | YES |
| Pre17RestoreVerificationPlanned | YES |
| PreNoReturnBackupMandatory | YES |
| PreNoReturnRestoreVerificationMandatory | YES |
| InitialRolloutApprovalRequired | YES |
| SeparateV1ToV2NoReturnApprovalRequired | YES |
| AccountTransitionOrderDefined | YES |
| TransitionPerAccountValidationDefined | YES |
| DeepVerifierPlanned | YES |
| PostTransitionBackupPlanned | YES |
| RestoreContinuationPlanned | YES |
| RuntimeSmokePlanned | YES |
| RecoveryMatrixComplete | YES |
| ExactCommandsPrepared | YES |
| OperatorChecklistPrepared | YES |
| ProductionExpectedMigrationCount | 15 |
| RealPaperCurrentMigrationCount | 16 |
| RealPaperFutureMigrationCount | 18 |
| SyntheticOnly | YES |
| RealSecurityPaperEnabled | NO |
| LiveVenueEnabled | NO |

## 32. Stop conditions for this stage (none triggered)

None of the stop conditions occurred:

- No real Paper or Production write: the only real-target step was the read-only `HardeningPreflight`, and the approval refusals exit before any connection.
- No migration ID mismatch and no build ambiguity: the matrix is mechanically pinned.
- No reviewed-script mismatch: regenerated equals reviewed for 17 and 18.
- The current real content equals the latest restore-verified backup.
- No writer session was active.
- The Production census is unchanged (15 migrations, `322e9554…`).

The one defect found, the restore schema comparison (§12), was fixed and re-proven before this report.

## 33. Next stage

**PAPER-HARDENING-ROLLOUT-1** executes this plan against `ai_investment_paper`. It needs the owner's explicit `AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT`, and phase D additionally needs the separate `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION` at the checkpoint.

**STOP — awaiting explicit owner rollout approval.**
