# SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION — execution report

| Field | Value |
|---|---|
| HEAD | `1811348ab9e91fb39ade428ed0d928ceea76390a` (unchanged; **no commit**, no push) |
| Date | 2026-12-05 (UTC) |
| Verdict | **YELLOW** — security work A, B, D and E verified; F1–F5 implemented and verified by focused unit and integration tests; **full suite not completed** (stopped by the host for low memory); semantic replay not run; off-machine backup blocked on the owner |

## 0. Incidents (agent-caused; reported first)

1. **Secret displayed in the transcript.** A PowerShell parsing error (`DbConnectionStringBuilder` used as a dictionary) printed two connection strings:
   - the main-cluster `postgres` password, which was already exposed in git history;
   - the real-Paper **`paper_runtime`** password, which had not been exposed before.

   Both were rotated in this stage (§A); each old value is verified refused. A second, smaller slip (a helper named `H`, which is the `Get-History` alias) echoed the H059 test literal in an error message. That literal is in a tracked public test file and matches no credential store on this machine.
2. **Evidence log overwritten.** The first real-Paper `ReadinessVerify` used a relative `-Snapshot` path and failed. It wrote over `artifacts/verify/paper-real-readiness-deploy-1/rd-verify-20-ai_investment_paper.log`, very likely DEPLOY-1's raw log from 2026-11-24. That run's results remain recorded in `paper-real-readiness-deploy-1.md`. The log now holds this stage's successful verify.
3. **Full suite killed.** The host stopped the background run for low memory, so it did not complete. Its disposable database was found and dropped afterwards (0 remain).

## A. Credential remediation — DONE (VERIFIED)

`scripts/credential-remediation.ps1`. Secrets are generated in-process (40 characters, CSPRNG) and set as SCRAM-SHA-256 verifiers, so no plaintext reaches SQL text or logs. They are stored as DPAPI CurrentUser files in `C:\PostgreSQL\main-16\credentials` (ACL: owner and SYSTEM). No value was typed, printed or committed.

| Step | Result |
|---|---|
| Recovery path | Elevated local admin (break-glass via `pg_hba`). The 2026-09-19 dump re-hashed `d19ad6ce…b8b0b8`, matching its record. |
| Verifier self-test (throwaway role) | accept=True, rejectWrong=True |
| `postgres` rotation (cluster `7678349747360292516`) | new login True; **old secret refused True**. The old secret was used once, to authenticate the rotation itself. |
| Roles | `aiinv_backup`, `aiinv_readonly` (pg_read_all_data, default read-only, NOSUPERUSER) and `aiinv_test` (CREATEDB only). PUBLIC `CONNECT` revoked on `ai_investment` and `ai_investment_tests`; `aiinv_test` has no access to either (verified). |
| Consumers | API `Database:ConnectionString` → postgres (rotated); `AIINV_DESIGNTIME_DB` → aiinv_readonly; `AIINV_TEST_POSTGRES` → aiinv_test. All verified to connect. |
| `paper_runtime` rotation (Paper `7703897153962947100`, via `paper_admin`) | new login True, consumer True, old refused True; no active sessions; no application data touched |
| Listen surface | `listen_addresses='localhost'` (ALTER SYSTEM), main-cluster restart with no client sessions; sockets now `::1,127.0.0.1`; all consumers re-verified |
| Records | `artifacts/verify/security-remediation-and-icf-implementation/credential/*.json` (value-free) |

**Not done:**
- The API still uses the superuser. A least-privilege runtime role needs a GuardWrites grant review.
- History purge is not done (destructive; owner decision). The old `postgres` value remains readable in history but is dead.

## B. Secret-scan remediation — DONE in the working tree (VERIFIED)

