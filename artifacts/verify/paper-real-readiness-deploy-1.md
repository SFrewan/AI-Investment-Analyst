# PAPER-REAL-READINESS-DEPLOY-1 — real-security paper data foundation deployed to real Paper

Approval: `AUTHORIZE_PAPER_REAL_READINESS_MIGRATION19`, given by the owner on 2026-11-24. It covers migrations 19 and 20, the policy 4 and 5 grants, and the Security Master reference import.
It does **not** cover: the dedicated account, real-security execution, network acquisition, Shari'ah approval, or RealSecurityPaperEnabled.
Plan: `paper-real-readiness-deploy-plan-1.md` §23 (commit `cc02909`).

**Verdict: GREEN.** Real Paper is at 20 migrations with the Security Master registered. Real-security execution remains BLOCKED: the wall holds at 55 checked / 0 executable, and no Production write was made.

## 1. Gap found before any write, and the owner's decision

Step 9 of the approved plan could not run as written against real Paper at 20:
- `-Step HardeningDeepVerify` asserts exactly 18 migrations;
- the 55-security wall check existed only inside the disposable-only rehearsal.

The owner chose to fix the tooling before deploying. Commit `bcfde05` added:
- **`-Step ReadinessVerify`.** It reads the target only through server-enforced read-only sessions (`default_transaction_read_only=on`, checked with `SHOW transaction_read_only`).
  - At 18 it records the existing paper state and never overwrites a record.
  - At 20 it proves that state unchanged, the risk projection Healthy, history GREEN for every account, the registry and every imported identity sound, and the wall at 0 executable.
- **`-Step RehearseReadinessVerify`.** The exact sequence on one disposable restore.

At 18 the record step checks state only. This build reads schema 19 and later, so its EF risk and history readers report `Unavailable` on an 18 database. At 18, risk comes from `HardeningPreflight`'s SQL census, which does not depend on the build.

Verification of `bcfde05`:
- build-check: 0 warnings;
- full suite: 6,333 passed / 0 failed / 154 skipped (+1, the new rule test);
- dress rehearsal on a copy of the posttransition backup: GREEN. State unchanged, history GREEN ×3, registry 3 + 55, wall 55/0.

## 2. Execution (2026-11-24, HEAD `bcfde05`; every step exited 0)

| # | Step | Result |
|---|---|---|
| 1 | `HardeningPreflight` | 18 migrations, digest `29f32a67…`, risk Healthy 469/469, 0 writer sessions, 0 API processes |
| 1b | `ReadinessVerify -ExpectedMigrations 18` | state recorded: `paper-real-readiness-deploy-1/state-ai_investment_paper-20261124T115205Z.json` |
| 2 | `HardeningQuiesce` | 0 writer sessions, no API process |
| 3 | `Backup -Label prereadiness` + `RestoreVerify` | `ai_investment_paper-20261124T115222Z-bcfde05-prereadiness.dump`, sha256 `d09e5a29…0704`; restore equal (census, schema, content) |
| 4 | `ReadinessApply19` | regenerated = reviewed (`62f76f645a6db3cc`); 18→19 in 281 ms; policy 4 |
| 5 | `ReadinessApply20` | regenerated = reviewed (`510e6cd533cf8497`); 19→20 in 224 ms; policy 5 |
| 6 | `ReferenceSnapshot` | `security-master-snapshot-20261124T115423Z.json`, sha256 `386ea8ff…8d0e`, content digest `a4363de1…0c02`; 55 securities, 55 companies, 94 identifiers; Production census unchanged |
| 7 | `ReadinessImportReference` | **Imported**: 55 securities, 55 SecurityMaster registrations. This is the no-return point: forward fix only |
| 8 | `Backup -Label postreadiness` + `RestoreVerify` | `ai_investment_paper-20261124T115448Z-bcfde05-postreadiness.dump`, sha256 `486b837f…a57e`, 20 migrations; restore equal |
| 9 | `ReadinessVerify -ExpectedMigrations 20 -Snapshot …` | state unchanged (headers, snapshots, anchors, fills, ledger, positions, audit, orders, assessments); risk Healthy; history GREEN for all 3 accounts; registry 3 Synthetic + 55 SecurityMaster, identities sound; **wall 55 checked, 0 executable** |
| 10 | `AppStart` (writer off) | live, health/ready 200, status/paper/risk 200, anonymous 401, POST 405; paper and Production censuses equal before and after; 0 permission-denied, 0 migrate mentions, 0 errors |

## 3. Closing state

| Item | Before | After |
|---|---|---|
| Real Paper migrations | 18 (`20261123152034_PaperHardening1B`) | **20** (`20261124045601_PaperReferenceData1`) |
| Runtime policy | 3 | **5** |
| Hardening census | `29f32a67…` | `544a54f6…` (the schema changed, which is expected) |
| `-Step Census` | `4392bfc9…` | `1ac23064…` (47 tables, 13,266 rows) |
| Account digests (all 3) | identical | identical (seq 3146 / 2959 / 193; v1-state and v1-audit unchanged) |
| Risk | Healthy 469/469 | Healthy 469/469 |
| Registry | 3 Synthetic | 3 Synthetic + 55 SecurityMaster |
| Production | 15 migrations, `322e9554…` | unchanged |

Two notes on the digests:
- The row-text digests (content and economic) change at 19 because `strategy_id` columns are added. Preserved state is proven by the column-scoped state record instead (step 9).
- The rehearsal snapshot (`e7f7c7b1…`) was rehearsal evidence only. The import used the fresh export from step 6.

## 4. Rollback

Forward fix only. Both 20 and 19 refuse to roll back, because the reference evidence and the SecurityMaster registrations are append-only. The last resort is to restore the prereadiness backup above, which is restore-verified. No economic row references a real security.

## 5. Still blocked (unchanged owner decisions)

| Blocker | Status |
|---|---|
| Instrument-class source | none; all 55 are Unknown, so InstrumentEligibility is NotEvaluable |
| Listing / venue / currency | NOT_EVALUABLE; no source |
| Dedicated account `controlled-real-security-paper-1` | designed, not created; InitialPaperCapital OWNER_DECISION_REQUIRED |
| Real strategy risk caps | OWNER_DECISION_REQUIRED |
| Project contact deployment value | OWNER_INPUT_REQUIRED |
| Qualified external Shari'ah approval | PENDING |
| RealSecurityPaperEnabled | false |
| Live venue | disabled |

## 6. Follow-ups

- The 19 and 20 manifests (`paper-real-readiness-1-manifest.json`, `paper-reference-data-1-manifest.json`) still say created-not-deployed. By the PAPER-HARDENING-ROLLOUT-CLOSE precedent, they move to DEPLOYED_REAL_PAPER (never Production) in a separate close stage, together with the rule tests and script guards that pin them.
- The real export and import logs (`rd-export.log`, `rd-import.log`) were written to `artifacts/verify/paper-real-readiness-deploy-plan-1/`. They replaced the plan stage's rehearsal export and import logs of the same name. The rehearsal snapshot file itself is untouched.
- Backup retention: there are now 12 real backups. `-Step Retention` (keep 10) was not run.
