# DOM-5B — Production restore runbook

How to verify the production backup, and how to put production back from it if a deployment has to be
undone.

This is about **one specific file**, not about backups in general. DOM-5A wrote a rollback plan whose
first step was "restore from the backup" and then could not take one; DOM-5B built the guarded path,
took the backup, and restored it. Every number below was measured on that restore, not estimated.

**Nothing here has been executed against production.** The backup was read from production; the restore
was performed into a disposable database and that database was dropped afterwards. Section **E** - the
only step that writes to production - has never been run and must not be run except to recover from a
failed deployment.

---

## The backup this runbook is about

| | |
| --- | --- |
| file | `ai_investment-backup-20260918T142412Z.dump` |
| directory | the operator's `AIINV_PRODUCTION_BACKUP_DIR` (outside the repository; not in version control) |
| database | `ai_investment` |
| format | `pg_dump` custom |
| size | **47,181,087** bytes |
| SHA-256 | `89603c253f1d6083518187245b0910cdfd2650ea098013beb87257830d441565` |
| taken | 2026-09-18T14:24:13Z, completed 14:24:29Z (16.5 s) |
| pg_dump | PostgreSQL 16.15 |
| server | PostgreSQL 16.15 |
| session | `default_transaction_read_only=on` |
| sidecar | `ai_investment-backup-20260918T142412Z.dump.metadata.json` |

The sidecar carries all of the above and no credential, no host and no connection string. It is the
thing to compare against; the file name alone proves nothing.

## A. Prerequisites

- PostgreSQL 16 client tools - `pg_dump`, `pg_restore`, `psql` - on the path or at a known location.
  The restore should use a client **at least** as new as the server the dump came from.
- Read access to the backup directory. It is deliberately outside `bin/`, `obj/`, `artifacts/`,
  `temp/`, `tmp/` and `.git/`, because a backup a build can delete is not a backup.
- The production credential, supplied through the environment. Never on a command line, where it would
  appear in a process listing.
- A **Release** build of the repository, if a new backup is to be taken:
  `scripts\backup-production.ps1` loads `ProductionBackupPolicy` out of the built assembly so the
  script and its tests cannot disagree about what is allowed.

## B. Verifying the backup, before trusting it

**A dump that has never been restored is a file, not a backup.** Three checks, in order, and none of
them is optional.

### B1. Identity and digest

```
# The recorded values
cat <backup-dir>/ai_investment-backup-20260918T142412Z.dump.metadata.json

# The actual ones
sha256sum <backup-dir>/ai_investment-backup-20260918T142412Z.dump
stat -c %s <backup-dir>/ai_investment-backup-20260918T142412Z.dump
```

Require **both**: `89603c253f1d6083518187245b0910cdfd2650ea098013beb87257830d441565` and `47181087`.

Use a hashing tool that is **not** the one that wrote the sidecar. DOM-5B wrote the digest with
PowerShell's `Get-FileHash` and verified it with `sha256sum`; agreement between two implementations
rules out a whole class of quiet failure that re-running the same tool cannot.

If the digest differs, **stop**. Do not restore it, do not repair it, and do not take a fresh backup
over it - the existing file is evidence of something and overwriting it destroys that.

### B2. Restore into a disposable database

Never into production, and never over anything.

```
createdb ai_investment_restorecheck_tests
pg_restore --no-owner --no-privileges --dbname=ai_investment_restorecheck_tests \
           <backup-dir>/ai_investment-backup-20260918T142412Z.dump
```

The name ends in `_tests`, which is what `PostgresFixture.RequiredDatabaseSuffix` and
`Gate6ShadowTarget` demand of any disposable database, and it is not in
`DesignTimeTargetPolicy.ProtectedDatabases`. Require `pg_restore` exit **0**.

Measured: **41.5 seconds**, exit 0.

### B3. Compare the restored copy against production

Four comparisons. All four passed when DOM-5B ran them, and the expected values are below.

| check | expected |
| --- | --- |
| migrations / last | **13** / `20260911153604_G2SecurityIdentifierPersistence` |
| base tables | **32**, `corporate_actions` **absent** |
| portable schema fingerprint | `64e64999960ae176f82380a56ce600058223255da72df8684f9cdcdbcae712ac` over **524** lines |
| per-table row census | identical across all 32 tables; digest `90394753061d5922908a88f71d2d8365c4756289564973e57a26b4b7ef4bd9af` |
| observations | **1,081,212** |
| companies / securities / identifiers / listings | **0 / 0 / 0 / 0** |

The schema fingerprint excludes system-generated NOT NULL check constraints, whose names embed the
table OID and therefore differ between a database and its own faithful copy. The rule is written out in
full in `declarations/production-deployment-dom5b.json`.

DOM-5B's restore produced the fingerprint with **zero differing lines**, and the row census matched
table for table.

### B4. Gate 6, on the restored copy

The strongest check available, because it exercises the data rather than counting it.

```
AIINV_GATE6_FAULT2_EVALUATION=1 \
Database__ConnectionString="<connection naming ai_investment_restorecheck_tests>;Options=-c default_transaction_read_only=on" \
dotnet test tests/AI.Investment.Api.Tests --filter GateSixFaultTwoStoreEvaluationTests
```

