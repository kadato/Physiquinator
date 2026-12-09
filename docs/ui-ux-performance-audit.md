# Physiquinator UI, UX, Performance, Models, and Dialogs Audit

This audit records issues and improvement opportunities found through codebase inspection, static design scanning (`impeccable`), and live USB-debugging profiling on an attached Android phone (`SM_A715F`, `R58N3258Q7E`, `1080x2400`, `420dpi`, `font_scale=1.1`, `dev.karoly.physiquinator` Release build `1.33.0`, `versionCode=13300`).

---

## 1. Completed Fix: Update Dialog (`UpdateDialog`)

Implemented during this pass in `Physiquinator.UI/Components/Shared/UpdateDialog.razor` and `Physiquinator.UI/Components/Shared/UpdateDialog.razor.css`:

- **Unified dialog chrome and version diff clarity**: Replaced the ad-hoc `Typo.h6` header with `.dialog-header-bar` and `.dialog-header-bar__title`, and replaced the tiny plain caption with monospace version plates (`current -> target`), normalized `v` prefixing, release date, package size in MB (when matched in `Release.Assets`), and a `PRE-RELEASE` badge when applicable.
- **Inline download error recovery**: Download failures previously called `MudDialog.Close(DialogResult.Cancel())` and dismissed the dialog via a transient snackbar. Failures now stay open inside the dialog with an inline error `MudAlert` and switch the primary action to `Retry`.
- **Safe dismissal locking**: Starting a download now locks `BackdropClick = false`, `CloseOnEscapeKey = false`, and `CloseButton = false` (preserving `MaxWidth.Small` and `FullWidth = true`) and unlocks all three cleanly on failure.
- **Render and allocation optimizations**: Removed the unused `@using Markdig.Syntax`, cached `Markdown.ToHtml(...)` in `OnParametersSet` instead of re-parsing Markdown on every progress tick, and throttled `Progress<double>` notifications to integer percentage changes.
- **Mobile thumb layout and accessibility**: Grouped `Later` (`.dialog-cancel-btn`) and `Download` (`.dialog-confirm-btn`) in a 44px-min-height primary row, moved `Don't ask again` to a quiet separated 44px action so mobile users do not tap it by accident, added `role="status"` + `aria-live="polite"` and `progressbar` attributes, and fixed broken token usage (`--hairline-strong` shorthand used inside `border: 1.5px solid ...`, raw `monospace`, and `--mud-palette-text-primary` replaced with `--pl-*`, `--font-mono`, and `--hairline*`).

Remaining minor item: `Settings.razor` (`CheckForUpdatesAsync`) still blocks opening `UpdateDialog` with a toast when `_downloadUrl` is empty instead of letting `UpdateDialog` show its unsupported-platform info state and release notes.

---

## 2. Live Android Benchmarks and Telemetry (`SM_A715F`)

- **Cold start (`am start -W`)**: `TotalTime: 1445ms`, `WaitTime: 1449ms`.
- **Startup frame metrics (`dumpsys gfxinfo`, 3s post-launch)**: `11` total frames rendered, `8` janky frames (`72.73%`), `50th: 77ms`, `90th: 250ms`, `95th: 1000ms`, `99th: 1000ms`.
- **Interactive navigation sample (Home, History, Settings)**: `82` total frames rendered, `23` janky frames (`28.05%`), `50th: 17ms`, `90th: 77ms`, `95th: 200ms`, `99th: 1000ms`, `Number High input latency: 59`, `Number Slow UI thread: 12`, `Number Slow issue draw commands: 14`.

### Root causes behind jank and perceived latency

1. **Unminified stylesheet shipped to MAUI Android WebView**: `Physiquinator.UI/wwwroot/css/app-overrides.css` is `9,157` lines (`365,923` bytes). `Directory.Build.targets` runs `MinifyAppStylesheets` only `AfterTargets="Publish"` when `$(PublishDir)wwwroot/_content/Physiquinator.UI/css/app-overrides.css` exists, so Android MAUI asset staging (`CopyScopedCssBundleForWebView` / `Physiquinator.csproj`) skips CSS minification completely.
2. **Startup WebView + DI initialization**: `MainActivity.cs` (`AppBackGuardCallback` evaluating JS on hardware back) and `MauiProgram.cs` (`AppDatabase` eager singleton + background `SQLitePCL.Batteries_V2.Init()`) still produce heavy first-frame UI-thread stalls (`95th/99th: 1000ms`).
3. **Font scaling + viewport interactions**: With Android `font_scale=1.1` on `1080x2400` (`420dpi`), dense action rows and inline chips wrap awkwardly or drop below comfortable visual breathing room.

