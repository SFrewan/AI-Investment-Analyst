# DOM-5C — Production backfill runbook

Backup, migrate, backfill and roll back: the CorporateActions schema, the referential-integrity
constraint, the identity prerequisites and the 68 corporate actions.

Written by DOM-5A and revised by DOM-5B, which rehearsed every step on disposable clones of production
and wrote nothing to production itself. The numbers and digests below are not aspirations: each was
measured on a clone and reproduced on a second, independent one. The sealed values live in
`declarations/production-deployment-dom5c.json`; this document says how to use them.

**What DOM-5B changed.** The deployment now applies **two** migrations rather than one, because
`corporate_actions.security_id` was given a foreign key to `securities.id`. The post-state migration
count and schema fingerprint move accordingly, and there is one more post-deployment check. The backup
step is no longer a plan: a guarded path exists, a real production backup was taken through it, and
that backup was restored and verified.

**Nothing here is executed by DOM-5A or DOM-5B.** Production must not be changed by the stages that
write the runbook.

---

## A. The backup taken immediately before the migration

**Take it through the guarded path**, not with a hand-typed `pg_dump`:

```
scripts\backup-production.cmd
```

It sets nothing. Supply, deliberately:

| variable | meaning |
| --- | --- |
| `AIINV_PRODUCTION_BACKUP_DB` | the target, explicitly. There is no fallback. |
| `AIINV_ALLOW_PRODUCTION_BACKUP` | the exact token `I-UNDERSTAND-THIS-READS-AND-COPIES-THE-EVIDENCE-DATABASE` |
| `AIINV_PRODUCTION_BACKUP_DIR` | an absolute directory outside `bin/ obj/ artifacts/ temp/ tmp/ .git/` |

The token is deliberately not the migration acknowledgement: somebody taking a backup must not find
that they are also holding the token that opens the evidence database to schema changes. The file name
is derived from the instant in UTC and an existing file is never overwritten. The script writes a
sidecar recording the SHA-256, the size, the `pg_dump` version and the server version, and it runs
inside a session pinned to `default_transaction_read_only=on`.

A **full** snapshot, and nothing smaller. The deployment writes into four tables and creates a fifth,
and three of those four are now referenced by foreign keys from tables the deployment does not touch. A
table-level dump of only what is written cannot be restored independently of the rest.

Record alongside it, in the deployment log rather than in the dump:

- the wall-clock instant the dump completed;
- `SELECT count(*) FROM "__EFMigrationsHistory"` — must be **13**;
- the canonical census digest — must be `ab915267a8dce11a83c026ad4a62bce43e6cd6b797515245434da61c45973637`;
- the schema fingerprint — must be `64e64999960ae176f82380a56ce600058223255da72df8684f9cdcdbcae712ac`;
- the Gate 6 result digest — must be `71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711`.

If any of those five differs from the sealed pre-state, **stop before the backup is even relevant**:
production is not in the state this deployment was designed against.

**The backup must be newer than the last production write.** DOM-5B's backup,
`ai_investment-backup-20260918T142412Z.dump`, is verified as of when it was taken and is evidence that
the path works — it is not DOM-5C's backup. Take a fresh one.

## B. Verifying the backup, before trusting it

A dump that has never been restored is a file, not a backup. The full procedure, with the exact
comparisons and their expected values, is **`docs/Runbooks/DOM-5B-PRODUCTION-RESTORE.md`, section B**.
In short: check the SHA-256 with a tool other than the one that wrote it, restore into a disposable
`_tests` database, and require the schema fingerprint, the per-table census, the observation count and
Gate 6's canonical result all to match production.

Measured on the real backup: `pg_restore` exit 0 in 41.5 s, fingerprint `64e64999…` with **zero**
differing lines, per-table census identical across all 32 tables, Gate 6 `71073b63…`.

**Do not proceed without this step.** The rollback path in **D** is a restore; a restore that has not
been proven to work is not a rollback plan.

## C. Schema rollback, when nothing has been written yet

If either migration fails, or a delta touches anything other than `corporate_actions`, and **no
identity row has been written**:

```
dotnet ef database update 20260911153604_G2SecurityIdentifierPersistence \
    --project src/AI.Investment.Infrastructure --startup-project src/AI.Investment.Api
```

This reverses both DOM-5B's constraint and DOM-1's table, in that order. `Down` drops the foreign key
and then `corporate_actions`, and nothing else, which returns the schema to 13 migrations and 32
tables. Confirm the schema fingerprint is `64e64999…` again.

This window is narrow and closes the moment the identity backfill starts. After that, **D**.

## D. Deployment rollback: restore to known good

**The authoritative rollback is a restore, not a reversal**, and the reason is architectural rather
than operational. `corporate_actions` is append-only by construction — `CorporateAction` has no
mutator, no settable property and no status field — and `companies`, `securities` and
`security_identifiers` are the evidence-backed identity the whole corporate-action chain hangs from.
Deleting those rows to undo a deployment would rewrite immutable history in place and leave the
database asserting that the deployment never happened.

The procedure is **`docs/Runbooks/DOM-5B-PRODUCTION-RESTORE.md`, sections D and E**: stop every writer,
rename the failed database rather than dropping it, create a fresh one, restore into it, then re-verify.