- **H059:** `RawArchiveRootTests.cs:503` and `ApiFactory.cs:58` (same literal) now hold `fabricated-test-only-not-a-credential`, and `AcquisitionHarness.cs:53` holds `fabricated-test-only-eodhd-api-key`. A digest comparison found the literal in none of the 8 credential stores on this machine. Owner confirmation for systems beyond this machine is still required.
- **Scanner:** classification is now structural (EXPRESSION, REGEX_SOURCE, CODE_IDENTIFIER, the FABRICATED sentinel, and exact PLACEHOLDER tokens in tests/tools/refusal script). `ApiFactory.cs` was removed from the allow-list (a tightening). No class allow-list was added.
- **Scan result:** 0 findings. Classified: EXPRESSION 53, REGEX_SOURCE 3, CODE_IDENTIFIER 2, FABRICATED 3, PLACEHOLDER 61; 8 exact-path allowances unchanged in meaning.
- `scripts/secret-scan-selftest.ps1`: 14/14. Realistic secrets, default-password words, out-of-scope placeholders and an uppercase variant all stay FINDINGs.
- **Confirmed exposures:** the historical `postgres` password, now rotated and refused. **Unexplained findings:** 0. The project is **not** declared secret-free: the scanner is pattern-based and the history still contains the old value.

## C. Evidence protection — BLOCKED (owner)

One 300 GiB virtual disk with **4.85 GiB free**; no second disk, removable media or network share. Evidence is about 7.4 GiB.

**Owner action:** attach an owner-controlled destination of at least 20 GiB (a USB disk passed through to the VM, or an encrypted share), encrypted on the destination. Nothing was staged on C:.

## D. Production backup and censuses — DONE (VERIFIED)

| Item | Result |
|---|---|
| Backup (as `aiinv_backup`, read-only session) | `C:\AIInvestmentBackups\ai_investment-backup-20261205T003602Z.dump`, 66,163,408 bytes, SHA-256 `9ddb937701673a3c45f53ab7f8a9dda4fe98c87593ebd25397a543735cd7907b`. `sha256sum` agrees with `Get-FileHash`. |
| Restore (`scripts/production-restore-verify.ps1`) | Into `ai_investment_rv4e8cf86a507b_tests` as `aiinv_test`: exit 0 in 42.5 s, then dropped. Restored == Production: 15 migrations (last `20260918135130_DOM5BCorporateActionSecurityFk`), 33 tables, 1,536,023 rows, census `322e9554…` == recorded. |
| Production census | Read-only, server-checked: 15 migrations, unchanged |
| Real-Paper ReadinessVerify | Migration 20; registry 3 Synthetic + 55 SecurityMaster; snapshot `a4363de1…`; 55 versions; 3 accounts @2; history GREEN; **wall 55 checked / 0 executable** |

## E. Safe test environment — DONE (VERIFIED)

- `scripts/run-isolated-suite.ps1`: creates `ai_investment_t<12 hex>_tests` as `aiinv_test`, stamps the nonce comment, and drops the database afterwards.
- `DisposableTestDatabaseGuard` runs before any migration and before **every** truncate. It checks: the name pattern bound to the nonce; refusal of Production, `ai_investment_tests`, Paper names, `_disposable` names, port 5433 and non-loopback hosts; the role (non-superuser `aiinv_test`); ownership; the cluster id (≠ Paper); the nonce comment; and the absence of foreign tables. `PostgresFixture` no longer drops a guarded database.
- **Negative tests:** 17 static, 1 pre-connect, and 1 live test (wrong nonce, role and cluster, plus the legacy database). All pass in the isolated run (22/22 together with `PaperReferenceDataTests`).
- Identity proof per run: cluster `7678349747360292516`, role `aiinv_test`, database and nonce printed by the runner.
- **Not executed:** a live fixture run aimed at `ai_investment_tests` (blocked by the harness). The static test and the revoked `CONNECT` cover it.

## F. Instrument Class Foundation — IMPLEMENTED; focused verification passed