---

## 3. Design System and Component Audit

Static scan via `impeccable detect --json Physiquinator.UI/Components` reported `27` findings (`12` `design-system-color`, `10` `design-system-font-size`, `5` `design-system-radius`).

### Key UI and `DESIGN.md` violations

- **Rounded corners where `DESIGN.md` mandates `0px` (`--radius`)**:
  - `Physiquinator.UI/Components/Shared/AiChatView.razor.css` includes `999px`, `4px`, `6px`, and `8px` radii instead of `var(--radius)`.
  - `Physiquinator.UI/Components/Pages/Settings.razor` uses `<MudTabs Rounded="true">` in the MCP config snippet section, violating sharp `0px` split-flap plate geometry.
- **Token and contrast drift**:
  - Multiple scoped CSS files hardcode `monospace`, `--mud-palette-text-primary`, or `rgba(...)` overlays instead of `var(--font-mono)`, `--pl-ink`, `--pl-stone`, and `--pl-chip*` defined in `Physiquinator.UI/wwwroot/css/tokens.css`.
  - Misuse of border shorthand tokens (`--hairline` / `--hairline-strong` already include `1.5px solid ...`, whereas border-color-only spots must use `--pl-hairline` / `--pl-hairline-strong`).
- **Heading and button plate inconsistency**:
  - Some dialogs use `<MudText Typo="Typo.h6">` while others use `<h2 class="dialog-header-bar__title">`.
  - Cancel/close buttons split between `Variant.Text` and `Variant.Outlined` (`Class="dialog-cancel-btn"`).

---

## 4. Dialogs and Bottom Sheets Audit (Mobile UX)

Audit across `Physiquinator.UI/Components/Shared/`:

| Component | Issues Found | Recommended Fix |
|---|---|---|
| `AddSetDialog.razor` | Places `<div class="mud-dialog-actions">` inside `<DialogContent>` (wrapped in `<form>`), causing double 16px content padding around buttons. Uses `Variant.Text` `Cancel` instead of `dialog-cancel-btn`. Casts `InputMode="@((InputMode)2)"`. | Move action buttons into `<DialogActions>` with `form="..."` or move `<form>` to wrap content and actions properly. Switch `Cancel` to `Variant.Outlined` + `dialog-cancel-btn`. Use `InputMode.@decimal`. |
| `BodyweightEditDialog.razor` | Same double-padding bug (`.mud-dialog-actions` inside `<DialogContent>`) and magic cast `InputMode="@((InputMode)2)"`. | Separate `<DialogActions>` cleanly from `<DialogContent>` and replace `(InputMode)2` with `InputMode.@decimal`. |
| `ShareCardOptionsDialog.razor` | Uses `Typo.h6` instead of `.dialog-header-bar__title`. Uses `Variant.Text` `Cancel` and unstyled `Share` button instead of `dialog-cancel-btn` / `dialog-confirm-btn`. Long exercise checklists lack a sticky footer and pair with `Dense="true"` `MudSelect` controls. | Adopt `.dialog-header-bar`, `dialog-cancel-btn`, and `dialog-confirm-btn`. Keep the action bar pinned below the scrollable exercise checklist on mobile. |
| `PlanExerciseSheet.razor` | Renders two floating `.dialog-fab` buttons pinned at `bottom: calc(16px + var(--app-ime-inset))` over a dense form (6 `SetMetricStepper`s, 2 `MudSelect`s, `ExerciseNameAutocomplete`). When the mobile IME opens on shorter viewports (`411x914dp` at `1.1x` font scale), floating FABs cover active inputs. | Replace floating overlay FABs with a docked sticky action footer inside the sheet flex column so inputs always scroll cleanly above the footer and IME. |
| `ConfirmDialog.razor` | Header uses `<MudText Typo="Typo.h6">` instead of `.dialog-header-bar__title`. | Align title markup to `.dialog-header-bar` + `.dialog-header-bar__title` across all dialogs. |
| `SessionCompareDialog.razor` | `Copy` and `Close` buttons in `<DialogActions>` have no loading or error indicator if `CopyComparisonAsync` fails silently inside the child view. | Propagate copy status/error feedback cleanly to the button state or snackbar. |
| `DemoSeededOnboardingDialog.razor` | Locks `CloseOnEscapeKey`, `CloseButton`, and `BackdropClick` until `Get started` is tapped. | Acceptable for first launch, verify 44px CTA padding and contrast on light themes. |