Renaming rather than dropping matters: a deployment that failed for a reason nobody understands yet is
evidence, and dropping it destroys the only copy of what went wrong.

**Do not** attempt `DELETE FROM corporate_actions` plus `DELETE FROM security_identifiers` and so on.
It would appear to work, it would leave the migrations applied and the table present, and it would
silently violate the append-only invariant that every downstream rule assumes. Since DOM-5B the
database refuses half of it outright: deleting a `securities` row that any action names fails with
`23503` on `FK_corporate_actions_securities_security_id`.

## E. Restoring or reconciling the new rows

After a restore, production holds none of the deployment's rows and the corporate-actions table does
not exist. There is nothing to reconcile, which is the point of preferring restore: the reference data
and the 68 actions are **fully derivable** from tracked evidence, so re-running the deployment
reproduces them exactly.

That is a measured claim, not an assumption. Four independent rehearsals — two in DOM-5A and two in
DOM-5B, the latter pair on clones carrying the foreign key — produced identical content digests:

| | digest |
| --- | --- |
| companies | `51747e059f9ee324a2a0a8378918e08295824f65205217465b673e3aa6df45cd` |
| identifiers | `3bb5ccb155fdc1cd301d96945a1e846f8ef71e6f81cb1671e45a8f7f8bed464f` |
| corporate actions | `d307015207104916eb582125a024c0c32ec68e744065c5156a16856c34f5303e` |

**One thing does not reproduce, and it matters here.** `SecurityId` is a surrogate assigned when
identity is materialised, and `CorporateAction.ComputeFingerprint` includes it, so the 68 deduplication
fingerprints differ between one deployment and the next. Measured directly: the same action produced
different fingerprints in two rehearsals. A redeployment after a restore is therefore *content*
identical and *not* row-identical, and any external system that recorded a fingerprint before the
rollback must be told to re-read rather than to match.

## F. Proving Gate 6 stayed legacy after a rollback

Gate 6 reads the splits the observation store holds. The deployment writes no observation, so its
result must be identical before the deployment, after it, and after any rollback. Re-run it read-only
and require all four values:

```
AIINV_GATE6_FAULT2_EVALUATION=1 \
Database__ConnectionString="<production>;Options=-c default_transaction_read_only=on" \
dotnet test tests/AI.Investment.Api.Tests --filter GateSixFaultTwoStoreEvaluationTests
```

| | |
| --- | --- |
| fault members / events / Fault[2] | 108 / 109 / 102 |
| inputs digest | `e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f` |
| result digest | `71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711` |

The connection carries `default_transaction_read_only=on`, so the check cannot itself write.

If the result digest moved, the deployment or the rollback touched something neither was authorised to
touch, and the correct response is **D** followed by an investigation — not a second attempt.

## G. Post-deployment checks, before declaring success

All of these, in order, and all on production:

1. Migration count **15**; last migration `20260918135130_DOM5BCorporateActionSecurityFk`.
2. Table count **33**; `corporate_actions` present with all six indexes, including the unique
   `ux_corporate_actions_fingerprint`.
3. `corporate_actions` carries **exactly one** foreign key —
   `FK_corporate_actions_securities_security_id`, to `securities.id`, delete rule **RESTRICT**. Neither
   `CASCADE` nor `SET NULL`: either would destroy or blank immutable evidence.
4. Schema fingerprint `3ce506ae786cc62fc4822ba15dc590a52254ad9b98044b15a8c43fc5c91047db` over **553**
   lines.
5. Companies **55**, securities **55**, security_identifiers **94**, corporate_actions **68**.
6. Venues, listings, listing_events, universes, universe_memberships, determinations all **0**.
7. The three content digests in **E** all match.
8. **No dangling action**: `select count(*) from corporate_actions ca where not exists (select 1 from
   securities s where s.id = ca.security_id)` returns **0**. Since DOM-5B the database would have
   refused to create one — ask anyway, because a constraint that is present and a constraint that is
   working are different claims.
9. Gate 6 read-only still returns the four values in **F**.
10. A second identity materialisation pass creates nothing; a second landing run reports **68
    duplicates** and moves no count.

Check 3 is the one this revision adds, and check 8 is the one that would otherwise have been missed
before it existed: 68 rows pointing at securities that do not exist would look perfectly healthy to a
database with no constraint, and would break every consumer.

## H. Conditions that require immediate abort and restore

Any one of these, without further diagnosis first:

- Gate 6's result digest differs at any check.
- Any `corporate_actions.security_id` is dangling after the backfill, or the foreign key is absent.
- A row appears in `venues`, `listings`, `listing_events`, `universes`, `universe_memberships` or
  `determinations`.
- The landed count is anything other than 68, or a second run accepts rather than duplicates.
- Any of the three content digests differs from the sealed value.
- A migration's schema delta touches a table other than `corporate_actions`.
- A bound input declaration's file digest differs from the sealed manifest.
- The verified backup cannot be located, or its SHA-256 no longer matches its sidecar.

Abort means **D**, then read the renamed failed database. It does not mean adjusting the manifest until
the deployment passes.