| Part | What was built |
|---|---|
| **F1** engine (`Domain/Securities/InstrumentClassification.cs`) | Anchored `icf-title-rule@1` (T1/T2, P1–P4), persisted interval-bound ticker binding (sample400 refused), digest verification, cut-off admissibility using **acceptance instants only** (date-only facts never decide; they refuse only when filed ≥2 days before the cut-off), C0–C8, conflicted cover pages refuse, deterministic declaration digest |
| **F2** issuer-status gate | New `RealSecurityGate.IssuerStatus = 12`, unconditional in the gate array with no input that removes it. Unknown → NotEvaluable; Reit, Fund, BDC, Depositary, Other → Fail; untimed, unverified or contradictory evidence → Fail; post-cut-off facts ignored. Enum (10 values) and `InstrumentClassPolicy` unchanged. No issuer-status source exists, so every security stays NotEvaluable at this gate. |
| **F3** snapshot @2 | `security-master-snapshot@2` binds `ClassificationDeclarationDigest` into the content digest; @1 hashing and JSON are byte-identical. @1 carrying a class → refused. @2 classes limited to {Unknown, CommonEquity} and bound to the declaration tag. `ClassificationOverlay.Apply/Verify` |
| **F4** point in time | `EfPaperReadinessSource.ReadReferenceAtAsync`: a version counts only if its snapshot's as-of **and import time** are ≤ the cut-off; ended versions and historical Unknown are preserved. The importer refuses an equal as-of with a different digest. |
| **F5** authorization | `paper-mutation-authorization@2` binds owner, stage, action, environment, cluster, database, baseline, predecessor, snapshot and declaration digests, and the intended mutation. Owner authentication is an **OpenSSH detached signature** (namespace `aiinv-paper-mutation@2`) checked against `declarations/deployment/authorizations/allowed_signers`, which is **empty**, so everything is refused. Importer: `ImportBoundAsync` checks the predecessor inside the locked SERIALIZABLE transaction; `AlreadyImported` only with proof of completion. The old readiness token is restricted to `a4363de1…` in both the rollout script and the test harness. |

### Classification result (all 55) — `declarations/reference/instrument-classification-1.json`, digest `cd187bd9d6ab76ebf32f3898a4e0097ea68869b55136e2a25929af5916d77733`

**Inputs:**
- 385 documents considered: all read and re-hashed; 0 missing; 0 mismatched.
- 481 facts, all with acceptance instants. These come from the annual manifest plus 74 held, re-hashed submissions documents. 6 instant disagreements between the two sources were resolved to the later instant.
- 12 conflicted documents.

| Outcome | n | Securities |
|---|---:|---|
| CommonEquity **structure** (issuer status not evidenced → gate NotEvaluable) | **34** | AIM AIMD AMST BGDE BOLT CDLX CHPT COOK CVNA EAF EFOI FTK HIPO HYFM HYMC ISPC LGMK MSGM MSTR NCPL NTRB PLUR POST POWL SENS SHPW SIRI SSKN SUIC VATE VCNX VTVT WMT ZWS |
| BindingRouteNotApproved | 15 | AXDX BIOR BRDS CFMS CLRD CYRN DM HOFV MDP MRSN NVEE NXTP SEEL SOND STAF |
| CoverPageEvidenceConflicted | 3 | BYFC, CELU, COCP (the reader refuses their 12(b) facts as tag-vs-table conflicts) |
| ClassDesignationConflict / ParValueConflict / IssuerStatusUnresolved | 1/1/1 | FUBO / UPXI / SLG (REIT statement verified by re-hash and exact phrase) |

The expected count was about 26. The difference is explained:
- **+9:** SIRI, FTK, AIM, VCNX, NCPL, CDLX, NTRB, SHPW and AMST now have held acceptance instants.
- **−1:** CELU is newly refused as conflicted.
- 34 is a measurement, not a target.

### Rehearsal (disposable `_tests` database; not a Paper copy)

