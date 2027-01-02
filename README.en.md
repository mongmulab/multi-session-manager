# AI CLI Multi-Session Manager

[한국어](README.md)

Run several Claude Code, Codex or Antigravity CLI (agy) sessions and you quickly end up with five or six terminal windows.
This app gathers them into one window with a session list. Each session has a name and a folder,
and it continues **the same conversation** after you close and reopen the app.

![Four Claude Code sessions in a 2 x 2 layout: one needs approval to create a file, one is working, one finished and shows New result, one is idle. The session list on the left shows the same status for each](docs/images/main_status_en.png)

> Windows 10 1809 or later only.

## Three things it is for

- **Compare run**: give the same instruction to Claude Code, Codex and agy, each in its own git worktree. When they finish, compare the changes and pick one. The app copies the merge command; it never commits or merges for you
- **Status at a glance**: each session shows Working, Waiting for input or Needs approval, so you see which terminal needs you. This works for Claude Code and Codex; agy shows Working and Waiting with the agy plugin on, but not Needs approval
- **Same conversation after a restart**: close the app, open it again, and each session continues its own conversation (Codex and agy after their first prompt)

![Compare run: the same instruction goes to Claude Code and Codex, each in its own worktree; when both finish, the board shows their changes and picking Claude Code shows the merge command](docs/images/compare_run.gif)

