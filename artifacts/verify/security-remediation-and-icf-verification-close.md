# SECURITY-REMEDIATION-AND-ICF-VERIFICATION-CLOSE

| Field | Value |
|---|---|
| Parent | SECURITY-REMEDIATION-AND-ICF-IMPLEMENTATION (`artifacts/verify/security-remediation-and-icf-implementation.md`, not modified) |
| HEAD at start | `1811348ab9e91fb39ade428ed0d928ceea76390a` |
| Engineering verdict | **GREEN**: full required test scope executed (0 failed), semantic replay reproduced, rehearsal and wall verified on the final change set |
| Operational readiness verdict | **BLOCKED / not GREEN**: the off-machine evidence backup is missing (owner destination) and no owner signing key is enrolled |

## 1. Preflight and change inventory

- **Repository:** HEAD `1811348`, branch master, SDK 8.0.417.
- **Starting change set:** 28 files (12 modified, 16 new), exactly the set listed in the parent report. Nothing unexpected; nothing reverted. Hash manifest: `artifacts/verify/sricf-close/change-manifest.txt`.
- **Added by this stage (fixes found by verification, plus incident guards):**
  - `scripts/rollout-paper-environment.ps1`: `Write-EvidenceLog`, which never overwrites a log.
  - `tests/AI.Investment.Architecture.Tests/SecretHandlingRuleTests.cs`
  - `tests/AI.Investment.Application.UnitTests/Observability/ReadinessObservatoryTests.cs`: the 11→12 gate pin, made deliberately, plus an issuer-gate assertion.
  - `Domain/Securities/InstrumentClassification.cs`: CIK removed from `IcfTitleFact` and `IcfInput`, as required by the existing CIK-only-on-Company architecture rule.
  - Builder: strict handling of acceptance-instant disagreements, and reconciliation counters.
  - `scripts/production-restore-verify.ps1`: variable `$ro` renamed to `$readOnlyState`.
  - `scripts/run-isolated-suite.ps1`: TRX output and concurrency limits.

## 2. Resources (measured)

| Item | Value |
|---|---|
| RAM | 24.41 GiB total; ~4.0–4.5 GiB free during the runs |
| Commit headroom | 7.4–8.2 GiB free of a 32.41 GiB limit |
| Pagefile | 8 GiB, ~2.8 GiB used |
| Disk C: | 4.74 → 4.97 GiB free |
| CPUs | 12 logical |
| Owner workloads (untouched) | sqlservr 3.8 GiB, Batch 3.5 GiB, w3wp 2.7 GiB, Visual Studio |

**Method:**
- one Release build (`-m:2 -nodeReuse:false`), then `--no-build`;
- one test project at a time, `RunConfiguration.MaxCpuCount=1`, `xUnit.MaxParallelThreads=2`;
- build servers shut down after each build;
- each project in its own guarded disposable database, dropped afterwards (0 left).

No suite was killed. No additional resources were needed for verification.

## 3. Test results (final change set; TRX files in `artifacts/verify/sricf-close/`)

| Assembly | Passed | Failed | Skipped | Baseline (11-24 full-suite.log) | Δ passed |
|---|---:|---:|---:|---|---:|
| Domain.UnitTests | 1848 | 0 | 0 | 1777 | +71: InstrumentClassificationTests (grammar 28+15, decisions 17, gate 11) |
| Application.UnitTests | 746 | 0 | 0 | 746 | 0 (one pin updated deliberately: 12 gates) |
| Safety.Tests | 394 | 0 | 0 | 394 | 0 |
| Architecture.Tests | 496 | 0 | 0 | 490 | +6: SecretHandlingRuleTests |
| Dashboard.Tests | 145 | 0 | 0 | 145 | 0 |
| Integration.Tests | 936 | 0 | 42 | 910 / 42 | +26: DisposableTestDatabaseGuardTests 18, InstrumentClassFoundationImportTests 4, PaperMutationAuthorizationTests 3, InstrumentClassificationBuildTests 1 |
| Api.Tests | 1876 | 0 | 112 | 1876 / 112 | 0 |
| **Total** | **6441** | **0** | **154** | **6338 / 0 / 154 / 6492** | **+103**; total 6595 |

- Skips are unchanged per assembly (42 + 112). Every new skippable test ran and passed in its run.
- Build: 0 warnings, 0 errors.
- Secret scan: 0 findings; self-test 14/14.
- **Semantic replay** (`run-semantic-replay.ps1`, read-only Production via `aiinv_readonly`): build-inputs, sched13 ×2, marketcap, debt v1/v2/v3, npi-1d, rule344 v1/v2 and receipts all exit 0. **ALL RECEIPTS REPRODUCED.** The 26 MB workspace was deleted afterwards.

## 4. Classification (re-verified on the final code)

Declaration `declarations/reference/instrument-classification-1.json`:
- digest `90e9a5c812a201b11f1f270c3a31025e7afb5aa4d234e06ce5edebc9fa06e417`;
- reproduced identically by the Integration run;
- reverse-order digest equal (asserted).

| Outcome | n | Securities |
|---|---:|---|
| CommonEquity **structure**, issuer status not evidenced | 34 | AIM AIMD AMST BGDE BOLT CDLX CHPT COOK CVNA EAF EFOI FTK HIPO HYFM HYMC ISPC LGMK MSGM MSTR NCPL NTRB PLUR POST POWL SENS SHPW SIRI SSKN SUIC VATE VCNX VTVT WMT ZWS |
| BindingRouteNotApproved | 15 | AXDX BIOR BRDS CFMS CLRD CYRN DM HOFV MDP MRSN NVEE NXTP SEEL SOND STAF |
| CoverPageEvidenceConflicted | 3 | BYFC CELU COCP |
| ClassDesignationConflict | 1 | FUBO |
| ParValueConflict | 1 | UPXI |
| IssuerStatusUnresolved | 1 | SLG |

