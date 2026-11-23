# ADR 0002 — Paper account bounded durable history (PAPER-HARDENING-1B)

- **Status:** Accepted design (PAPER-HARDENING-1B-DESIGN). **Implemented** by PAPER-HARDENING-1B-IMPLEMENTATION: migration 18 `20261123152034_PaperHardening1B` is CREATED_NOT_DEPLOYED (applied to disposable copies only). The implementation's amendments to this text - canonical binary payload, record-hash domain, policy 3 narrower than §12, nullable @1 digests for @2-native accounts, session-level transition lock, snapshot-before-anchor order, @2 internal state digest in V2 reconciliation records, canonical decimal rendering - are listed with their reasons in `declarations/deployment/paper-hardening-1b-implementation.json`. The design text below is the approved design as it was.
- **Parent:** PAPER-HARDENING-1A `10454efb3596b6d4721ac016825576b2813c7d36` (migration 17 created, not deployed).
- **Declaration:** `declarations/deployment/paper-hardening-1b-design.json`.
- **Evidence:** `artifacts/verify/paper-hardening-1b-design.md`. The prototype and benchmark are `tests/AI.Investment.Integration.Tests/Paper/Design/` (test-only, non-shipping).

## 1. Problem
`PaperAccount` folds every ledger entry, position event, order, fill and audit record on each load:
- `StateDigest()` / `AuditDigest()` are one-shot SHA-256 values over the whole history (`paper-account-state@1` / `-audit@1`);
- `EfPaperAccountStore.MaxRehydrationSequence = 20,000` therefore caps an account's lifetime.

The goal: account lifetime unbounded, active replay bounded, every guarantee kept, no economic row rewritten, @1 evidence preserved.

## 2. Three layers
| Layer | What | Authority |
|---|---|---|
| **A. Authoritative history** | `paper_orders` (intent fields), `paper_order_transitions`, `paper_fills`, `ledger_entries` / `position_events` (paper-marked), `paper_audit_entries`, `paper_reconciliations` + `paper_reconciliation_items`, `risk_assessments` (read model, digest-bound by the audit) | The source of truth. Append-only (1A trigger and context guards). |
| **B. Running account state** | The minimum derived state that continues execution (§3) | Derived; reproducible from A |
| **C. Snapshot** | B at a sequence, plus commitments to A's prefix (§10) | Acceleration only; never trusted without validation, never the source of truth |

## 3. Running account state (exact contents)
| Field | Why |
|---|---|
| AccountId, Currency | identity |
| ExecutionState, ReconciliationRequired | admission gates (Killed, NoNewPositions, CloseOnly, reconciliation block) |
| Sequence, LedgerEntryCount | the tail cursors (sequence for audit, transitions and positions; ordinal for the ledger) |
| Ledger balances per (account name, kind) | Cash, PositionsAtCost, Fees, realised gains and losses. `CapitalLedger.Balance` is an additive fold of `EffectOn`. |
| Positions per SecurityId: instrument label, Quantity, CostBasis, RealisedPnL, currency | exactly the state of `Position` (Acquire/Dispose fold under `accounting-precision@1`). 1B adds `Position.Restore`; the private constructor takes exactly these. |
| PositionOrderBoundary = last folded (OccurredAtUtc, Sequence, VenueReference) | `PositionCalculator` orders time-first (§9.3) |
| Active orders, full (intent, reservation price, transitions, fills) | every order NOT settled: Created … PolicyAccepted, Submitted, PartiallyFilled, Ambiguous, ReconciliationRequired, Unknown. They need partial-fill, remaining-quantity, ambiguity, reconciliation and reservation behaviour. |
| Successful reconciliation watermark | 1A V2 relevance |
| Risk-view aggregates: today's (UTC) realised losses and gross fill notional, keyed by that day; last realised-loss time | `RiskSnapshot` without scanning the ledger. Reset when the day changes. Equity = Cash + PositionsAtCost from balances. |
| History head, ledger head, account commitment | the @2 chain resumes from here |
| AccountingPolicyVersion | `accounting-precision@1`; a snapshot with another version is unusable |

Not in the running state, and never in a snapshot:
- settled orders and their fills, the audit, and reconciliation history (all stay in A, looked up when needed, §4);
- risk assessments;
- the global kill switch — external current state, read at decision time;
- credentials, connection strings, machine paths, wall-clock creation metadata (kept outside the digest).

