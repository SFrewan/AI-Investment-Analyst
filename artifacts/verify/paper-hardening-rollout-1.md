# PAPER-HARDENING-ROLLOUT-1 — execution report

**Verdict: GREEN.** Real `ai_investment_paper` is now at Migration 18 with policy-3 grants. All three accounts are @2. Production is unchanged (15 migrations, census `322e9554…`).

Plan: `artifacts/verify/paper-hardening-rollout-plan-1.md` (commit `fd69502`). Declaration: `declarations/deployment/paper-hardening-rollout-1.json`.

## Approvals
1. `AUTHORIZE_CONTROLLED_PAPER_HARDENING_ROLLOUT`: given by the owner before phase A.
2. `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION`: given by the owner at the GO/NO-GO checkpoint, after reviewing the phase-C evidence.

## Execution (every step exit 0; none hit the stop rule)

| Phase | Step | Result | Time (s) |
|---|---|---|---:|
| 0 | Build check | Clean tree, `src` = `0a17ad2`, Release build with 0 warnings, no API process | — |
| A | HardeningPreflight | Census equal to the plan (16, `7d9ec16b…`, `e80cb81a…`, three @1 digests) | 6.5 |
| A | HardeningQuiesce | 0 writer sessions, 0 API processes | 3.6 |
| A | Backup pre17 + RestoreVerify | `7a0a1e4f…`, restore-verified (restore 1,254 ms) | 4.3 + 7.4 |
| B | HardeningApply17 | Regenerated = reviewed; SQL 111 ms; policy 2; **M17ValidationGreen = YES** | 49.0 |
| B | Backup post17 + RestoreVerify | `7f7e72b5…`, restore-verified | 4.4 + 7.8 |
| C | HardeningApply18 | Regenerated = reviewed; SQL 297 ms; policy 3; 3/3 accounts @1; 0 snapshots or anchors; **M18ValidationGreen = YES** | 38.9 |
| C | HardeningValidate18 | Passed | 16.1 |
| C | Backup prenoreturn + RestoreVerify | `bab28615…`, **restore-verified** | 8.1 + 6.6 |
| — | **Owner GO** | `AUTHORIZE_REAL_PAPER_V1_TO_V2_TRANSITION` | — |
| D | Transition controlled-paper-soak-1 | Transitioned; **no-return point crossed** | 12.5 |
| D | Transition controlled-paper-soak-2 | Transitioned | 16.3 |
| D | Transition controlled-paper-synthetic-1 | Transitioned | 14.3 |
| D | HardeningDeepVerify | Green | 12.5 |
| D | Backup posttransition + RestoreVerify | `3e844640…`, restore-verified | 4.9 + 9.5 |
| D | HardeningRestoreContinuation | Green on a disposable copy: 100 attempts, 0 unexpected; continuation checks on 3 accounts; copy dropped | 129.1 |
| D | HardeningSmoke | Historical fill redelivered on synthetic-1: duplicate ignored, sequence 192 → 193, no economic effect | 12.6 |
| D | HardeningDeepVerify | Green | 13.6 |
| D | AppStart -WriterEnabled | Schema-18 build; all endpoints 200 (anonymous 401, POST 405); paper and Production census unchanged; loopback peers only | 13.5 |
| D | Closing HardeningPreflight | See below | 9.3 |

The forward path took about 7.5 minutes of machine time, which is in line with the dress rehearsal estimate of 6.6 minutes.

## Transitions

| AccountId | TransitionId | V1 StateDigest (anchored) | Sequence |
|---|---|---|---|
| controlled-paper-soak-1 | `9fa79834a053a246…` | `b5f8cb3ba2f0d32c…` | 3146 |
| controlled-paper-soak-2 | `359f761ceef61ab4…` | `67357acf75d99940…` | 2959 |
| controlled-paper-synthetic-1 | `bbcfb24419122103…` | `76edb3a9f452c025…` | 192 → 193 (smoke) |

For each account, cash, positions, fees, realised P&L, open orders and reconciliation state were identical across the transition.

## Closing census
- Migrations: 18. Schema: `e11c89f0…`.
- Rows: 12,946, which is +9 since the start: 2 migration-history rows, 3 anchors, 3 transition snapshots and 1 smoke audit record.
- Risk: Healthy (469/469). Unmarked rows: 0. Reconciliation V2 summaries: 0. Writer sessions: 0.
- Production: 15 migrations, `322e9554…`, unchanged.

## Now
- **Recovery:** forward fix only. A Migration 18 rollback is refused because @2 data now exists. The last resort is an owner-approved restore of the `prenoreturn` backup.
- **Follow-up (PAPER-HARDENING-ROLLOUT-CLOSE):** reconcile the deployed state with three files and the script. The two "created-not-deployed" manifests (`paper-hardening-1a-manifest.json` and `paper-hardening-1b-manifest.json`) and `paper-rollout-1.json` (which still says schema 16) need updating. The script's `Get-Manifest17`/`Get-Manifest18` checks and their rule tests have to change with them. Until then, those checks still expect "not applied", so a re-run of the Apply steps would stop at the manifest check.
- **Unchanged:** synthetic only; real-security Paper and Live stay disabled.