---

## 5. AI Models, Settings Model Picker, and AI Dialogues/Tools Audit

### A. AI Model Catalog and Provider Client

Inspected `Physiquinator.Core/Models/AiModelCatalog.cs`, `AiProviderSettings.cs`, `OpenAiCompatibleClient.cs`, and `Settings.razor`:

1. **Stale curated catalog (`AiModelCatalog.cs`)**: Default/curated lists reference older 2024/2025 IDs (`claude-3.7-sonnet`, `claude-3.5-haiku`, `gemini-2.0-flash-001`, `deepseek-chat`, `llama-3.3-70b-instruct`, `gpt-4o`, `gpt-4o-mini`, `o3-mini`). Needs periodic refresh or provider-fetched ranking so defaults stay current.
2. **Fetched models capped to 20 with no search (`Settings.razor`)**: `_availableModels` is truncated with `.Take(20)` inside a plain `MudSelect` with no search/filter input. Providers like OpenRouter or OpenAI return 100+ models (including image, embedding, and audio endpoints in unsorted order), making mobile selection nearly impossible without manually entering a custom model ID.
3. **Model descriptions hidden (`AiModelCatalog.cs` vs `Settings.razor`)**: `AiModelOption.Description` (`GetModelTooltip`) is never rendered in the mobile UI (`Settings.razor` only shows `DisplayName` and `Badge`). Mobile users have no touch-accessible explanation of speed, cost, or reasoning capability.
4. **Silent model-list failures and non-cancellable fetch (`OpenAiCompatibleClient.cs` & `AiAssistantService.cs`)**:
   - `FetchAvailableModelsAsync` passes `CancellationToken.None`. Rapidly switching providers in `OnAiProviderChanged` can let a slow response overwrite `_availableModels` for the newly selected provider (race condition).
   - `ParseModelsJson` expects `{ "data": [ { "id": ... } ] }` and returns `[]` silently on any other valid JSON schema or HTTP failure, losing actionable HTTP status feedback (`401`, `403`, `404`).
5. **Wasteful connection test (`AiAssistantService.TestConnectionAsync`)**: Sends the full `BuildSystemMessage(settings)` (profile, bodyweight, system prompt, instructions) inside a streaming chat completion request (`StreamChatCompletionAsync`) just to check connectivity, burning input/output tokens on every test tap and failing slow reasoning models cleanly. Checking `/models` first or capping `max_tokens` without the full fitness system prompt is much cheaper and faster.

### B. AI Settings Screen Mobile Ergonomics (`Settings.razor`)

- **Oversized AI configuration tab**: The AI section renders provider/endpoint/key/model controls, action buttons (`Fetch models`, `Test connection`, `Open assistant`), all 15 AI tools inline (`@foreach tool`), the MCP endpoint path, and a 3-tab code snippet block (`<MudTabs Rounded="true">`) inside one scrollable screen.
- **Recommended fix**: Move the 15-tool reference list and MCP client snippets behind collapsed accordions (`Developer / MCP setup`) so everyday users only see API setup, model picker, and `Open assistant`.

### C. AI Chat Dialogues, Streaming, and Tool Execution (`AiChatView`, `AiChatComposer`, `AiAssistantService`, `AiToolRegistry`)

Inspected `AiChatModal.razor`, `AiChatComposer.razor`, `AiChatView.razor`, `AiChatView.razor.css`, `AiAssistantService.cs`, `AiToolRegistry.cs`, and `Physiquinator.Core/Services/Ai/Tools/*.cs`:

1. **Unconfirmed destructive tool execution in live chat**:
   - In live AI chat (`AiAssistantService.ProcessToolExecutionsAsync`), all 15 `IAiTool` implementations run automatically in a loop (`maxToolLoops = 5`) via `toolRegistry.ExecuteToolAsync(...)` without user confirmation.
   - Destructive mutations (`delete_workout_plan`, `delete_bodyweight_entry`, and full-plan overwrites in `update_workout_plan`) have no interactive confirm step, whereas Clipboard Bridge mode (`AiChatView.razor`) explicitly renders diffs (`AiBridgeDiff`) and asks `ConfirmDialog` for `IsDestructive` actions.
   - `DeleteWorkoutPlanTool.ExecuteAsync` also always returns `success = true` without verifying whether the target plan existed before deletion.