## 4. Historical lookup, idempotency, duplicate fills
The aggregate holds active orders only. A bounded, persisted lookup port (`IPaperHistoryLookup`, read-only) answers the rest from existing indexes:

| Question | Query | Index (exists) |
|---|---|---|
| Idempotency key already used? | `paper_orders WHERE account_id = @a AND idempotency_key = @k` | `ux_paper_orders_account_idempotency_key` |
| Order by id (statement names it) | `paper_orders WHERE order_intent_id = @id AND account_id = @a` | PK |
| Fill already applied? | `paper_fills WHERE fill_id = @f` | PK |
| Orders changed after the watermark or snapshot | `paper_orders WHERE account_id = @a AND last_transition_sequence > @s` | **new in 18** (§12) |

**Idempotency semantics, unchanged:**
- Same key and same fingerprint → the order already placed (NoChange). The fingerprint is rebuilt from the stored intent columns through `OrderIntent.Create`, so the derived id must equal the stored one.
- Same key with different semantics → IdempotencyConflict, audited.
- Defence in depth: the unique index still refuses at save (IdempotencyConflict).

**Duplicate fill:** a FillId already in `paper_fills` → `FillDuplicateIgnored` audit and zero economic effect. Active orders' fills are also in memory. The fill PK refuses a second row.

**Reconciliation V2 relevant set:** active orders, plus orders with `last_transition_sequence > watermark`, plus orders the statement names (by id lookup). No semantic change to 1A's V2.

## 5. Digest @2 — canonical encoding
- **Primitives:**
  - Fields are length-prefixed: u32 big-endian byte length, then UTF-8 bytes.
  - Integers are i64 big-endian.
  - Decimals are invariant with no exponent and no trailing zeros (`0.############################`).
  - Times are UTC to the microsecond, fixed width (`yyyy-MM-ddTHH:mm:ss.ffffffZ`).
  - Money is currency code plus decimal. Enums use their name. Optionals carry a presence flag.
  - No culture, no machine data, no creation wall-clock.
- **One owner per sequence:** verified on every real account (soak-1 3146/3146, soak-2 2959/2959, synthetic-1 192/192; no duplicates, no gaps). Each sequence 1..N is owned by exactly one record: an audit entry (type 1), an order transition (type 2) or a position event (type 3).
- **Attachments:** unsequenced records are embedded in the owner that names them. There is therefore exactly one record per sequence; nothing is double-counted and no sub-ordering depends on the database.
  - order intent → its `IntentAdmitted` entry (subject = OrderIntentId);
  - fill row → its `FillApplied` entry (subject = FillId);
  - reconciliation record (V1 items, or V2 summary plus exceptions, in ordinal order) → its `Reconciled` entry (same sequence).
- **Ledger:** entries carry no sequence, so they form their own chain over `paper_ordinal` 0..L-1.
- **Risk:** risk rows are a read model. The `RiskAssessed` entry already binds the assessment digest.
- **Record schema tags** (`audit@1`, `transition@1`, `position@1`, `intent@1`, `fill@1`, `reconciliation@1|2`, `ledger@1`) version each encoding.

## 6. Digest @2 — chains and domain separation
```
H0          = SHA-256( "AIINV:PAPER:HISTORY:V2:GENESIS" | accountId )
Hn          = SHA-256( "AIINV:PAPER:HISTORY:V2:LINK" | H(n-1) | n | SHA-256(record_n) )      (n = 1..N, no gap)
L0          = SHA-256( "AIINV:PAPER:LEDGER:V2:GENESIS"  | accountId )
L(k+1)      = SHA-256( "AIINV:PAPER:LEDGER:V2:LINK"  | L(k) | k | SHA-256(ledger_k) )
Commitment  = SHA-256( "AIINV:PAPER:ACCOUNT:V2" | HN | N | LL | L )                           paper-history-chain@2
StateDigest = SHA-256( "AIINV:PAPER:STATE:V2" | canonical running-state payload )              paper-account-state@2
Snapshot    = SHA-256( "AIINV:PAPER:SNAPSHOT:V1" | accountId | seq | schemaVersion | Commitment | policyVersion | SHA-256(payload) )
```
- Each head needs only the previous head, so resumption never loads the prefix.
- `paper-account-audit@2` is the history chain itself: the audit is inside it.
- @1 SHA-256 internal state is never continued.
- The domains differ, so no state, history or snapshot digest can be confused with another.
- Proven by the prototype: deterministic, invariant under a persistence round trip, resumable from every stored head.