All 55 SecurityIds are accounted for (34 + 15 + 3 + 1 + 1 + 1).

### Document reconciliation

| Source | Documents |
|---|---:|
| Annual manifest (55 issuers) | 308 |
| DOM-4 references | 79 → 77 distinct (2 repeated); 0 overlap with annual |
| **Processed** | **385** (0 missing, 0 digest mismatches) |

- The DOM-4 declarations reference **109 distinct** filing documents across all issuers; **32 belong to issuers outside the 55**, so they cannot bind and are excluded.
- The earlier "413 = 105 + 308" uses a prior stage's DOM-4 object count (105), recorded but not reproduced. Its gap to 77 is DOM-4 material for issuers outside the 55.

### Facts and timing

- 481 facts were extracted; 475 are timed.
- **The six 5-hour disagreements** (`artifacts/verify/sricf-close/acceptance-disagreements.json`) are all SIRI 10-Ks, accessions `0000908937-21-000015 … -26-000006`. The annual manifest gives ~09:xx Z; the held submissions object `468ee698…` gives ~14:xx Z.
- The sealed rule (`PublishedAtUtc = acceptanceDateTime`) cannot choose between two held sealed sources. Under the parent stage's "later" rule they were resolved; **they are now refused as UNTIMED** (they may refuse, never decide). Both values and their provenance are recorded in the declaration. SIRI is unchanged: its deciding fact is the 8-K `0001104659-24-098372`.
- **The nine recovered cases** (SIRI FTK AIM VCNX NCPL CDLX NTRB SHPW AMST): every deciding fact is timed by a held, re-hashed SEC submissions document. None is in the disagreement set.
- **Point in time:** the rehearsal asserted that 0 classes are visible before the @2 import time and 34 after. Facts and issuer statements after the cut-off are inadmissible (unit cases 54/67/75).

## 5. Gates, authorization, wall

- **Issuer-status gate:** mandatory, 12th gate. Unknown → NotEvaluable; unsupported, untrusted, untimed or contradictory → Fail (unit cases 59–68, plus Application and Integration assertions).
- **Authorization** (Integration, throwaway key only; never enrolled), all refused as required:
  - signed record accepted only unmodified;
  - modified record, owner swap or other namespace → OwnerSignatureInvalid;
  - other database or cluster → refused;
  - other snapshot → refused;
  - moved predecessor → refused;
  - unenrolled real `allowed_signers` → OwnerSignerNotEnrolled;
  - importer: predecessor mismatch, equal as-of, older snapshot → refused;
  - interrupted import → 0 rows;
  - concurrent imports → exactly one write;
  - idempotent no-op only with proof.

  The old token is pinned to `a4363de1…`: the harness assertion is exercised, and the rollout-script refusal is verified statically. The real-Paper mutating step was deliberately not invoked.
- **Wall:**
  - rehearsal (final code): **55 checked / 0 executable**;
  - real Paper, read-only `ReadinessVerify` on the final code: migration 20, registry 3 + 55, snapshot `a4363de1…`, accounts @2 3/3, **wall 55 checked / 0 executable**. The log was written to a new file `rd-verify-20-ai_investment_paper-20261205T014832353Z.log`; **0 existing files changed** (the overwrite guard is proven live).
- **Synthetic regression:** the Integration controlled-paper scenario and runtime tests pass unchanged.

## 6. Incident disposition

1. **`paper_runtime` secret printed (2026-12-05) → CLOSED.**
   - Rotated the same session; old secret refused; consumer verified (`credential/rotate-paper-runtime.json`).
   - Root causes guarded by Architecture tests: no `DbConnectionStringBuilder` in scripts; no alias-named functions; the credential scripts never print secret variables.
   - All tracked scripts were reviewed: no offenders.
2. **`rd-verify-20-ai_investment_paper.log` overwritten → PERMANENT EVIDENCE LOSS recorded.**
   - The authorized local locations were searched (replay and schema backups, `C:\AIInvestmentBackups`, the Paper backups, the handover folder, `Claude outputs`, the user profile): no preserved copy exists.
   - No reconstruction was made. The DEPLOY-1 results remain in `paper-real-readiness-deploy-1.md`.
   - Prevention: `Write-EvidenceLog` (CreateNew plus a unique name), pinned by an Architecture test and proven live.

## 7. Backup status

- Production backup `ai_investment-backup-20261205T003602Z.dump` (`9ddb9377…`) and its restore verification are preserved.
- The **off-machine evidence backup is NOT done.** There is no owner-controlled destination: one virtual disk, 4.97 GiB free, about 7.4 GiB of evidence.

## 8. Safety state

| Item | State |
|---|---|
| Executable real securities | 0 / 55 |
| RealSecurityPaperEnabled | false |
| LiveVenueEnabled | false |
| Shari'ah | PENDING |
| Autonomy | L3 |
| Production application-data write | none |
| Real-Paper import | none |
| Push | none |

## 9. Remaining owner actions

1. Provide an owner-controlled, encrypted, off-machine destination of at least 20 GiB.
2. Privately confirm that no account uses the H059 default word.
3. Before any future real-Paper import: generate a signing key outside any agent session and add its public key to `declarations/deployment/authorizations/allowed_signers`.

**Next recommended stage:** OFF-MACHINE-EVIDENCE-BACKUP, once the owner supplies the destination. Then listing status and issuer-status sourcing, both separately decided.