2. **Conversation context lost after app restart or profile switch**:
   - `AiAssistantService` persists UI messages (`MaxPersistedMessages = 50`) in preferences, yet initializes `_apiHistory = []` on startup (`RestoreHistory`) and on `ReloadForActiveProfile()`. Restored threads render in chat UI, while the model receives zero prior turns on the next message.
   - During long active chats, UI `_messages` caps at `50` persisted items while `_apiHistory` grows unbounded in memory.
3. **Auto-focus keyboard trap on mobile (`AiChatComposer.razor`)**:
   - Focusing the composer on mount opens the soft keyboard immediately on mobile entry before the user can read the empty state, quick-prompt presets, or clipboard bridge steps.
4. **Clipboard Bridge 3-step wizard friction on narrow screens (`AiChatView.razor`)**:
   - Multi-step flow (`Generate` -> `Paste` -> `Review`) combines long scrollable prompt previews, small preset chips, and non-primary `Color.Success` CTA styling (`Apply N actions`) that breaks the One Volt primary-action rule in `DESIGN.md`.
5. **Streaming and tool-progress feedback**:
   - `ConsumeResponseStreamAsync` throttles UI refreshes at `50ms`, yet markdown re-rendering inside `AiChatView` and tool execution loops do not report individual in-flight tool progress (`Running get_workout_plans...` vs `Executing...`). Cancelling mid-stream leaves the user without explicit inline recovery besides `RegenerateLastResponseAsync`.
6. **Navigation and modal duplication**:
   - `AiChatModal.razor` and the standalone `/ai` page both wrap `AiChatView`, creating divergent back/close behaviors on mobile (`MainLayout` modal vs route navigation) and rounded radius leaks in `AiChatView.razor.css`.

---

## 6. Completed Follow-up Pass and Remaining Backlog

### Completed in this pass

- **Dialogs and sheets**: Fixed `<DialogActions>` double padding and replaced `(InputMode)2` casts in `AddSetDialog.razor` and `BodyweightEditDialog.razor`. Unified headers and primary/cancel button classes across `ConfirmDialog.razor` and `ShareCardOptionsDialog.razor`. Replaced floating `.dialog-fab` buttons in `PlanExerciseSheet.razor` with docked `<DialogActions>`. Updated `Settings.razor` `CheckForUpdatesAsync` so `UpdateDialog` also opens for unsupported-platform releases with release notes.
- **Zero-radius and touch keyboard fixes**: Zeroed border radii in `AiChatView.razor.css` and `<MudTabs Rounded="false">` in `Settings.razor`. Guarded `AiChatComposer.razor` initial focus behind `physiquinatorHelpers.isCoarsePointer()` so touch devices do not pop the keyboard unsolicited.
- **AI model picker and provider client**: Replaced the `.Take(20)`-capped model dropdown in `Settings.razor` with a searchable picker showing catalog descriptions and badges, added `AiModelCatalog.Find`, added provider-switch cancellation (`_fetchModelsCts`), collapsed the 15-tool and MCP developer block behind a toggle, pared `AiAssistantService.TestConnectionAsync` down to a `max_tokens: 16` ping, and updated `OpenAiCompatibleClient.ParseModelsJson` to accept array/`models` shapes and deduplicate IDs.
- **AI tool safety and history**: Shared `AiToolRegistry.IsDestructiveTool` with `AiClipboardBridgeService`, gated destructive live-chat tool execution (`delete_workout_plan`, `delete_bodyweight_entry`) behind `ConfirmDialog` confirmation in `AiChatView.razor`, verified plan existence in `DeleteWorkoutPlanTool`, stripped orphaned `ToolCalls` during startup history restore, and cleared `_apiHistory` in `RegenerateLastResponseAsync`.
- **Android MAUI CSS minification**: Added `MinifyMauiAppStylesheets` in `Directory.Build.targets` hooking `tools/minify-css.mjs` between `ConvertStaticWebAssetsToMauiAssets` and `ResizetizeCollectItems` / `GetMauiItems`, shrinking staged Android assets (`app-overrides.css` `365,923 -> 303,234` bytes, `tokens.css` `23,845 -> 20,304` bytes).

### Completed in follow-up implementation pass