## 7. @1 → @2 transition (operator-driven, once per account)
1. **Fence:** take the account's transition lock (§8) and require that no writer is running for it.
2. **Read** the full @1 history in sequence-cursor chunks (`WHERE sequence > @last ORDER BY sequence LIMIT 5000`; ledger by `paper_ordinal`). Never OFFSET; never one list for the whole account.
3. **Verify @1:** rehydrate-equivalent checks reproduce the stored `state_digest` and `audit_digest` (`paper-account-state@1` / `-audit@1`), and V1/V2 reconciliation cross-checks pass.
4. **Compute** the @2 chain heads, the running state, StateDigest@2 and the first snapshot.
5. **One transaction:** insert the `paper_account_digest_transitions` anchor (§11) and the first snapshot (`kind = Transition`); set the header's `digest_version = 2` with an optimistic `WHERE sequence = @verified AND digest_version = 1`.
6. **Reload** through the @2 path. The economic state (every balance and position, active orders, watermark) must equal the verified @1 state; on any difference, roll back.
7. **Preserve @1:** the anchor keeps the final @1 digests forever. The header's `state_digest` / `audit_digest` columns are not overwritten; after the transition they are frozen at the anchor.

No economic row is rewritten. The transition is deterministic: the same verified history always gives the same anchor and snapshot.

## 8. Transition concurrency, crash safety, idempotency
- **Concurrency:** `pg_advisory_xact_lock(hashtextextended('paper-account:' || account_id, 0))` is taken by the transition and by every 1B writer save. The header's optimistic `sequence` / `digest_version` check makes any concurrent save fail closed. There is no reliance on "nobody is writing".
- **Crash before the transaction:** nothing changes.
- **Crash mid-transaction:** rollback.
- **Crash after commit, before acknowledgement:** the anchor exists exactly once (PK `account_id`).
- **Identity:** `transition_id = SHA-256("AIINV:PAPER:TRANSITION:V1" | accountId | TransitionSequence | V1StateDigest | V1AuditDigest | V2Commitment)`.
  - A retry that recomputes the same identity sees `PaperDigestTransitionAlreadyApplied` (NoChange).
  - A different identity for the same account is refused: `PaperDigestTransitionConflict`.

## 9. Integrity levels and the tamper model
- **Runtime validation (bounded, every load):**
  - snapshot schema version, account and sequence;
  - snapshot digest over its payload and commitment;
  - the stored chain heads in the payload equal the anchor and earlier snapshots' lineage;
  - **the tail must be contiguous** (sequence S+1..N with no gap, ledger ordinals contiguous);
  - the tail extends the heads; the resulting commitment and StateDigest@2 must equal the header's `digest_v2_commitment` / `state_digest_v2`;
  - V2 reconciliation records in the tail cross-check against their audit entries (1A).
- **Deep verification (operator, chunked, read-only):** `paper-history-verify` recomputes both chains from genesis and checks:
  - the anchor (and, for an @1 prefix, the @1 digests at the transition);
  - every retained snapshot's commitment;
  - the current head;
  - optionally the running state.
- **What this detects:** accidental or partial corruption; any edit, insert, delete or reorder of a history row (deep check); any edit of a snapshot or of the tail (runtime check); and their inconsistency with the anchor.
- **What it does not:** an actor who can rewrite history, snapshots, digests and anchor together — for example a database superuser — can produce a self-consistent forgery. The chain is no protection without an external seal. **Future hardening, not now:** periodically export the commitment to a write-once or signed store outside the paper cluster.
- **Position-order hazard.** `PositionCalculator` orders by (OccurredAtUtc, Sequence, VenueReference). A tail fill whose time sorts before the snapshot's boundary would be interleaved into the prefix by a full replay. Resuming must refuse it: `PaperSnapshotPositionOrderViolated` (prototype-proven), and the loader takes the fallback in §10.
  - Real data shows 0 position-time regressions against sequence on every account, so it does not arise today.
  - It is detected, never folded out of order.