- @1 (55) imported.
- @2 bound to @1 imported, appending exactly 34 versions.
- Replay → AlreadyImported (proven).
- Equal-as-of → refused; older → refused.
- **Wall: 55 checked, 0 executable.** Before the @2 import time, 0 classes are visible; afterwards, 34.

### Tests

| Suite | Result |
|---|---|
| Domain.UnitTests (whole project) | **1848/1848** passed. 1 existing pin updated deliberately: gate count 11→12, fixture supplies verified operating-company evidence; +2 matrix rows. |
| InstrumentClassificationTests | 71/71 |
| Integration, focused (isolated database) | 29/29: InstrumentClassFoundationImportTests, PaperMutationAuthorizationTests (real ssh-keygen with a throwaway key), PaperReferenceDataTests, DisposableTestDatabaseGuardTests |
| Builder and rehearsal | 1/1 (gated) |
| Release build | 0 warnings, 0 errors (before the F changes; projects rebuilt clean since) |
| **Full suite** | **NOT COMPLETED** (killed for low memory). The delta against 6338/0/154 is **not accounted**. |
| Semantic replay | **NOT RUN** |
| Architecture and safety projects | **NOT RUN** separately. The risk is pins on `SecurityMasterSnapshot.cs` and the rollout script; the import-step edit was added between pinned lines. |

## Readiness flags

| Flag | Value |
|---|---|
| CredentialRotationVerified | **true** (postgres, paper_runtime) |
| LeastPrivilegeRolesReady | **true** (backup, readonly, test; API runtime role not yet) |
| SecretScanRemediationComplete | **true** in the working tree (uncommitted); H059 owner confirmation pending |
| OffMachineEvidenceBackupVerified | **false** (blocked) |
| ProductionBackupCurrent | **true** (2026-12-05, local only) |
| RestoreVerificationPassed | **true** |
| ProductionCensusFresh | **true** |
| PaperCensusFresh | **true** |
| SafeTestEnvironmentReady | **true** |
| InstrumentClassificationImplemented | **true** (uncommitted) |
| IssuerStatusGateImplemented | **true** (uncommitted) |
| AuthorizationReplayFixImplemented | **true** (uncommitted; no signer enrolled) |
| PointInTimeFixImplemented | **true** (uncommitted) |
| FullSuitePassed | **false** (not completed) |
| SemanticReplayPassed | **false** (not run) |
| DisposableRehearsalPassed | **true** (main-cluster disposable; Paper-copy rehearsal not run) |
| ClassificationCoverage | 34/55 structure; 0/55 eligible |
| ExecutionWallChecked | 55 (real Paper: 0 executable; rehearsal: 0 executable) |
| ExecutableRealSecurities | 0 |
| ProductionWritePerformed | false (role and ACL catalog changes only; no application data or schema) |
| RealPaperWritePerformed | false (`paper_runtime` password changed; no application data) |
| RealSecurityPaperEnabled / LiveVenueEnabled | false / false |
| QualifiedExternalShariahApprovalReceived | false (PENDING) |
| AutonomyLevel | L3 |
| GitCommitCreated / GitPushPerformed | false / false |

## Remaining actions

1. **Owner:** free memory and disk, or grant more to the VM (4.85 GiB disk free; the full suite was killed for low memory). Then ask for: `pwsh -File scripts\run-isolated-suite.ps1 -Log artifacts\verify\sricf-full-suite.log`, then `scripts\run-semantic-replay.ps1`, then a delta audit and commit.
2. **Owner:** attach an off-machine destination of at least 20 GiB, encrypted (Work Package C).
3. **Owner:** confirm privately that no account uses the H059 default word.
4. **Owner (future):** enroll a signing key in `allowed_signers`, generated outside any agent session, before any real-Paper import. None is requested now.
5. **Engineering:**
   - a least-privilege API runtime role;
   - an optional git-history purge (destructive; owner decision);
   - a Paper-copy rehearsal of the @2 import once a real-Paper import is planned.