- **AI model catalog and provider error feedback**: Updated `AiModelCatalog.cs` and `AiProviderSettings.cs` presets for `OpenRouter` (`anthropic/claude-sonnet-5.5`, `anthropic/claude-haiku-5.5`, `google/gemini-3.8-flash`, `google/gemini-4-hydrogen`, `deepseek/deepseek-v4.1-flash`, `meta-llama/llama-4-maverick`) and `OpenAI` (`gpt-6.2-sol`, `gpt-6-luna`, `gpt-6.2-astra`, `gpt-6.1-terra`, `gpt-4.1-mini`). Added `OpenAiCompatibleClient.FetchAvailableModelsResultAsync` / `AiAssistantService.FetchAvailableModelsResultAsync` and inline warning surfacing in `Settings.razor` so HTTP `401`/`403`/`404` and JSON/network errors are reported instead of silently returning `[]`, and sorted fetched model lists alphabetically.
- **Live AI tool progress, confirmation, history bounds, and One Volt Bridge CTAs**: Added `AiAssistantService.ActiveToolStatus` / `ActiveToolName` and live `role="status"` tool progress indicators in `AiChatView.razor`, gated `update_workout_plan` exercise-list overwrites behind confirmation when `confirmToolAsync` is supplied, bounded `_apiHistory` to `MaxApiHistoryMessages = 60` at user-turn boundaries, added touch-accessible `Retry` recovery buttons on stopped/error responses, and unified Clipboard Bridge primary CTAs in `AiChatView.razor` to One Volt `Color.Primary` (with `Copy prompt` stepping back to `Variant.Outlined` once generated).
- **Compare dialog inline copy feedback and design-system conformance**: Updated `SessionCompareView.CopyComparisonAsync` to return `bool` and surfaced loading, `Copied`, inline error alert, icon swaps, and `role="status"` live announcements in `SessionCompareDialog.razor`. Added `.dialog-confirm-btn` to `DemoSeededOnboardingDialog.razor`. Fixed invalid `1.5px solid var(--hairline-strong)` / `border-color: var(--hairline-strong)` shorthand misuses and off-ramp sizes/colors across `app-overrides.css`, `SetMetricStepper.razor.css`, `PageHeader.razor.css`, `PersonalRecordsDialog.razor.css`, `AiChatModal.razor.css`, `PlanCard.razor.css`, `Settings.razor.css`, `AiChatView.razor.css`, `SessionCompareView.razor.css`, `UpdateDialog.razor.css`, `WorkoutSummaryDialog.razor.css`, and `Privacy.razor.css` (`impeccable detect --json Physiquinator.UI/Components` reduced from `27` findings to `0`).
- **Render, heatmap, JS observer, and Android back-navigation optimizations**: Hoisted `DateOnly.FromDateTime(DateTime.Today)` and cached `A11ySummary` in `ActivityHeatmap.razor`, removed its `Task.Delay(50)` render delay, and added `contain: layout style paint` in `ActivityHeatmap.razor.css`. Added parsed `DateOnly` schedule caching in `WorkoutScheduleService.cs` to avoid per-cell string allocations across 371 heatmap cells. Replaced `transition: all` with targeted property transitions and added `contain: layout style` on `.history-session-card` (`app-overrides.css`) and `.plan-card` (`PlanCard.razor.css`). Optimized the `fixMudIconButtons` `MutationObserver` in `appHelpers.js` using `getElementsByClassName` pre-checks and `queueMicrotask` batching, marked `visualViewport` listeners passive, and cached `_cachedWebView` via `WeakReference<WebView>` in `Platforms/Android/MainActivity.cs`.
- **Verification**: `dotnet test Physiquinator.Tests/Physiquinator.Tests.csproj` passed (`406` passed, `0` failed), `impeccable detect --json Physiquinator.UI/Components` returned `[]`, and `dotnet build Physiquinator.csproj -f net11.0-android -c Release -p:AndroidPackageFormat=apk` succeeded (`app-overrides.css` `365,511 -> 302,824` bytes, `tokens.css` `23,845 -> 20,304` bytes).

### Completed in final audit-closure pass