To try it, get the zip from [Releases](https://github.com/mongmulab/multi-session-manager/releases), extract it and run `MultiSessionManager.exe`. The app is not code-signed, so SmartScreen will warn you the first time; see [Install and run](#install-and-run). If you get stuck on the first try, the **First try** form in [Issues](https://github.com/mongmulab/multi-session-manager/issues/new/choose) helps most; questions go to [Discussions](https://github.com/mongmulab/multi-session-manager/discussions).

Everything else (task board, reviews by another CLI, session hand-offs, Slack, Obsidian vault) is listed below.

## Features

- Open a **Claude Code, Codex or Antigravity CLI (`agy`)** session in any folder. With more than one installed, the New button asks which one, and the list shows it. Each session runs in its own ConPTY terminal
- Status in the list and pane headers: **Working** (blue), **Waiting for input** (green), **Needs approval** (orange), **Error** (red), reported through Claude Code hooks rather than by reading the screen
- A **New** badge marks sessions that finished or started waiting while you were looking elsewhere
- 1, 2 or 4 panes with draggable dividers; window position, layout and conversations come back on restart
- Stop, restart and close. Closing never deletes Claude's conversation history
- No claude process is left behind, however the app exits
- Korean and English UI. It follows the Windows display language until you change it in Settings
- On first launch, an **environment check** shows which of Claude Code, Codex and agy are installed
- **Send feedback** from the gear button: it previews exactly what will be sent and opens a GitHub issue page. The app itself sends nothing
- Save folders you open often with **Save as preset** in the session menu; open them from the New button or the command palette without picking a folder. Remove them in Settings
- For a session in a git repository, **New session in a worktree** (session menu or palette) creates branch `msm/<name>` in `<repo>-worktrees\<name>` next to the repository and opens it with the same CLI, so several AIs can work on one repository without overwriting each other. Remove it with `git worktree remove` when done; the app never deletes it
- **View changes** in the same menu opens a separate window with the session folder's changed files and their diff, with line numbers. It does not change files, and the terminal stays usable while it is open
- Select a line in View changes (hold `Shift` for several) and a **line note** box appears below. Collect as many notes as you like, then **Send to** the session: they go into its input box with the file, line numbers and the quoted code. This works only while the session is waiting for input with nothing typed. Unsent notes survive closing the window, not closing the app
- **Send PR / CI** in the session menu reads the current branch's GitHub pull request and lets you pick failed checks (with their logs) and unresolved review comments to send to that session. **Ask for commit and PR draft** in the same window asks the agent to write the commit message and PR text. You see and can edit the text before it is sent. The app never commits, pushes or comments. Reading pull requests needs [GitHub CLI](https://cli.github.com) (`gh`), signed in
- **Scheduled runs** in the app menu send an instruction to a session at a set time, once or on chosen weekdays. They work only while the app is running; a busy session is waited for up to 30 minutes, then that run is skipped. A stopped session can be started for it. The session uses its own permission settings, so schedule only work that is fine to do while you are away
  - Pick what to compare with: **Session start** (the working tree when this session started, the default), **Last commit**, or **Default branch** (where you split from main etc.)
  - It reloads by itself when files change. F5 refreshes too
  - The session-start baseline is taken with `git stash create`, which only writes a commit object and leaves the working tree, index and stash list alone
- The **±number** in the session list is how many files changed since that session started. Changes that were there before are not counted. Click it to open View changes
- **Learn** (gear menu) collects tips, shortcuts and documentation links. Only the link to the author's site carries a utm tag saying it came from this app; the app itself sends nothing
- **Obsidian vault**: let Claude Code and Codex sessions search and read your notes, with writing set to off, read-only, inbox only, or two-way
- **Slack**: while away, get session notifications in Slack (phone included), see the list and screens, and, once turned on, instruct and approve sessions. No port forwarding; each user creates their own Slack app. Setup and commands: [docs/slack.en.md](docs/slack.en.md)

### Obsidian vault

Pick a vault folder and a mode in Settings → **Obsidian vault**. Claude Code and Codex sessions started after that get a `vault` MCP server.
The server is this same executable run with `--vault-mcp`, so there is nothing else to install, and your Claude and Codex config files are left alone.

| Mode | What the AI can do |
|---|---|
| Off | Nothing is attached |
| Read-only | `search`, `read`, `list`. The write tool is not offered |
| Inbox | The above, plus `write` under one folder (default `AI-Inbox`) |
| Two-way | `write` anywhere in the vault (create, append, overwrite) |

- The mode is enforced in three places: the **server** checks every path and refuses, the **CLI permissions** block it again (Claude gets `--disallowedTools mcp__vault__write` in read-only mode; Codex asks before each write), and the **app** shows the mode on session cards and in the status bar
- Paths outside the vault, linked (junction) folders, `.obsidian`, `.git` and `.trash` are never read or written. Only `.md` and `.txt` notes up to 1 MB are written
- Files are copied to `%LOCALAPPDATA%\MultiSessionManager\vault-backups\` before they are overwritten or appended to, and every write is logged to `vault-audit.log`
- If the vault is a git repository and commits are enabled, two-way mode first commits your own uncommitted changes, then commits the AI's change separately, so you can revert just the AI's edit
- Turn it off for one session with **Attach the vault to this session** in the session menu. Changes apply to sessions started or restarted afterwards
- agy has no launch argument for adding an MCP server, so it is attached only when the **agy plugin** is on in Settings (see "agy plugin" below)

### Differences between CLIs

| | Resume | Live status (working, needs approval) |
|---|---|---|
| Claude Code | The app picks the conversation ID and resumes with `--resume` | Yes (hooks) |
| Codex CLI | Codex does not accept an ID up front. After your first prompt the app finds the conversation Codex recorded in `~/.codex/sessions` for the same folder and binds it; later launches use `codex resume <ID>` | Yes. Codex's terminal notifications (OSC 9) report turn end and approval requests; Working starts when you type and press Enter |
| Antigravity CLI (`agy`) | agy takes no ID up front. After the first prompt the app finds the conversation agy created in the same folder after launch (`~/.gemini/antigravity-cli/conversations/<ID>.db`), binds it, and resumes with `agy --conversation <ID>`. With the agy plugin on, it binds right away to the conversation ID agy reports through its hook | With the agy plugin on: Working and Waiting. Needs approval is not shown because agy has no hook for permission requests |

- If you start two Codex sessions in the **same folder at almost the same moment**, their conversations may be bound the wrong way round. Once bound, they stay put
- A Codex session closed before any prompt has no record, so it starts a new conversation next time
- If agy is not in PATH, the default install location (`%LOCALAPPDATA%\agy\bin\agy.exe`) is checked. Start, bind and resume were tested with agy 1.5.32. agy asks whether to trust a folder the first time
- **Resume a past conversation** (new session menu) lists the conversations a CLI recorded for a folder, newest first, including ones started outside the app. Claude reads `~/.claude/projects`, Codex reads `~/.codex/sessions` (titles from `session_index.jsonl`, `codex exec` runs left out), and agy filters conversation files by their workspace and takes titles from `agy conversations list`, which takes about 10 seconds. Conversations already in the list are left out
- Gemini CLI support was removed in 0.9; use Antigravity CLI (agy) instead. Saved Gemini sessions become agy sessions and start a new conversation next time, since the two CLIs do not share conversation IDs

### agy plugin

agy does not take hooks or MCP servers per session the way Claude does (`--settings` rejects hooks and mcpServers too). Turning on **Settings → Antigravity CLI (agy)** creates one folder of the app's own in agy's global plugin folder. The app also asks once when you create your first agy session.

```
%USERPROFILE%\.gemini\config\plugins\multi-session-manager\
  plugin.json       name tag
  hooks.json        reports SessionStart, PreInvocation, PostToolUse and Stop to the app
  mcp_config.json   vault server (the app exe with --vault-mcp-env)
```

- Per-session values (hook address, vault folder and mode) are passed in environment variables when the app starts agy. Outside the app those variables are missing, so the hook only returns `{}` and the vault server offers no tools
- `PreToolUse` is not hooked: agy reads a reply without a decision as "allow", which could skip your permission prompts
- Hooks reach the app (127.0.0.1) through the `curl.exe` that ships with Windows
- Your own `hooks.json` and `mcp_config.json` are not changed. Turning the setting off deletes only the folder above
- Tested with agy 1.6.1: status (Working → Waiting), binding by conversation ID, vault reads, and running agy outside the app

## Install and run

### Download

Get `MultiSessionManager-<version>-win-x64.zip` from [Releases](https://github.com/mongmulab/multi-session-manager/releases), extract it anywhere and run `MultiSessionManager.exe`. No .NET install is needed.

- The executable is not code-signed, so Windows SmartScreen may stop it the first time as an "unknown publisher". Choose **More info → Run anyway**. Check the zip against the SHA256 in the release notes first (`Get-FileHash <zip>`)
- **Check for updates** in the gear menu looks for a new version. Turn on "Check for a new version at startup" in Settings to ask GitHub for the latest release at each start (off by default). The app never downloads or replaces itself; extract the new zip over the same folder and your sessions and settings are kept

### Build from source

| You need | Check |
|---|---|
| At least one of Claude Code, Codex, agy (in PATH, or set its path in Settings) | `claude --version` / `codex --version` / `agy --version` |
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
| Open a session | **New session** or `Ctrl+Shift+T`, pick a CLI if you have several, then pick a folder |
| Find and run anything | `Ctrl+Shift+P` **command palette**: type a session name, folder or command and press Enter. Works while typing in a terminal |
| Find a session | The search box above the list, or `Ctrl+F` in the list. Filters by name, folder, CLI and status |
| Rename | Double-click, `F2`, or **Rename** |
| Copy / paste | Select text then `Ctrl+C`, `Ctrl+Shift+C` or right-click (with no selection, `Ctrl+C` goes to Claude). Text selected with the mouse in Claude's fullscreen view is copied too. Paste with `Ctrl+V`, `Ctrl+Shift+V`, or right-click with no selection |
| New line | `Shift+Enter` (Claude, Codex and agy insert a line break instead of sending) |
| Insert a file path | Drag files from Explorer onto a terminal pane. Paths with spaces are quoted |
| Usage | Turn on **Usage** in settings to show each CLI's limits (5-hour and weekly) at the bottom. Hover to see when each value came in and when the limits reset. Values older than 30 minutes are dimmed, and a limit that has reset shows `?`. Codex shares its limits with ChatGPT but only the value from Codex's own runs is read; agy shows Antigravity limits, counted apart from the Gemini website. With **Avoid handing work to a CLI that has used** (90% by default) in the same place, a CLI over that line gets no handed-off work: reviews leave that reviewer out (if another remains), task chains stop before that step, session hand-offs are refused, and the compare run window opens with it unchecked |
| Tray | Minimizing hides the window to the notification area. Click the icon to bring it back; right-click to jump to a session or quit. An orange dot means a session is waiting for you |
| Ask for review | From the session menu, **Ask another agent to review** has another CLI review this session's changes read-only. Pick one or more reviewers in settings: Codex, agy, Claude (findings are merged, and findings on the same spot become one line tagged with everyone who raised them). Pick findings in the result window and send them back to the session. Settings can make it semi-auto (review after each turn), and each session can run an auto loop (review → fix → review again). Limits and stop rules live under **Ask another agent to review** in settings. Turning on **Let agents request reviews** there gives the agent in each session an MCP tool to request a review itself and read the findings (confirmed each time, limited per hour) |
| Hand work to another session | Turn on **Let agents hand work to other sessions** in settings. The agent in a session can then list the open sessions (list_sessions), type a request into another session's prompt (ask_session) and get the answer that session sends back with answer_request (get_answer). For example, a Claude session can implement a change and ask a Codex session to write the tests. A request goes in only while the other session waits for input, and it shows up on that session's screen. You confirm each hand-off by default, and there is an hourly limit |
| Task chain | In the app menu or the command palette, **Task chain…** lets you pick a session and an instruction for each step. When one session's turn ends, the next instruction goes to the next session (for example implement → write tests → docs). The result a step sends with answer_request is added to the next instruction. Chains can be saved and run again. Click "Chain 2/3" in the status bar to stop |
| Task board · split the work | **Task board…** in the app menu or the command palette is a task list every session shares. In sessions started with **Let agents hand work to other sessions** on, agents add tasks (board_add) and hand them to other sessions (board_assign); when a session answers with answer_request, the task becomes done with the answer as its result (board_list waits and collects). Under **Split the work** at the bottom, write a goal and pick a session: it splits the goal into tasks, hands them out, and sums up the results. "Board N" in the status bar shows open tasks; in Slack, send `board`. With **Let the task board make a worktree and a new session per task** on in settings, a file-editing task gets its own worktree next to the assigning session's repository (branch `msm/board-...`) and a new CLI session (up to 4 at once), so parallel edits never overwrite each other; each session commits on its own branch. In the board window, pick a task to show its changes, copy the merge command, or remove its worktree. Save a **verify command** per repository in the board window (for example `dotnet test`): after the assigned session answers, the app runs it in the task's folder and the task is done only when it passes. On failure the task goes back to the same session with the end of the output (0 to 5 times in settings, 2 by default), then it is blocked. Agents can add a command per task with `verify` on `board_add`, but it never replaces the repository command. When tasks depend on each other, list the earlier ones in `after` on `board_add`. Assigning a task whose earlier tasks are unfinished queues it, and the app hands it over once they are done and the session is free (with `wait`, work also lines up for a busy session). The confirmation shows once, when the task is queued. A task whose turn ended without an answer stays "unconfirmed" and does not release later tasks (if a later task is queued, the same session is asked for its answer once); confirm it with **Mark done** in the board window. The board keeps each task's time and tokens (counted from the Claude or Codex conversation log). Done, blocked, hand-back and all-done notices go to Slack (can be turned off), and blocked and all-done notices arrive as Windows notifications while you are away. **Merge finished tasks** in the board window merges the branches of confirmed finished tasks into the repository's current branch, in `after` order. It lists the tasks and the verify command and asks first. It does not start if the repository has uncommitted changes; on a conflict it aborts that merge and can hand the conflict to the session that did the task. If the repository verify command fails after merging, it asks whether to undo; if it passes, it offers to remove the merged worktrees. Agents never merge. With a **token limit per task** set in settings (input + output, 100,000 to 5,000,000), the app counts each running task's tokens every minute, shows them on the board, and when a task goes over, stops that session's turn (Esc) and blocks the task (the limit is also written in the request; agy cannot be counted and is not checked). In Slack, `board retry t-…` · `board done t-…` or the buttons on a blocked notice hand a blocked task back or mark it done (when instructing is on). **Report** in the board window saves each task's status, session, branch, check, time, tokens and result as one Markdown page (in `reports` next to the board file) and copies it; the app also saves one when every open task is finished. **Sets** are task sets you reuse: **Save board as set** stores the tasks on the board (title, detail, verify command, order) under a name, and **Put on board** adds them back with new ids and fills the goal box asking to hand them out |
| Compare run | Select a session in a repository, then **Compare run…** in the app menu or the command palette. Pick an instruction and two or more CLIs: each gets its own worktree (a new branch) and starts with the same instruction. Add a **verify command** (for example `dotnet test`) and the app runs it in each worktree as its CLI finishes and shows on the board whether it passed; you can change it there and run it again. The board also shows the time taken, lines added and removed, and tokens (Claude and Codex). When all finish, run a **cross review** (the other CLIs review each contestant read-only), compare the changes and pick one. Picking closes the other sessions and copies the merge command to the clipboard. The app does not commit, merge or delete worktrees |
| Notifications | When you aren't looking, a Windows notification tells you a session finished, needs approval, or hit an error. Click it to go to that session. Turn them off, or only the "finished" ones, under **Tray and notifications** in settings |
| Split the screen | **1 / 2 / 4 panes** or `Ctrl+Alt+1` · `2` · `4` |
| Settings | Gear button → **Settings…** or `Ctrl+,` |
| Slack | **Slack connection…** in the app menu or the command palette: enter your Slack app's tokens and your member ID. DM the bot `list` or `show 2`; with instructing turned on, also `send 2 <text>`, `yes`, `no`, `pick 1`, `stop 2`. See [docs/slack.en.md](docs/slack.en.md) |
| Report a problem | Gear button → **Send feedback…** |

While you are in the app, a session that starts waiting for approval or hits an error shows a notice at the bottom right of the terminal for 8 seconds; click it to jump there. When you are in another app, the taskbar button flashes instead.

## Where things are stored

| What | Where |
|---|---|
| Session list, layout, window position | `%APPDATA%\MultiSessionManager\sessions.json` (movable from the status bar) |
| App settings | `%LOCALAPPDATA%\MultiSessionManager\settings.json` |
| Task board | `%LOCALAPPDATA%\MultiSessionManager\board.json` (`MSM_BOARD_FILE` overrides it) |
| Slack tokens | Windows Credential Manager, `MultiSessionManager:…`; never in settings files or logs |
| Vault write log and backups | `%LOCALAPPDATA%\MultiSessionManager\vault-audit.log`, `vault-backups\` |
| Logs (timings and errors only, never conversation content) | `%LOCALAPPDATA%\MultiSessionManager\logs\` |
| Conversations | Kept by Claude Code itself in `~/.claude/projects/`; the app only remembers the session ID |

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

MIT. This is not an official Anthropic tool.
