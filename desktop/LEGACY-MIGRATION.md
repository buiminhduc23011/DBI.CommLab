# Legacy data investigation

This is an investigation, not an upgrade procedure. Do not use real user data as a test fixture.

The CommTest source stores profile arrays under the `plc-test-studio.profiles.v1` and `plc-test-studio.profiles.v2` Chromium localStorage keys. The existing loader prefers v2 when its normalized profile list is nonempty, otherwise v1. It normalizes profile, table and register identifiers on load in the original baseline. The current working tree contains an uncommitted correction that preserves identifiers when present. The old renderer also uses a separate onboarding key.

The database path is configured by `Storage:SqlitePath`; a relative path is resolved against the backend executable's base directory. In the packaged shell the renderer is loaded from a file under the application's resources, while the backend executable is started from the packaged backend resource. These source observations do not establish the actual userData path, localStorage origin, or database path of an installed 1.0.10 application.

The WPF application cannot read Chromium localStorage through the browser API. No complete profile export, validated extraction tool, SQLite backup or import has yet been implemented or tested against an installed legacy application. The JSON snapshot reader and synthetic tests in this repository are not a migration. Before migration is accepted, test a one-time export against an isolated copy of a genuine legacy installation and fixture data, verify both profile keys and SQLite, make and restore verified backups, and compare all relevant fields. Missing, unreadable or corrupt input must be reported without overwriting the source.

## SQLite dependency audit

On 2026-12-21, `dotnet list backend/backend.csproj package --vulnerable --include-transitive` reported `SQLitePCLRaw.lib.e_sqlite3` 2.1.6, a transitive dependency of the legacy backend, under [GHSA-2m69-gcr7-jv3q](https://github.com/advisories/GHSA-2m69-gcr7-jv3q). The advisory identifies SQLite versions before 3.50.2 and lists SQLitePCLRaw versions through 2.1.11 as affected without naming a patched package version. The legacy backend has not been updated or validated against a replacement. Do not treat the warning as resolved. `dotnet list desktop/DBI.CommLab/DBI.CommLab.csproj package --include-transitive` reports no packages in the current WPF skeleton; this must be reassessed whenever runtime or migration dependencies are added.