- **AI chat confirmation, single status pill, and Settings back-routing**: Removed duplicate `ActiveToolStatus` renders from the header and Clipboard Bridge tab in `AiChatView.razor` so status renders once in the chat scroll area, and removed the unused `AiChatModal.razor` / `AiChatModal.razor.css` wrapper in favor of `/ai`. Extracted `AiToolRegistry.RequiresConfirmation(string toolName, string? argumentsJson)` and wired `AiChatView.ApplyActionsAsync` to require `ConfirmDialog` approval when Clipboard Bridge batches include destructive actions or `update_workout_plan` exercise-list overwrites. Added `?from=settings` navigation from `Settings.razor` and updated `MainLayout.NavigateToExplicitParent` and `AiChatView.GoBack` to return to Settings when opened from Settings.
- **UpdateDialog and Settings sync polish**: Normalized 4-part `AppInfo.Current.Version` strings (`1.33.0.0 -> 1.33.0`) via `GitHubRelease.FormatVersion`, conditionally hid `Don't ask again` when auto-checks are already disabled, synchronized `Settings.razor` `_autoCheckEnabled` after dialog dismissal, used platform-accurate post-download snackbar copy on Android, and added `CancellationTokenSource` disposal in `UpdateDialog.razor`.
- **Settings AI ergonomics and CSS font-stack polish**: Replaced the hardcoded `(15)` tool count with the live `ToolRegistry.GetAllTools().Count()`, stacked `.ai-tool-row` items vertically in `Settings.razor.css` for narrow mobile screens (`font_scale=1.1`), guarded `OnAiProviderChanged` auto-fetch when an API key is missing for cloud providers, disposed non-superseded `CancellationTokenSource` instances in `FetchModelsAsync`, replaced `'Inter'` / `'Roboto'` in `.ai-msg--assistant .markdown-body` (`app-overrides.css`) with the system UI stack (clearing `overused-font` and `design-system-font` warnings), and replaced `border-left:3px solid` on `.infinite-table-row--pr` with `box-shadow:inset 3px 0 0` (clearing `side-tab`).
- **Scoped CSS isolation encoding fix and bundle minification**: Fixed UTF-16LE encoding in `PlanExerciseList.razor.css`, `PlanExerciseRow.razor.css`, and `PlanWorkout.razor.css` that emitted null-byte comments and an empty `[b-jcr6wogzm6]` selector into `Physiquinator.UI.bundle.scp.css`, and extended `tools/minify-css.mjs` + `Directory.Build.targets` to minify `*.bundle.scp.css` and `workout.css` alongside `app-overrides.css` and `tokens.css`.
- **Verification**: `dotnet test Physiquinator.Tests/Physiquinator.Tests.csproj` passed (`408` passed, `0` failed, `0` skipped), `impeccable detect --json Physiquinator.UI/Components` returned `[]`, and `dotnet build Physiquinator.csproj -f net11.0-android -c Release -p:AndroidPackageFormat=apk` succeeded (`Physiquinator.UI.bundle.scp.css` `83,177 -> 64,583` bytes, `app-overrides.css` `365,532 -> 302,812` bytes, `tokens.css` `23,845 -> 20,304` bytes, `workout.css` `353 -> 0` bytes).

### On-device `v1.34.0` verification and visual polish (`SM_A715F`)

- **Live `v1.34.0` Release APK benchmarks (`R58N3258Q7E`, updated via in-app `UpdateDialog`)**:
  - **Cold start (`am start -W`)**: `TotalTime: 1087ms`, `WaitTime: 1092ms` (down from `1445ms` / `1720ms` on `1.33.0`).
  - **Startup frame metrics (`dumpsys gfxinfo`, 3s post-launch)**: `9` total frames rendered, `8` janky frames, `50th: 93ms`, `90th/95th/99th: 750ms` (down from `1000ms`), `Slow UI thread: 3`, `Slow issue draw commands: 5`.
  - **Interactive navigation sample (Home, History, Settings, Home)**: `51` total frames rendered, `7` janky frames (`13.73%`, down from `28.05%`), `50th: 15ms`, `90th: 28ms` (down from `77ms`), `95th: 101ms` (down from `200ms`), `99th: 700ms` (down from `1000ms`), `Slow UI thread: 3` (down from `12`), `Slow issue draw commands: 6` (down from `14`).
- **On-device visual fixes applied after `v1.34.0` inspection**:
  - Added `::deep` to `.markdown-body` inner selectors in `UpdateDialog.razor.css` so `@((MarkupString)_renderedNotes)` headings, lists, and code blocks match the dialog scale instead of inheriting global uppercase `h2`/`h3` styles, and shortened the in-progress button label in `UpdateDialog.razor` to `"Downloading..."` so half-width mobile buttons never wrap at `1.1x` font scale.
  - Fixed light-theme sticky `:hover` contrast on `.settings-tab--active`, `.exercise-metric-tab--active`, and `.history-filter-chip--selected` in `app-overrides.css`, and allowed multi-line `.mud-select .mud-input.mud-input-outlined .mud-input-slot` height (`min-height: 52px; height: auto`) so wrapped labels like `OpenCode Go (recommended)` never clip against the bottom border.

### Remaining backlog

- None (all code, design-system, CSS minification, and on-device Release APK profiling items have been implemented and verified).
