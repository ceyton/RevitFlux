# RevitFlux

**Connect AI assistants to Autodesk Revit through the Model Context Protocol (MCP).**

RevitFlux is a Revit add-in and an MCP server. Together they let an assistant such as Claude read a model, change it, and
document it with dedicated tools, while you stay in control of what runs.

![Version](https://img.shields.io/badge/version-0.3.0-blue)
![Revit](https://img.shields.io/badge/Revit-2024%20%7C%202025%20%7C%202026-0696D7)
![License](https://img.shields.io/badge/license-MIT-green)

---

## Why RevitFlux

- **Lean on tokens.** Only 26 core tools are listed to the assistant; the other 140+ are found with `find_tools` and run
  with `run_tool`. Results come back as compact tables. Large results are saved to a file, and the reply holds a preview.
- **Dedicated tools.** Geometry, views, crops, tags, dimensions, sketches, families, schedules, graphics overrides and
  more each have their own tool, so the assistant rarely needs to write code.
- **Clear about what happened.** Every write call reports what it changed (`modelChanges`) and any Revit warnings it
  caused (`revitWarnings`). Wrong arguments are refused before anything runs, with a suggestion for the right one.
- **Safe by default.** Destructive tools have a `dryRun` preview and ask for confirmation in Revit. Running C# scripts is
  off until you turn it on. The add-in listens on localhost only, and every request needs a per-session key.
- **Never blocks Revit.** Calls queue instead of failing, long calls can continue as background jobs, and a timeout says
  whether the tool is still running or never started.
- **A live status panel.** A small floating window shows whether RevitFlux is listening, which call is running and for how
  long, and what recent calls changed.

## How it works

```
AI assistant  ──MCP (stdio)──▶  RevitFlux.Server  ──named pipe (or TCP 127.0.0.1:8090)──▶  RevitFlux add-in  ──▶  Revit API
```

Several Revits (also different versions) can run RevitFlux at once: each serves its own pipe and announces itself in
`~/.revitflux/instances`. The server uses the only one, else the one last in front, and stays with it; `document`
(through `find_tools`) has `instances` and `use` to see and switch them.

| Component | Description |
|---|---|
| `RevitFlux.Server` | MCP server (.NET 8). Lists the core tools, checks arguments, forwards calls to Revit. |
| `RevitFlux.Plugin` | Revit add-in: ribbon tab, local socket, request queue, status panel, settings window. |
| `RevitFlux.Tools` | The Revit tools, run on Revit's main thread. |
| `RevitFlux.Core` | Shared types (.NET Standard 2.0). |
| `RevitFlux.Tests` | xUnit tests. |

## Requirements

- Windows with Autodesk Revit 2023, 2024, 2025 or 2026
- .NET SDK 8.0 or later, to build
- An MCP client, for example Claude Code or Claude Desktop

## Installation

Close Revit, then build and install for your Revit version from the repository root:

```powershell
./deploy.ps1 -RevitVersion 2026
```

This installs the add-in for the current user and the MCP server to `~/.revitflux/server`. Then register the server with
your MCP client. For Claude Code:

```powershell
claude mcp add revitflux -- "$env:USERPROFILE\.revitflux\server\RevitFlux.Server.exe"
```

Start Revit, open the **RevitFlux** ribbon tab and click **Switch** to start listening. RevitFlux is off each time Revit
starts.

To update only the MCP server while Revit stays open:

```powershell
./deploy.ps1 -ServerOnly
```

### Install with Claude Code

Paste this prompt into Claude Code and it will do the steps above for you:

```text
Install RevitFlux from https://github.com/ceyton/RevitFlux on this Windows machine.
1. Check that the .NET SDK 8.0 or later is installed; if not, stop and tell me.
2. Ask me which Revit version to install for (2024, 2025 or 2026).
3. Clone the repository into a folder I choose (default: %USERPROFILE%\source\RevitFlux).
4. Make sure Revit and RevitFlux.Server are not running. If they are, ask me to close them; do not close them yourself.
5. From the repository root run: ./deploy.ps1 -RevitVersion <version>
6. Register the MCP server:
   claude mcp add --scope user revitflux -- "%USERPROFILE%\.revitflux\server\RevitFlux.Server.exe"
7. Tell me to start Revit, open the RevitFlux tab and click Switch, then check that port 8090 is listening.
8. Tell me to restart Claude Code so the revitflux tools load, then try "get the project info".
```

## Using RevitFlux

Ask your assistant in plain language, for example:

- "List the walls on Level 1 with their type and length."
- "Tag all untagged doors in the current view."
- "Crop this section to the selected elements and export it as an image."
- "Preview deleting these elements, then delete them."

The **RevitFlux** ribbon tab has three buttons:

| Button | Action |
|---|---|
| **Switch** | Start or stop listening for the assistant. |
| **Status** | Show the floating status panel. |
| **Settings** | Open the settings window. |

## Configuration

Settings are in `~/.revitflux/settings.json` and in the Settings window.

| Setting | Default | Description |
|---|---|---|
| `Port` | `8090` | Local port the first Revit also listens on (fallback for older servers). |
| `EnableCodeExecution` | `false` | Allow the `send_code_to_revit` script tool. |
| `SkipScriptConfirmation` | `false` | Run scripts without asking in Revit. Use only on a copy of a model. |
| `ScriptFolders` | `[]` | Extra folders scripts may read and write. |

Environment variables: `REVITFLUX_PORT` overrides the port, and `REVITFLUX_HOME` moves the data folder (default
`~/.revitflux`).

## Security

- The add-in accepts connections from `127.0.0.1` only, and its named pipe from the current Windows user only.
- Each time it starts listening it makes a new random key and writes it to its file in `~/.revitflux/instances` (and to
  `~/.revitflux/session.key` when it holds the TCP port). Requests without that key are refused. Install the add-in and the server together so their versions match.
- Script execution is off by default, runs sandboxed, and asks for confirmation unless you turn that off.
- Failed calls are logged locally in `~/.revitflux/issues`. These logs can contain project data; keep them private.

## Development

```powershell
dotnet test src/RevitFlux.Tests/RevitFlux.Tests.csproj -c "Debug R24"
dotnet test src/RevitFlux.Tests/RevitFlux.Tests.csproj -c "Debug R26"
```

Build configurations are `Debug|Release R23` to `R27`: R23 and R24 target .NET Framework 4.8, R25 and R26 target .NET 8,
and R27 targets .NET 10.

To add a tool, implement `ICortexTool` in `RevitFlux.Tools` and add an `[McpServerTool]` wrapper in `RevitFlux.Server`
that returns `result.ToLean()`. Destructive tools need a `dryRun` option and a confirmation.

### Revit API notes

- Scripts compile as C# 5 on Revit 2024 and earlier (no `$""`, `?.`, `nameof`, `out var` or pattern matching) and with
  current C# on Revit 2025 and later. `BuiltInParameter` names differ between Revit versions.
- A title-block type parameter that holds an element id reads back the old id until the transaction is committed.

## Status

Version 0.3.0, early release: one version for the add-in, tools and server (`src/Directory.Build.props`). Try RevitFlux on
a copy of a model first.

| Revit | Runtime | Builds | Installed by `deploy.ps1` | Tested in Revit |
|---|---|---|---|---|
| 2023 | .NET Framework 4.8 | add-in and tools | yes | installed once by hand, not tested |
| 2024 | .NET Framework 4.8 | everything (CI) | yes | earlier releases; 0.3.0 not yet |
| 2025 | .NET 8 | add-in and tools | yes | no |
| 2026 | .NET 8 | everything (CI) | yes | earlier releases; 0.3.0 not yet |
| 2027 | .NET 10 | add-in only (tools: gbXML export does not compile) | no | no |

What "tested" covers, test by test, is in [docs/checkpoint.md](docs/checkpoint.md); timings are in
[docs/benchmarks.md](docs/benchmarks.md).

## License

MIT. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md).
