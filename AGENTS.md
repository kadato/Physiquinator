# AGENTS.md

Physiquinator is a local-first .NET MAUI Blazor Hybrid workout tracker with shared Core/UI libraries, a Blazor Web host (including Streamable HTTP MCP at `/mcp`), and a Blazor WebAssembly host.

## Commands

- Run all unit tests: `dotnet test Physiquinator.Tests/Physiquinator.Tests.csproj`
- Run MCP tests only: `dotnet test Physiquinator.Tests/Physiquinator.Tests.csproj --filter "FullyQualifiedName~Mcp"`
- Run Release build with analyzers (`TreatWarningsAsErrors` + `SonarAnalyzer.CSharp`): `dotnet build Physiquinator.Core/Physiquinator.Core.csproj -c Release`
- Build Android TFM (requires `maui-android` workload): `dotnet build Physiquinator.csproj -f net11.0-android -c Release`
- Build WASM host: `dotnet publish Physiquinator.Wasm/Physiquinator.Wasm.csproj -c Release`

## Architecture

- `Physiquinator.Core`: Domain models, SQLite WAL database (`AppDatabase`), sync/backup (`BackupRestoreService`, `CloudSyncService`, `LocalAutoBackupService`), AI tool registry, source-generated JSON (`PhysiquinatorJsonContext`).
- `Physiquinator.UI`: Shared Razor components, MudBlazor theme, CSS tokens (`wwwroot/css/tokens.css`, `app-overrides.css`), JS interop helpers (`wwwroot/js/appHelpers.js`).
- `Physiquinator.Web`: ASP.NET Core host, auth, browser DB restore/sync, and `/mcp` Streamable HTTP endpoint (`Mcp/`).
- `Platforms/Android`, `Platforms/iOS`, `Platforms/Windows`, `Platforms/MacCatalyst`: Native MAUI shells, overlays, notifications, and platform services.
- `Physiquinator.Tests`: xUnit tests using real temp SQLite databases.

## Invariants

- **Bottom insets:** Never stack `env(safe-area-inset-bottom)` and `--app-ime-inset` with `+` or subtract both. Use `var(--app-bottom-inset)` (`max(env(safe-area-inset-bottom, 0px), var(--app-ime-inset, 0px))`).
- **SQLite WAL:** Keep `PRAGMA journal_mode=WAL` with `busy_timeout = 5000`. Always delete `-wal` and `-shm` sidecars when replacing a `.db3` file. Do not close pooled `SQLiteAsyncConnection` handles during checkpointing (`WebDbSyncService` uses a private `SQLiteConnection`).
- **Sync timestamps:** Clamp incoming remote `UpdatedAtUtc` / `DeletedAtUtc` to `nowUtc + MaxClockDrift` in `BackupRestoreService.MergeAllDataAsync`. Use `TombstoneHorizonUtc` / `ExportedAtUtc` to detect stale peers beyond `TombstoneRetention`.
- **Android durability & alarms:** Gate `SetExactAndAllowWhileIdle` on `CanScheduleExactAlarms()` (API 31+). Write `MediaStore` backups via `IS_PENDING = 1` instead of truncating in place with `"wt"`.
- **MCP security:** Destructive tools fail closed when the client lacks `input_required` elicitation. Confirmations are keyed by canonical `args_sha256`. Validate `Origin` against the static `Mcp:CorsOrigins` allowlist (never `Origin == Host`). Honor `idempotency_key` on mutating tool calls.
- **Serialization:** Add new DTOs to `PhysiquinatorJsonContext` (source-generated JSON, no reflection on hot paths).
- **Analyzers:** Non-MAUI projects compile with `TreatWarningsAsErrors=true` and `SonarAnalyzer.CSharp` in Release.
