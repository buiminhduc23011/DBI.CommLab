# Legacy data investigation

This is an investigation, not an upgrade procedure. Do not use real user data as a test fixture.

The CommTest source stores profile arrays under the `plc-test-studio.profiles.v1` and `plc-test-studio.profiles.v2` Chromium localStorage keys. The existing loader prefers v2 when its normalized profile list is nonempty, otherwise v1. It normalizes profile, table and register identifiers on load in the original baseline. The current working tree contains an uncommitted correction that preserves identifiers when present. The old renderer also uses a separate onboarding key.

The database path is configured by `Storage:SqlitePath`; a relative path is resolved against the backend executable's base directory. In the packaged shell the renderer is loaded from a file under the application's resources, while the backend executable is started from the packaged backend resource. These source observations do not establish the actual userData path, localStorage origin, or database path of an installed 1.0.10 application.

The [one-time export and rollback procedure](MIGRATION.md) uses the Chromium API on a closed copy, never the active LevelDB. The renderer built from v1.0.10 saved v2 under `file://`. Export, native import, retry, and a restore to the old renderer ran with fixture-only userData and the original SQLite MigrationRunner. This demonstrates the source path only. An installed application's paths, permissions, upgrade and rollback still require a provisioned VM.

## SQLite dependency audit

On 2026-12-21, `dotnet list backend/backend.csproj package --vulnerable --include-transitive` reported `SQLitePCLRaw.lib.e_sqlite3` 2.1.6 under [GHSA-2m69-gcr7-jv3q](https://github.com/advisories/GHSA-2m69-gcr7-jv3q). The advisory identifies SQLite versions before 3.50.2 and packages through 2.1.11. The legacy source now uses Microsoft.Data.Sqlite 8.0.34, resolving SQLitePCLRaw 2.1.13 (x64 sqlite3_libversion 3.53.3). The native app uses Microsoft.Data.Sqlite 10.0.16, resolving 2.1.14 (SqliteConnection.ServerVersion 3.54.0). Both vulnerability reports were clear after restore with audit enabled. This change does not update existing 1.x installations.