## 10. Snapshots
- **Table `paper_account_snapshots`** (migration 18):
  - PK `(account_id, snapshot_sequence)`;
  - columns: `snapshot_schema_version` (1), `accounting_policy_version`, `history_chain_version` (`paper-history-chain@2`), `ledger_entry_count`, `history_head`, `ledger_head`, `commitment`, `state_digest` (@2), `snapshot_digest`, `payload` (**bytea**), `kind` (Transition | Threshold | Rebuild), `created_at_utc` (metadata, outside the digest);
  - checks: version, `snapshot_sequence > 0`, digest lengths.
- **Why bytea, not JSONB:** the digest is over the application's canonical bytes. JSONB normalizes key order, numbers and whitespace, so it would not return the bytes that were hashed.
- **Canonical payload:**
  - hand-built JSON with a fixed field order and version field `v = 1`;
  - balances are an ordinal-sorted list of [account, amount] pairs (no dictionary order);
  - decimals as invariant strings (no floating point), UTC microsecond times, explicit `null`, enum names.
  - It is built in code, never by a general serializer whose output could drift.
- **Load:**
  1. take the newest snapshot;
  2. validate version, account, digest, lineage and position-order boundary;
  3. read the tail by cursor (audit, transitions, positions with `sequence > S`; ledger with `paper_ordinal >= L`; tail fills by `FillApplied` subjects; orders active or changed after S; V2 records after S);
  4. fold and extend;
  5. verify against the header.
- **Corruption handling:**

  | Case | Behaviour |
  |---|---|
  | wrong digest, wrong account, wrong sequence, unsupported version, malformed payload, lineage not matching an older snapshot or the anchor | `PaperSnapshotValidationFailed` for that row; try the next older snapshot |
  | position-order violation | try an older snapshot whose boundary precedes the tail |
  | tail gap or header mismatch | the account fails closed: `PaperAccountTailInconsistent`. History itself is suspect, so no fallback is trusted. |
  | no valid snapshot | `PaperSnapshotUnavailable`. The account is refused for writes and reads as UnderRebuild; the operator runs the rebuild. |

  No silent repair during ordinary execution.
