# LOCAL-DWSIM

**Local process simulation, modeling and optimization — with a native AI assistant beside the flowsheet canvas.**

LOCAL-DWSIM is a modified build of [DWSIM](https://dwsim.org), the open-source steady-state and
dynamic process simulator. It keeps the complete DWSIM simulation engine, unit operations,
thermodynamics and solver, and adds a native AI workspace built for people who want to model
chemical processes locally.

![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)
![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)
![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-lightgrey)

**[Watch the visual walkthrough](https://gopinath87607.github.io/LOCAL-DWSIM/#demo)** — start page, assistant conversation and live flowsheet.

## Screenshots

<p align="center">
  <img src="docs/images/assistant-chat.png" width="380" alt="The full dedicated LOCAL-DWSIM Assistant chat window"><br>
  <sub><b>Dedicated assistant chat</b> — the full window: header, model, 87 tools, bridge status, messages and input.</sub>
</p>

<p align="center">
  <img src="docs/images/welcome.png" width="900" alt="LOCAL-DWSIM start page with the assistant"><br>
  <sub><b>Start page</b> — LD mark, workflows, recent files and the assistant in place.</sub>
</p>

<table align="center">
  <tr>
    <td width="60%" align="center" valign="top">
      <img src="docs/images/splash.png" width="100%" alt="LOCAL-DWSIM splash screen"><br>
      <sub><b>Splash</b> — the LD mark with the orbiting dot.</sub>
    </td>
    <td width="40%" align="center" valign="top">
      <img src="docs/images/icon.png" width="60%" alt="LOCAL-DWSIM LD icon"><br>
      <sub><b>LD icon</b> — the LOCAL-DWSIM mark.</sub>
    </td>
  </tr>
</table>

## What is LOCAL-DWSIM?

LOCAL-DWSIM is based on the open-source DWSIM project created by **Daniel Wagner Oliveira de
Medeiros (DanWBR)** and developed with contributions from the DWSIM community. All credit for the
simulation engine, unit operations, thermodynamics and original user interface belongs to them.

- Original project: <https://dwsim.org>
- Upstream source: <https://github.com/DanWBR/dwsim10>
- This repository: <https://github.com/gopinath87607/LOCAL-DWSIM>

LOCAL-DWSIM is not affiliated with, sponsored by, or endorsed by the DWSIM project or its author.
The name “DWSIM” is used only to describe the origin of this work.

## What we built

### A dedicated AI chat window, not a web page

The assistant is a native Avalonia chat window that opens automatically on the start page and
docks beside every open flowsheet. It is not a browser panel and it does not replace the
flowsheet canvas.

- **Start page chat** — the right-hand Assistant tab, ready before a simulation is open.
- **Flowsheet chat** — a docked assistant beside the actual process canvas.
- **Persistent history** — one shared transcript across flowsheets, stored in
  `~/.config/DWSIM/assistant-chat.json`; opening a new flowsheet does not reset it.
- **Streaming answers** — responses arrive as they are generated.
- **Thinking expander** — model reasoning is kept in a collapsible section.
- **Tool cards** — every tool call, its arguments and its result are shown and expandable.
- **Model and settings** — provider, model, system prompt, tool limits, voice and wake word are
  editable from the assistant settings window.

### Live flowsheet editing

The assistant can work on the flowsheet that is actually open on screen, not a separate preview:

- inspect the current objects, streams, connections and results;
- add compounds, set the property package, add and connect unit operations;
- set feed conditions, solve, and read the results back;
- add sections from the live bridge, including separators and chromatography columns;
- show every action on the real, movable, interactive canvas.

The live bridge runs at `127.0.0.1:5002`; the start-page bridge runs at `127.0.0.1:5003`.

### Local and remote model providers

The assistant speaks both major API formats and can use a local model server or a hosted model:

- OpenAI Chat Completions format;
- Anthropic Messages format;
- local llama.cpp and other OpenAI-compatible servers;
- Maya and Strata local endpoints;
- provider profiles with separate base URLs, API keys and models.

### 87 tools

The assistant reports **87 tools** in the current build, across three tool families:

- **58 MCP tools** from `tools/DWSIM.MCPServer` for headless flowsheet creation and solving;
- **live tools** for the open flowsheet, validation, sections, connections, feeds and results;
- **start-page tools** for recent files, samples, the case library and FOSSEE entries;
- unit conversion and flowsheet summarisation tools.

The MCP server is also available on its own over stdio or HTTP/SSE.

### Hands-free voice

A full voice loop is built into the assistant:

- local speech-to-text through the voice server;
- local Kokoro text-to-speech through the voice server;
- wake word (“Hey DWSIM” by default) with recognition aliases;
- automatic send after a spoken request;
- automatic spoken replies, paused while the model is thinking or speaking;
- microphone, speak, stop and hands-free controls in the chat panel;
- voice list loaded from the local server, with the built-in Kokoro voices as a fallback.

Voice input uses `arecord` and playback uses `aplay` on Linux. A local voice server exposing
`/api/voice/transcribe`, `/api/voice/speak` and `/voices` is required for speech.

### Material design and a new start page

- Material.Avalonia controls and Material icons across the desktop application.
- Theme-aware colours for light and dark mode.
- A redesigned LOCAL-DWSIM welcome screen with a hero, workflow cards, resource chips, recent
  files, samples, the case library and FOSSEE flowsheets.
- A new LD monogram application icon and splash screen. The same LD mark identifies the start
  page hero, the assistant header and welcome badge, the assistant menu icon, the settings
  window and the assistant web page.
- A slow orbit animation around the LOCAL-DWSIM mark on the splash screen, the assistant
  header and the assistant welcome badge. Operating systems render `.ico`/taskbar icons
  statically, so the motion lives inside the app.
- Credits to the original author and project kept visible in the start page, splash and About box.

### Defects fixed along the way

- Second chat request no longer freezes the UI (the SSE reader now reads asynchronously).
- Enter sends the message; Shift+Enter inserts a newline.
- Chat history survives opening a new flowsheet.
- Thinking output is shown in an expander instead of being lost.
- The live bridge accepts both `localhost` and `127.0.0.1`.
- Live section creation returns the real error instead of a `KeyError`.
- Live mode uses the actual flowsheet canvas, not a separate non-interactive window.

## Project status

| Area | Status |
|---|---|
| Native assistant chat window | Working |
| Shared chat history and thinking expander | Working |
| Live flowsheet editing | Working |
| OpenAI / Anthropic / llama.cpp / Maya / Strata profiles | Working |
| Local speech-to-text and Kokoro text-to-speech | Working, with a local voice server |
| Material UI, themes, start page, splash and icon | Working |
| MCP server, live bridge and start-page tools | Working |
| AI inference metrics dashboard | Not built yet |
| In-process local model inference | Not built; the app connects to local servers |

A dedicated **AI / inference dashboard** showing request latency, tokens, tool-call history,
provider health, GPU/VRAM and recent errors is a planned addition. The current assistant panel
shows provider/model selection and MCP, flowsheet and voice status indicators.

## Download

Self-contained desktop builds are produced by GitHub Actions for six targets:

| Platform | Targets |
|---|---|
| Windows | x64, ARM64 (portable zip) |
| Linux | x64, ARM64 (portable tar.gz) |
| macOS | Intel, Apple Silicon (portable tar.gz) |

- **Latest release:** <https://github.com/gopinath87607/LOCAL-DWSIM/releases/latest>
- **Build artifacts:** <https://github.com/gopinath87607/LOCAL-DWSIM/actions/workflows/local-build.yml>
- **Project site:** <https://gopinath87607.github.io/LOCAL-DWSIM/>

A tag named `local-v<version>` creates a draft release with all six archives. The open assistant
server is bundled under `extenders/AIAssistantFiles/`; no .NET installation is needed.

## Requirements

- .NET 11 SDK.
- Windows, Linux or macOS. Development and testing are done on Linux.
- On Linux, `arecord` and `aplay` from `alsa-utils` for voice input and output.
- Optional: a local voice server for speech-to-text and text-to-speech.
- Optional: an OpenAI- or Anthropic-compatible model endpoint, locally or remotely.

## Build and run

Clone with submodules:

```bash
git clone --recursive https://github.com/gopinath87607/LOCAL-DWSIM
cd LOCAL-DWSIM
```

Build and start the desktop application:

```bash
dotnet build DWSIM.slnx
dotnet run --project ui/DWSIM.UI.Desktop.Avalonia
```

A flowsheet path on the command line opens as the first document.

If the desktop does not start on a machine without usable GPU acceleration, force software
rendering:

```bash
DWSIM_SOFTWARE_RENDER=1 dotnet run --project ui/DWSIM.UI.Desktop.Avalonia
```

The assistant server is started automatically by the desktop application and listens on
`http://localhost:5834`. The assistant configuration is kept in
`~/.config/DWSIM/assistant.json`; API keys are never stored in this repository.

## Testing

```bash
dotnet test DWSIM.slnx
```

The solution contains the upstream engine suites: linear programming, settings, thermodynamic
derivatives, IPOPT, the fluent API and the engine smoke tests, which load the compound databases,
register the property packages, and load and solve the sample flowsheets under `tests/flowsheets`.

## Repository layout

| Folder | What is in it |
|---|---|
| `engine/` | The simulator: interfaces, thermodynamics, unit operations, the flowsheet and its solver, automation and fluent APIs |
| `ui/` | The Avalonia desktop application and shared UI projects |
| `extensions/` | Extensions, including the live flowsheet bridge and the AI assistant extension |
| `tools/` | The assistant server, the MCP server, and build-time helpers |
| `external/` | Third-party source, as submodules |
| `lib/` | Managed assemblies that are not on NuGet |
| `tests/` | Test suites and their sample flowsheets |
| `packaging/` | Packaging scripts and icons |
| `docs/` | Notes and README screenshots |

The assistant server lives in `tools/DWSIM.Assistant`, the MCP server in
`tools/DWSIM.MCPServer`, and the desktop assistant UI in
`ui/DWSIM.UI.Desktop.Avalonia/AssistantChatPanel.cs`.

## Upstream

The original DWSIM remote is kept as `upstream`:

```bash
git remote add upstream https://github.com/DanWBR/dwsim10.git
git fetch upstream
```

Merging upstream changes may conflict with the LOCAL-DWSIM branding; review conflicts in the
start page, splash, About box and assistant files.

## License and credits

LOCAL-DWSIM is distributed under the **GNU General Public License version 3**, the same licence as
DWSIM. The original copyright notices, licence text and third-party acknowledgements are retained.

- Full licence: [LICENSE](LICENSE)
- Modification notice and attribution: [NOTICE.md](NOTICE.md)

### Original project

**DWSIM — Open Source Process Simulator**

Copyright 2008-2026 Daniel Wagner Oliveira de Medeiros and contributors

<https://dwsim.org> · <https://github.com/DanWBR/dwsim10>

DWSIM uses ChemSep pure-compound data, thermo and chemicals, OPEM, Reaktoro, ReoGrid and other
third-party components. Their acknowledgements and licences are listed in the About box and in
the source tree.

This program is distributed in the hope that it will be useful, but **WITHOUT ANY WARRANTY**;
without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
GNU General Public License for details.
