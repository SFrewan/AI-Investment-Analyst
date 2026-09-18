# DOM-5B — Production backfill runbook

Backup, restore and rollback for the CorporateActions schema plus the identity and 68-action backfill.

Written by DOM-5A, which rehearsed every step on a disposable clone of production and wrote nothing to
production itself. The numbers and digests below are not aspirations: each was measured on that clone
and reproduced on a second, independent one. The sealed values live in
`declarations/production-deployment-dom5b.json`; this document says how to use them.

**Nothing here is executed by DOM-5A.** Production must not be changed by the stage that writes the
runbook.

---

## A. The backup taken immediately before the migration

A **full physical or logical snapshot of `ai_investment`**, taken after the last write to it and before
`dotnet ef database update` runs. Nothing smaller is sufficient, and the reason is specific: the
deployment writes into four tables and creates a fifth, and two of those four are referenced by
foreign keys from tables the deployment does not touch. A table-level dump of only what is written
cannot be restored independently of the rest.

```
pg_dump --format=custom --no-owner --no-privileges \
        --file=<backup-dir>/ai_investment-pre-dom5b.dump \
        --dbname="<production connection>"
```

Record alongside it, in the deployment log rather than in the dump:

- the wall-clock instant the dump completed;
- `SELECT count(*) FROM "__EFMigrationsHistory"` — must be **13**;
- the production census digest — must be `ab915267a8dce11a83c026ad4a62bce43e6cd6b797515245434da61c45973637`;
- the schema fingerprint — must be `64e64999960ae176f82380a56ce600058223255da72df8684f9cdcdbcae712ac`;
- the Gate 6 result digest — must be `71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711`.

If any of those five differs from the sealed pre-state, **stop before the backup is even relevant**:
production is not in the state this deployment was designed against.

## B. Verifying the backup, before trusting it

A dump that has never been restored is a file, not a backup. Verify it by restoring it and comparing,
not by checking that it exists.

```
createdb ai_investment_restorecheck_tests
pg_restore --no-owner --no-privileges --dbname=ai_investment_restorecheck_tests \
           <backup-dir>/ai_investment-pre-dom5b.dump
```

Then require, on the restored copy:

- the schema fingerprint equals the production pre-state fingerprint;
- the row census equals production's, table for table;
- the census digest equals `ab915267…`.

The restore target's name ends in `_tests`, which is what
`PostgresFixture.RequiredDatabaseSuffix` and `Gate6ShadowTarget` already demand of any disposable
database, and it is not in `DesignTimeTargetPolicy.ProtectedDatabases`. Drop it once the comparison
passes.

**Do not proceed without this step.** The rollback path in **D** is a restore; a restore that has not
been proven to work is not a rollback plan.

**This procedure has been run, on a clone rather than on production.** DOM-5A dumped a 521 MB
production-shaped clone in 14.8 seconds (47,251,217 bytes, custom format), restored it into a fresh
`_tests` database in 31.9 seconds, and compared: the restored copy reproduced the source's portable
schema fingerprint over all 552 lines with **zero** differing lines, the same row census, and the same
CorporateAction content digest across all 68 rows. So the comparison above is known to be executable
and known to pass on a faithful restore.

What that does **not** establish is anything about production's own dump. Taking one was outside
DOM-5A's authorisation, and the timings on a clone are not a promise about a live database under load.
DOM-5B performs its own backup and its own verify-by-restore, and the numbers above are an expectation
to sanity-check against, not a result to reuse.

## C. Schema rollback, when nothing has been written yet

If `dotnet ef database update` fails, or its delta touches anything other than `corporate_actions`,
and **no identity row has been written**:

```
dotnet ef database update 20260911153604_G2SecurityIdentifierPersistence \
    --project src/AI.Investment.Infrastructure --startup-project src/AI.Investment.Api
```

The migration's `Down` drops `corporate_actions` and nothing else, which returns the schema to 13
migrations and 32 tables. Confirm the schema fingerprint is `64e64999…` again.

This window is narrow and closes the moment the identity backfill starts. After that, **D**.

## D. Deployment rollback: restore to known good

**The authoritative rollback is a restore, not a reversal**, and the reason is architectural rather
than operational. `corporate_actions` is append-only by construction - `CorporateAction` has no
mutator, no settable property and no status field - and `companies`, `securities` and
`security_identifiers` are the evidence-backed identity the whole corporate-action chain hangs from.
Deleting those rows to undo a deployment would rewrite immutable history in place and leave the
database asserting that the deployment never happened.

```
-- 1. stop every writer.
-- 2. rename rather than drop, so the failed state can still be examined:
ALTER DATABASE ai_investment RENAME TO ai_investment_failed_dom5b;
CREATE DATABASE ai_investment;
pg_restore --no-owner --no-privileges --dbname=ai_investment \
           <backup-dir>/ai_investment-pre-dom5b.dump
```

Renaming rather than dropping matters: a deployment that failed for a reason nobody understands yet is
evidence, and dropping it destroys the only copy of what went wrong.

**Do not** attempt `DELETE FROM corporate_actions` plus `DELETE FROM security_identifiers` and so on.
It would appear to work, it would leave the migration applied and the table present, and it would
silently violate the append-only invariant that every downstream rule assumes.

## E. Restoring or reconciling the new rows

After a restore, production holds none of the deployment's rows and the corporate-actions table does
not exist. There is nothing to reconcile, which is the point of preferring restore: the reference data
and the 68 actions are **fully derivable** from tracked evidence, so re-running the deployment
reproduces them exactly.

That is a measured claim, not an assumption. Two independent rehearsals of the identity and action
backfill produced identical content digests:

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
touch, and the correct response is **D** followed by an investigation - not a second attempt.

## G. Post-deployment checks, before declaring success

All of these, in order, and all on production:

1. Migration count **14**; last migration `20260916194446_DOM1CorporateActions`.
2. Table count **33**; `corporate_actions` present with all six indexes, including the unique
   `ux_corporate_actions_fingerprint`.
3. Schema fingerprint `92b5570b6c991b304ca19a63c3d3813c4bd9d7ecf29136ab43f436c959558269`.
4. Companies **55**, securities **55**, security_identifiers **94**, corporate_actions **68**.
5. Venues, listings, listing_events, universes, universe_memberships, determinations all **0**.
6. The three content digests in **E** all match.
7. **No dangling action**: `select count(*) from corporate_actions ca where not exists (select 1 from
   securities s where s.id = ca.security_id)` returns **0**. Nothing in the database enforces this -
   `corporate_actions` declares no foreign key - so it has to be asked.
8. Gate 6 read-only still returns the four values in **F**.
9. A second identity materialisation pass creates nothing; a second landing run reports **68
   duplicates** and moves no count.

Check 7 is the one that would otherwise be missed, and it is the one that would matter most: 68 rows
pointing at securities that do not exist would look perfectly healthy to the database and would break
every consumer.

## H. Conditions that require immediate abort and restore

Any one of these, without further diagnosis first:

- Gate 6's result digest differs at any check.
- Any `corporate_actions.security_id` is dangling after the backfill.
- A row appears in `venues`, `listings`, `listing_events`, `universes`, `universe_memberships` or
  `determinations`.
- The landed count is anything other than 68, or a second run accepts rather than duplicates.
- Any of the three content digests differs from the sealed value.
- The migration's schema delta touches a table other than `corporate_actions`.
- A bound input declaration's file digest differs from the sealed manifest.

Abort means **D**, then read the renamed failed database. It does not mean adjusting the manifest until
the deployment passes.
