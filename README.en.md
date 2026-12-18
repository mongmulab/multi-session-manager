# AI CLI Multi-Session Manager

[한국어](README.md)

Run several Claude Code sessions and you quickly end up with five or six terminal windows.
This app gathers them into one window with a session list. Each session has a name and a folder,
and it continues **the same conversation** after you close and reopen the app.

![Four sessions in a 2 x 2 layout; one is asking for permission and shows "Needs approval" in the list](docs/images/main_status.png)

> Windows 10 1809 or later only. Codex and Gemini CLI support is planned.

## Features

- Open a Claude Code session in any folder. Each session runs in its own ConPTY terminal
- Status in the list and pane headers: **Working** (blue), **Waiting for input** (green), **Needs approval** (orange), **Error** (red), reported through Claude Code hooks rather than by reading the screen
- A **New** badge marks sessions that finished or started waiting while you were looking elsewhere
- 1, 2 or 4 panes with draggable dividers; window position, layout and conversations come back on restart
- Stop, restart and close. Closing never deletes Claude's conversation history
- No claude process is left behind, however the app exits
- Korean and English UI. It follows the Windows display language until you change it in Settings
- On first launch, an **environment check** shows which of Claude Code, Codex and Gemini CLI are installed
- **Send feedback** from the gear button: it previews exactly what will be sent and opens a GitHub issue page. The app itself sends nothing

## Install and run

| You need | Check |
|---|---|
| Claude Code (`claude` in PATH, or set its path in Settings) | `claude --version` |
| .NET 9 SDK | `dotnet --list-sdks` |
| WebView2 runtime (built into Windows 11) | |

```powershell
git clone https://github.com/mongmulab/multi-session-manager.git
cd multi-session-manager
dotnet run --project src/MultiSessionManager
```

A single-file build: `dotnet publish src/MultiSessionManager -p:PublishProfile=win-x64`.

## Usage

| To | Do |
|---|---|
| Open a session | **New session** or `Ctrl+Shift+T`, then pick a folder |
| Rename | Double-click, `F2`, or **Rename** |
| Copy / paste | Select text then `Ctrl+C` (with no selection, `Ctrl+C` goes to Claude) / `Ctrl+V` |
| Split the screen | **1 / 2 / 4 panes** or `Ctrl+Alt+1` · `2` · `4` |
| Settings | Gear button → **Settings…** or `Ctrl+,` |
| Report a problem | Gear button → **Send feedback…** |

## Where things are stored

| What | Where |
|---|---|
| Session list, layout, window position | `%APPDATA%\MultiSessionManager\sessions.json` (movable from the status bar) |
| App settings | `%LOCALAPPDATA%\MultiSessionManager\settings.json` |
| Logs (timings and errors only, never conversation content) | `%LOCALAPPDATA%\MultiSessionManager\logs\` |
| Conversations | Kept by Claude Code itself in `~/.claude/projects/`; the app only remembers the session ID |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

MIT. This is not an official Anthropic tool.
