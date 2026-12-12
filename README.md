# Physiquinator

<div align="center">

[![Build](https://img.shields.io/github/actions/workflow/status/kadato/Physiquinator/ci.yml?label=CI&logo=github)](https://github.com/kadato/Physiquinator/actions/workflows/ci.yml)
[![GitHub Release](https://img.shields.io/github/v/release/kadato/Physiquinator)](https://github.com/kadato/Physiquinator/releases/latest)
![.NET 11](https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet)
![.NET MAUI](https://img.shields.io/badge/.NET_MAUI-11.0-512BD4?logo=dotnet)
![Blazor Hybrid](https://img.shields.io/badge/Blazor-Hybrid-512BD4?logo=blazor)
![License](https://img.shields.io/badge/License-MIT-green.svg)

A workout tracker that runs on Android, Windows, iOS, macOS, and the browser from one app. You plan workouts and log sets against a rest timer that keeps running while you switch apps. Progress shows in a heatmap, charts, and automatic personal records. Your data stays on your device. The app works offline.

An AI assistant with 15 tools answers questions about your training and edits your plans. The same tools are open to external agents over MCP.

</div>

<div align="center">

[![Live demo in the browser](https://img.shields.io/badge/Live%20Demo-Try%20in%20browser-2dd4bf?style=for-the-badge)](https://physiquinator.kadatodev.workers.dev)

No install, no account. Data stays in your browser.

</div>

## Download and install

Download the latest build from the [releases page](https://github.com/kadato/Physiquinator/releases/latest), or use the direct links below.

| Platform | Package | Size | Notes |
|----------|---------|------|-------|
| Android | [![APK](https://img.shields.io/badge/APK-3ddc84?style=for-the-badge&logo=android&logoColor=white)](https://github.com/kadato/Physiquinator/releases/latest/download/Physiquinator-Android.apk) | 115 MB | Needs Android 7.0 or later. Enable unknown sources first |
| Windows | [![Portable ZIP](https://img.shields.io/badge/Portable%20ZIP-1f6feb?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/kadato/Physiquinator/releases/latest/download/Physiquinator-Windows.zip) | 70 MB | Portable. Extract and run |
| iOS and macOS | *Source only* | - | Build from source using the .NET MAUI workload |
| Web | [![Web App](https://img.shields.io/badge/Web%20App-6b46c1?style=for-the-badge&logo=web&logoColor=white)](https://physiquinator.kadatodev.workers.dev) | - | Live demo, no install needed |

**Windows runtime note.** Install the [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/11.0) once.

### Installation instructions

#### Android

1. Allow **Install unknown apps** for your browser
2. Open the APK and install

#### Windows

Extract the ZIP file, then run `Physiquinator.exe`. If the app does not start, see [WINDOWS-INSTALL.md](WINDOWS-INSTALL.md).

Updates keep your local data. The app checks GitHub releases on start and shows an update prompt in **Settings**.

First launch seeds sample plans and workouts.

## Preview

<div align="center">

<p align="center">
<strong>Live workout</strong>, <strong>Plans home</strong>, <strong>AI assistant</strong><br><br>
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/rest-timer-dark.png">
  <img alt="Active workout with rest timer" src="./docs/rest-timer-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/home-dark.png">
  <img alt="Home dashboard and plan list" src="./docs/home-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/ai-chat-dark.png">
  <img alt="AI assistant chat" src="./docs/ai-chat-light.png" width="190">
</picture>
</p>

<p align="center">
<strong>Activity history</strong>, <strong>Session summary</strong>, <strong>Exercise detail</strong><br><br>
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/history-dark.png">
  <img alt="Workout history with activity grid" src="./docs/history-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/session-details-dark.png">
  <img alt="Completed session summary" src="./docs/session-details-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/exercise-progression-dark.png">
  <img alt="Per-exercise session history" src="./docs/exercise-progression-light.png" width="190">
</picture>
</p>

<p align="center">
<strong>Create plan</strong>, <strong>Edit plan</strong>, <strong>Settings</strong><br><br>
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/create-plan-dark.png">
  <img alt="Create a new workout plan" src="./docs/create-plan-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/edit-plan-dark.png">
  <img alt="Edit workout plan exercises" src="./docs/edit-plan-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/settings-dark.png">
  <img alt="Settings with appearance and JSON backup" src="./docs/settings-light.png" width="190">
</picture>
</p>

<p align="center">
<strong>Floating rest timer</strong>, <strong>Compact floating timer</strong>, <strong>Log a set from the overlay</strong><br><br>
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/overlay-expanded-dark.png">
  <img alt="Floating rest timer overlay over the home screen" src="./docs/overlay-expanded-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/overlay-compact-dark.png">
  <img alt="Compact floating rest timer" src="./docs/overlay-compact-light.png" width="190">
</picture>
&nbsp;&nbsp;
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="./docs/overlay-ready-dark.png">
  <img alt="Ready overlay with weight and reps steppers and log button" src="./docs/overlay-ready-light.png" width="190">
</picture>
</p>

</div>

## Features

### Workouts

- **Plans.** You build plans from custom exercises with sets, reps, and rest per exercise. Duplicate a plan from its menu. Undo removes the copy.
- **Sets.** You log weight and reps, bodyweight plus added load, or duration. The app prefills each set from your last session. Names autocomplete from your history and the catalog. The app still saves custom names.
- **Supersets.** You pair exercises into supersets. The partner shows up next. The app skips rest between the pair.
- **Rest timer.** The timer counts down with add time, reset, skip, and pause. On Android the timer floats over other apps with sound, vibration, and exact alarms.

### Progress

- **History.** You read a 53-week heatmap and per-exercise charts with PR markers. The app records weight, reps, volume, and session length automatically. Streaks respect your training days.
- **Sessions.** You open any session to edit, continue, or delete it. A compare view shows two sessions side by side.
- **Bodyweight.** You log bodyweight daily. Trends group by range. The app scales calisthenics volume with bodyweight. Push-ups count 65% and pull-ups count 100%.
- **Share cards.** Parts and theme are your choice. You copy a session as text or save it as a PNG card.

### AI assistant

- **Chat.** You chat in the app. Answers arrive as they stream. The 15 tools behind the chat read plans, history, bodyweight, and settings. You ask for a deload week or next targets from recent sessions.
- **Providers.** OpenAI, OpenRouter, OpenCode, local Ollama, or any OpenAI-compatible endpoint all work. The app lists models from the endpoint. You test the connection before you save. Custom instructions apply to every chat. Without a key, copy context to Gemini or ChatGPT and paste the reply back. You review each change before the app applies it.
- **Agent API.** The app exposes the same 15 tools over MCP at `/mcp` for external agents. You confirm destructive actions.

### Your data

- **Offline.** The app stores plans, history, and settings in local SQLite. You need no account. The app works with no connection.
- **Profiles and backup.** Switch profiles from Settings. Each profile keeps its own database. Export files hold plans, history, or everything as JSON. You preview the contents before you apply them.
- **Settings.** Appearance offers 15 themes or follows the OS. Settings hold kg or lb, rest alerts, the floating bubble, and training days. Search finds any setting.

### On every platform

- **One UI.** The same UI runs on Android, Windows, iOS, macOS, and the web. Web accounts keep separate storage. The WASM build runs with no server as an offline PWA.

## Tech stack

| Area     | Choice                                                                                          |
| -------- | ----------------------------------------------------------------------------------------------- |
| Runtime  | .NET 11 SDK, see `global.json`, plus the MAUI workload                                         |
| UI       | Blazor Hybrid, one Razor tree in `Physiquinator.UI` for native, web, and WASM                   |
| Hosts    | Native host `Physiquinator` covers Android, iOS, macOS, and Windows. `Physiquinator.Web` serves the UI and `/mcp`. `Physiquinator.Wasm` ships the static build |
| DB       | SQLite storage with sqlite-net-pcl, offline-first, one database per profile                              |
| AI       | SSE client with tool loops for OpenAI-compatible endpoints. ModelContextProtocol.AspNetCore serves MCP    |
| Timer    | Android foreground service with draggable overlay, sound, vibration, and exact alarms            |
| Tests    | xUnit, Playwright e2e in `tools/web-e2e`, screenshots in `tools/screenshot-generator`           |

## Get started

```bash
git clone https://github.com/kadato/Physiquinator.git
cd Physiquinator
dotnet restore

# Run on Windows
dotnet build -t:Run -f net11.0-windows10.0.19041.0

# Run on Android (device/emulator)
dotnet build -t:Run -f net11.0-android

# Run the web client (includes the MCP server on /mcp)
dotnet run --project Physiquinator.Web

# Enable format checks and commit linting (one time)
./install-hooks.sh
```

CI runs the same build, test, and format checks on every push and PR, plus SonarCloud analysis with coverage.

Other commands:

```bash
dotnet test Physiquinator.Tests/Physiquinator.Tests.csproj
dotnet run --project Physiquinator.Web --urls http://localhost:8080  # then: cd tools/web-e2e && npm test
```

To target another host, set `PLAYWRIGHT_BASE_URL`. To regenerate the docs screenshots, build `Physiquinator.Web` once, then run `node tools/screenshot-generator/screenshot-web.js`. The floating-timer shots come from a phone: install the Android debug build, then run `node tools/screenshot-generator/screenshot-overlay.js` (see the header of that file for the `ADB` and `ADB_SERIAL` settings).

## More

- [WINDOWS-INSTALL.md](WINDOWS-INSTALL.md) - Windows setup and troubleshooting
- [docs/theming.md](docs/theming.md) - how to add a theme
