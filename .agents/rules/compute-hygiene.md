# Compute and build hygiene

## Fast dotnet loops

- Pass `--no-restore` on repeat `dotnet build` and `dotnet test` calls after a clean restore.
- Pass `--no-build` to `dotnet test` when a matching build just succeeded.
- Filter tests during iteration with `--filter "FullyQualifiedName~ClassName"` instead of running the full suite.
- SonarAnalyzer and `EnforceCodeStyleInBuild` run in `Release` (and CI) by default. Pass `-p:RunAnalyzersInDebug=true` only when verifying analyzer rules locally in `Debug`.
- `MinifyMauiAppStylesheets` runs in `Release` by default. Pass `-p:MinifyMauiCss=true` only when testing minified CSS in `Debug`.

## RAM and CPU contention

- Do not run `dotnet publish`, Android Release/AOT builds, or Playwright sweeps concurrently across parallel subagents.
- For heavy Android Release/AOT builds when memory is tight, pass `-m:4` and `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1` to avoid orphaned `VBCSCompiler` and MSBuild nodes.

## Screenshot sweeps

- During UI iteration, filter `tools/screenshot-generator/screenshot-web.js` to only affected themes and screens:
  `SHOTS_THEMES=dark SHOTS_SCREENS=home,settings node screenshot-web.js`
- Reuse an already-running web host with `SHOTS_BASE_URL=http://localhost:PORT` instead of cold-starting Kestrel on every run.
- Run the full unfiltered matrix only for final verification.
- For Playwright e2e sweeps against independent specs, pass `PW_WORKERS=2` (or higher) to parallelize.

## CI and wait loops

- Avoid blocking a shell session with `gh run watch` for long runs. Check run status once after pushing and report back.
- Do not write `for`/`while` + `sleep` polling loops waiting on builds or scripts; run long commands in the background with completion notifications.

## Android / ADB

- Keep `obj/` and `bin/` warm; do not run `rm -rf obj/` before Android builds unless troubleshooting a corrupt cache.
- Iterate on UI and logic using unit tests or `Physiquinator.Web` / WASM before running `net11.0-android` builds or Release APK publishes.
- Prefer native Linux `adb` (via wireless debugging) over `/mnt/c/.../adb.exe` and `powershell.exe`, which incur WSL2 interop overhead.
- Batch multi-step `adb shell` interactions into a single shell invocation rather than issuing separate tool calls per tap/sleep/screencap.

## Agent tool selection

- Prefer built-in file tools (`read`, `edit`, `grep`, `glob`) over shelling out to `rg`, `grep`, `find`, `cat`, or `ls` for faster, lower-overhead lookups.