| | |
| --- | --- |
| fault members / events / Fault[2] | **108 / 109 / 102** |
| inputs digest | `e014674e343a65fd0cb5f559dcef96b21b7b82b161485074e73a76827319d62f` |
| result digest | `71073b63927d90bd94e993a9934fbea6ccedf36fcf1e81edbc2e356c5f7d2711` |

Measured on the restored copy: all three exactly as above. A restore that reproduces Gate 6's canonical
result has reproduced the observation store down to the values the rule reads.

**One thing this cannot check.** The canonical census digest
`ab915267a8dce11a83c026ad4a62bce43e6cd6b797515245434da61c45973637` is produced by
`tools/replay-six --census`, which refuses any target other than production or a generated rehearsal
database. That refusal is correct and was not weakened; the per-table census in **B3** is used instead,
computed identically on both databases and compared line for line.

### B5. Drop it

```
dropdb ai_investment_restorecheck_tests
```

Leaving a full copy of production lying around under a name nobody is tracking is its own risk.

## C. Preventing a restore into the wrong database

The restore command names its target explicitly and there is no guard in front of `pg_restore`, so this
is the step where care has to come from procedure rather than from code.

- **Never** pass `--dbname=ai_investment` except under **E**, and never with `--clean` or
  `--create`: either would drop objects in whatever database it reached.
- Name a target ending in `_tests` for every verification restore. Every disposable-target guard in this
  repository uses that suffix, so a name without it should feel wrong.
- Check the target's identity before restoring, not after:
  `psql --dbname=<target> -c "select current_database()"`.
- Restore into an **empty** database. `pg_restore` into a populated one produces a mixture, and a
  mixture that half-succeeded is harder to reason about than a clean failure.

## D. Stopping writers before a production restore

Only for **E**. Production must be quiet before it is replaced, or the restored copy will be missing
whatever was written while it was being replaced.

1. Stop the API host and any scheduled ingestion.
2. Confirm nothing is connected:
   `select count(*) from pg_stat_activity where datname = 'ai_investment' and pid <> pg_backend_pid()`
   must return **0**.
3. If a session will not close, find out what it is before terminating it. A connection nobody expected
   is information.

## E. Restoring production, if a deployment must be undone

**Rename, never drop.** A deployment that failed for a reason nobody understands yet is evidence, and
dropping the database destroys the only copy of what went wrong.

```
-- 1. D first: every writer stopped and confirmed.
-- 2. Move the failed database aside, intact:
ALTER DATABASE ai_investment RENAME TO ai_investment_failed_<yyyymmddThhmmssZ>;
CREATE DATABASE ai_investment;

-- 3. Restore the verified backup into it:
pg_restore --no-owner --no-privileges --dbname=ai_investment \
           <backup-dir>/ai_investment-backup-20260918T142412Z.dump
```

Then re-run **B3** and **B4** against `ai_investment` itself. Production is restored when its schema
fingerprint is `64e64999…`, its census digest is `90394753…`, its canonical census digest is
`ab915267…` and Gate 6 returns `71073b63…`.

**Do not** attempt to undo a deployment with `DELETE FROM corporate_actions` and a few companion
statements. It would appear to work, it would leave the migration applied and the table present, and it
would violate the append-only invariant every downstream rule assumes - `corporate_actions` has no
mutator, no settable property and no status field precisely because nothing is supposed to be able to
do that. Since DOM-5B the database would also refuse half of it: deleting a `securities` row that any
action names now fails with `23503` on
`FK_corporate_actions_securities_security_id`.

Keep the renamed database until the failure is understood. Drop it deliberately, as its own decision,
and record that you did.

## F. Abort conditions

Any one of these stops the restore; none of them is a reason to adjust the runbook until it passes.

- The backup's SHA-256 or size differs from the sidecar.
- `pg_restore` exits non-zero, or reports errors it continued past.
- The restored schema fingerprint is not `64e64999…` over 524 lines.
- The restored per-table census differs from production's in any table.
- Observations is not 1,081,212.
- `corporate_actions` is present in a copy of the pre-deployment backup.
- Gate 6's result digest on the restored copy is not `71073b63…`.
- The restore target is, or might be, `ai_investment` outside of **E**.

## G. Taking a fresh backup

```
scripts\backup-production.cmd
```

It sets nothing. Supply, deliberately:

| variable | meaning |
| --- | --- |
| `AIINV_PRODUCTION_BACKUP_DB` | the target, explicitly. There is no fallback. |
| `AIINV_ALLOW_PRODUCTION_BACKUP` | the exact token `I-UNDERSTAND-THIS-READS-AND-COPIES-THE-EVIDENCE-DATABASE` |
| `AIINV_PRODUCTION_BACKUP_DIR` | an absolute directory outside `bin/ obj/ artifacts/ temp/ tmp/ .git/` |

The token is deliberately **not** the migration acknowledgement. Somebody taking a backup must not find
that they are also holding the token that opens the evidence database to schema changes.

The file name is derived from the instant, in UTC, and an existing file is never overwritten - exit
code **8** if one is there already. Whatever is on disk may be the only copy of a state nobody can
reproduce.

Every refusal exits with a stable code: 3 no target, 4 no acknowledgement, 5 the target does not name
one database, 6 not a database this path backs up, 7 an unsuitable destination, 8 would overwrite.

**Then verify it by restoring it.** A fresh backup is not a backup until **B** has been done to it.
