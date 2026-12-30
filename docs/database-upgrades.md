# Server database upgrades

The panel keeps its state in the existing SQLite database. The default file is
`/var/lib/amneziageo-server/server.db`. Standalone federation services use the same schema for their
own exchange files. Each file has an independent history. A product version change alone requires no
migration.

## Compatibility

The baseline is `20261230090000_ManualAssignments`. It covers 138 migration IDs, including
`20261219130000_LinkedUpdatesOnly` from release 2.2.2.2. The panel and the CLI ship with
`AmneziaGeo.Server.Legacy`. The library contains the historical EF Core migrations. Keep it with the
matching build.

| Detected database | Action |
| --- | --- |
| Empty database | Apply the single initial migration, then any later migrations. Seed the installation defaults. |
| Recognized prefix of the historical IDs | Save a private SQLite snapshot next to the file, apply the remaining historical steps and continue with current migrations. |
| Complete baseline | Run only outstanding newer migrations. |
| Current schema | Skip schema changes. The panel still checks built-in roles and required settings. |
| Unknown or inconsistent history, or newer schema | Stop. Keep the database and keys. Use the appropriate release or a verified backup. |

The released history includes `20261126083234_AutomaticInterfaceIpv6`. Earlier development builds
omitted this migration. An existing address stays in `Configs.Ipv6AutoAddress`. A development database
missing both the migration and its column receives that step once. A disagreement between the
record and the column stops the upgrade.

A fresh database keeps the historical migration IDs as compatibility records. The baseline uses
the last historical ID. Older tools can see which schema is present without replaying the old SQL.
The previous version of the application may still require a matching older database.

When startup rejects an incompatible database, the panel exits with status `1` before starting its
services. CLI commands that open the live database, such as `amneziageo-server role list`, also exit
with status `1` and explain the refusal on standard error. Keep the database and keys together.
Check which release last used the file, then use a matching server release or restore a verified
backup. Leave the migration history intact.

The standalone Configs and Subscriptions services keep link state in `federation/exchange.db`
under their own data directories. If that file has an incompatible schema or unsafe permissions,
the service exits with status `1` before listening. The `federation list` command reports the same
failure on standard error. On Linux, check the service account and use mode `0700` for the
`federation` directory and `0600` for the file. For a schema mismatch, keep the full directory
and keys together and use the matching service release or restore a verified backup.
Keep [local publications and federation data](configurations.md#replicate-with-linked-servers)
in their separate stores.

## Restoring a backup

1. Preserve the input archive and the existing server data directory, including its keys. Use the
   [documented backup operation](install.md) for a running server. A standalone copy of a live SQLite
   file may omit uncheckpointed changes.
2. Use the panel or the server menu. A local backup needs its original keys. For a transfer to a
   different host, export a password-protected portable backup from the original installation.
3. The restore path checks the incoming file and upgrades a temporary copy before replacement.
   It verifies integrity, foreign keys, certificates and access to protected values. A staged restore
   is checked again at startup. The read-only CLI check alone does not run an upgrade.
4. After the restart, verify accounts, AWG and Xray settings, assignments, profiles, usage counters,
   routes and linked servers. Keep the previous database until that check succeeds.

Portable backups now include the protected links issued for individual devices. An older development
build could include a device link in the database but omit its transferable secret from the archive.
If the archive contains such links, update the source server with its original keys and export a
new portable copy before moving hosts. Backups from versions before device links need no re-export.

If an upgrade stops, preserve the pre-upgrade `backup-*.db` and the matching keys. Correct the
reported problem before retrying. If a previous process left a migration lock or the history cannot
be recognized, stop writers and restore a verified pre-upgrade copy through the menu. Keep the
original archive unchanged. Do not edit the history or delete tables to force a retry. A rollback of
the entire release restores the database belonging to that release.

## Adding changes

Keep the baseline in `AmneziaGeo.Server.Dal/Schema` and the historical library fixed. Add future
EF Core migrations to `AmneziaGeo.Server.Dal/Migrations` after the baseline and update the
model snapshot. Both entry paths converge at the same migration ID. Keep changes to existing rows
in the migration that introduces the corresponding feature. Place application initialization in the
normal startup code. Include a test with an archive from before the change.

`DatabaseStructure.Reference` builds an in-memory reference from the current EF Core migrations.
`DatabaseStructure.Validate` checks the database against that reference. Before dropping or renaming
an object, verify that the upgrade and restore checks apply the reference for the intended schema.
Test both a restored copy and a fresh installation.

`DatabaseSchemaTests` compares the initial SQL with a complete historical run, including indexes,
triggers, constraints, route seeds and migration IDs. The historical comparison completes the one-time
transfer of rule sources. `RuleSourcesLeft` is temporary. It must not be required in a valid backup.
The tests also exercise upgrades from previous histories and repeat startup. Run the restore tests,
the historical data tests and the normal build whenever the schema changes.

## Transition plan

Keep the library in the 2.3 and 2.4 release series. Review distribution no earlier than 2.5. Removing
it requires a separate decision, successful upgrade and recovery tests, published instructions and
a working conversion path for users who skipped both series. Until then, use the bundled library.
After separate distribution is approved, upgrade a copy with the compatible converter or the last
transition release, verify it, and restore the upgraded copy on the target version.