- **Rebuild (operator):** chunked recomputation from genesis (or from the anchor's verified @1 prefix), verified against the header commitment, then writes a new `kind = Rebuild` snapshot. It never touches economic rows. Two rebuilds over the same history produce the same `snapshot_digest` (deterministic payload; `created_at_utc` is outside the digest).
- **Retention:** keep the newest 3 valid snapshots, plus the Transition snapshot permanently. Older Threshold or Rebuild snapshots may be pruned: they are non-authoritative. The anchor table is evidence and is never pruned; snapshot retention and evidence retention are separate rules.
- **Threshold:** a deterministic count of committed sequences. A snapshot is written in the same transaction as the save that first reaches or crosses `last_snapshot_sequence + T`. The chosen T and its evidence are in the declaration (benchmark §20 of the report).

## 11. Evidence preservation — `paper_account_digest_transitions`
- **Columns:** PK `account_id`, plus `transition_id` (unique), `transition_sequence`, `v1_state_digest`, `v1_audit_digest`, `v1_record_counts` (orders, transitions, fills, audit, ledger, positions, reconciliations), `v2_history_head`, `v2_ledger_head`, `v2_commitment`, `v2_state_digest`, `snapshot_digest`, `accounting_policy_version`, `transition_tool_version`, `transitioned_at_utc`, `operator_reference` (a ticket or reference, never personal data or credentials).
- **Append-only:** no UPDATE or DELETE grant; context guard.
- **It answers:** "what were the final verified @1 digests at the transition?" — forever.

## 12. Migration 18 (`PaperHardening1B`) — conceptual scope only
- **Tables:** `paper_account_snapshots` and `paper_account_digest_transitions`.
- **`paper_accounts` columns:**
  - `digest_version` (int, default 1 — existing rows stay @1);
  - `digest_v2_commitment`, `state_digest_v2`, `ledger_head`, `history_head` (nullable until transition);
  - `last_snapshot_sequence`.
  - The existing `state_digest` / `audit_digest` are untouched.
- **Indexes:**

  | Index | Serves | Selectivity / cost |
  |---|---|---|
  | `ix_paper_orders_account_last_transition (account_id, last_transition_sequence)` | orders changed after S or the watermark | the tail is a small fraction; one btree update per order progress |
  | partial `ix_paper_orders_account_active (account_id) WHERE state NOT IN ('Filled','Cancelled','Rejected','Expired','Resolved')` | active-order load | a few rows per account; maintained only on state change |
  | `ix_paper_orders_account_created (account_id, created_at_utc DESC, order_intent_id)` | dashboard latest 200 orders | LIMIT scan; one entry per order |
  | `ix_paper_fills_account_filled (account_id, filled_at_utc DESC, order_intent_id, fill_number DESC)` | dashboard latest 200 fills | LIMIT scan; one entry per fill |

  No existing index is duplicated: tail, audit, ledger, position, idempotency, fill and V2 lookups use the PKs and uniques from 16 and 17.
- **Rollback guard:** refused once any account has `digest_version = 2` or any anchor exists: `PaperHardening1BRollbackRefusedAfterV2Transition`. Forward fix only.
- **Policy 3 grants:** SELECT and INSERT on the two new tables; UPDATE on exactly the new header columns plus `digest_version`.
- **Data behaviour:** additive. It transitions no account. Excluded: the SecurityId foreign key, StrategyId, anything unrelated.

## 13. Mixed @1 / @2 and the write policy
- **Policy B:** under a 1B runtime, an account with `digest_version = 1` is **read-only** until the operator transitions it. Writes are refused with `PaperAccountRequiresDigestTransition`; reads go through the @1 full path within the existing 20,000 guard.
- **Rationale:** no @1 write can race the transition's full-history read; there is one write path; and the case is small — 3 accounts today.
- **New accounts** created by a 1B runtime are @2-native: a genesis chain and a Transition-less first snapshot at the first threshold.
- **Downgrade:** after any @2 write, a pre-1B binary cannot be used. It would compute @1 over a history whose header no longer advances @1 digests, and its rehydration would refuse (fail closed), but it must not be relied on. The migration rollback guard enforces this.

## 14. The 20,000 guard
- `MaxRehydrationSequence` becomes `MaxActiveTailRecords` (proposed 20,000), applied to the tail and active records loaded after a snapshot — never to lifetime.
- The @1 full path keeps the 20,000 cap until each account transitions.
- The old guard is amended in the same 1B change that ships the @2 load path and its >25,000 test, never before.

## 15. Dashboard bounded reads
A read source (`EfPaperOperationsReadSource`, Infrastructure) builds `PaperOperationsView` from persisted queries, without domain rehydration:
- header and snapshot-derived summary: cash, positions at cost, fees, realised (from the snapshot plus tail balances — the same fold as the account);
- positions from the snapshot plus tail;
- the latest 200 orders and fills (new indexes), with transitions for those orders only;
- the latest 200 audit entries (PK descending);
- V2 summaries, the latest record's exceptions, and the watermark;
- risk consistency (1A).

No commands. The Dashboard project still has no DbContext.

## 16. Implementation sequence (PAPER-HARDENING-1B-IMPLEMENTATION)
1. **Digest @2 primitives:** canonical encoder, record and ledger chains, commitment, StateDigest@2 (Domain, pure).
2. **Running state:** `Position.Restore`, balances, risk-day aggregates, the active-order set, `PaperAccount.Resume(snapshot, tail)`, `IPaperHistoryLookup` for settled orders and fills, and the domain rules that use it (idempotency, duplicate fill, V2 relevant set).
3. **Snapshot model:** payload, digest, validation, position-order boundary.
4. **Migration 18**, policy 3, rollback guard, manifest and reviewed scripts.
5. **Persistence:** snapshot and tail load, threshold snapshot write in the save transaction, advisory lock, header @2 columns, the @1 read-only refusal, `MaxActiveTailRecords`.
6. **Transition operator** (script step plus tool) and its anchor.
7. **Deep verifier** and **rebuild** tools (chunked, cursor-paged).
8. **Dashboard bounded read source.**
9. **Tests:** every proof case in the report §21; injections; corruption matrix; crash and transition matrix; the >25,000 disposable account; 17 → 18 rehearsal on a restored real backup with transition of the 3 accounts on the copy; the hardening soak at 18.
10. **Rollout stage** (separate): the decision on 17 and 18 (report §30).
