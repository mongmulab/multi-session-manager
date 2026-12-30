# Managing sessions from Slack

[한국어](slack.md)

When you are away from the PC, Slack (including the phone app) tells you about your sessions, shows their state and screen, and lets you instruct and approve them.

- The PC opens the connection to Slack (Socket Mode). No port forwarding, public address or server is needed
- It works only while the session manager is running
- **Each user creates their own Slack app** in their own workspace. There is no shared app handing out tokens

## Once: create your Slack app

Open **Slack connection…** from the app menu or the command palette.

1. **Open Slack apps** → **Create New App** → **From a manifest** (or **Paste a manifest**) → pick a workspace
2. Click **Copy manifest** in the window, paste it into Slack's manifest box (JSON), then **Create**
3. **Install to Workspace**, then put the **Bot User OAuth Token** (`xoxb-…`) from **OAuth & Permissions** in the **bot token** box
4. Under **Basic Information → App-Level Tokens → Generate Token**, create a token with `connections:write` and put it (`xapp-…`) in the **app token** box
5. In Slack, your profile → **⋮** → **Copy member ID** (`U…`) goes in the **member ID** box
6. Check **Turn on the Slack connection** and click **Test connection**. The bot sends you a test message

The manifest asks only for `chat:write`, `im:history`, `im:write` and the `message.im` event. Channel messages are not read. Interactivity is on so buttons can be pressed (they arrive over Socket Mode, so no URL is needed).

**If you created the app with 0.16**, buttons won't work. Paste a freshly copied manifest under **App Manifest** in your Slack app's settings and save. The tokens stay the same.

From then on, send commands in your direct messages with the bot (Session Manager) under **Apps** in Slack.

## Notifications

| When | What you get |
|---|---|
| A session is waiting for approval | 🙋 icon, session name, CLI and folder, the last screen, and the commands to answer |
| A session hits an error | ❌ icon and the last screen |
| A turn finishes (turn on in settings) | ✅ icon and the last screen |
| A task board task is done (0.21, can be turned off) | ✅ task id and title, the start of the answer, the check result, the session and branch |
| A task board task is blocked | ⛔ task id and title and why (the end of the output if a check failed, the tokens used at the token limit). With instructing on, **Hand back** and **Mark done** buttons (0.22) |
| A failed check hands the task back to the same session | 🔁 which try and the end of the failed output |
| The app hands over a queued task | ▶️ the task and the session |
| Every open task on the board is finished | 🏁 how many are done and blocked (once) |

- By default they are sent only while you are not looking at the app. **Send even while I'm looking at the app** changes that
- Anything on the screen that looks like a secret (tokens, keys) is masked
- Turn task board notifications off with **Notify when a task board task finishes or is blocked** in the Slack connection window. Even without Slack, blocked tasks and "all done" arrive as Windows notifications while you are away (click to open the task board)
- The reply to `board` also has **Hand back** and **Mark done** buttons for each blocked or unconfirmed task (up to 5). These buttons and `board retry` · `board done` work only when instructing is on in the Slack connection window, within the 10-minute limit, like session commands. Merging is never done from Slack (only in the app's task board window)

## Commands

Send them to the bot in a direct message. The number is the one `list` shows; a session name works too.

### Looking (always on)

| Send | Does |
|---|---|
| `list` | Session number, name, CLI and state (🔵 working · 🟢 waiting for input · 🟠 needs approval · 🔴 error · ⚪ off) |
| `show 2` · `show planner` | That session's last screen |
| `help` | The command list |

### Instructing and approving (turn on in settings)

Turn on **Instruct and approve sessions from Slack** in the Slack connection window. It is off by default.

| Send | Does |
|---|---|
| `send 2 run the tests and tell me the result` | Types the text into session 2 and presses Enter. Several lines are fine |
| `yes` · `no` | Answers the session waiting for approval (Enter · Esc). With more than one waiting, add the number: `yes 2` |
| `pick 2` · `pick 1 3` | Picks a numbered option on the approval screen, e.g. Claude's "2. Don't ask again" |
| `stop 2` | Stops what the session is doing (Esc) |
| `board retry t-1a2b` | Hands a blocked or unconfirmed task back to the session that did it (with why it stopped; time and tokens start over. 0.22) |
| `board done t-1a2b` | Marks a blocked or unconfirmed task done; queued tasks after it continue (0.22) |

After typing, the bot replies with the end of the screen a moment later, and a ✅ notification arrives when the work is done.
Korean commands work too: `목록` · `보기` · `도움` · `보내기` · `승인` · `거절` · `선택` · `중지`.

### Buttons

With instructing turned on, approval notices get **[Approve] [Pick 2] [Deny]** buttons, so you can answer without typing.

- After a press, the buttons are removed from that notice and "Pressed: Approve" is left, so the same notice can't be answered twice
- Buttons point at the session itself, not its number, so they still reach the right session if the order changes
- Questions about plain-word instructions get **[Send] [Cancel]** buttons. Pressing a button from an earlier question sends nothing
- The same rules as messages apply (configured member, direct message, recent, per-10-minute limit)
- To go without buttons, turn off **Add buttons to approval notices and questions** in the Slack connection window

### Plain words

Messages that are not in command form are understood when they include a session name (or folder name, or `session 3` / `#3`). No AI is called; only the words are matched.

| You send | Understood as |
|---|---|
| `how is planner doing` | `show` (shown right away) |
| `what's everyone doing?` · `sessions` | `list` |
| `approve` · `#3 deny` · `stop planner` | `yes` · `no` · `stop` (when instructing is on) |
| `session 2: run the tests and summarize` | `send` — **asked back first, not typed in** |

- The reply ends with "Understood as: `show 1`", so you can use the command directly next time
- For anything that would type text into a session, the bot shows which session and what text, and sends it only if you reply `yes` within 2 minutes. `no` or any other message cancels
- When the message starts with the session name, the name (and a following `:`) is removed. Otherwise the whole message is sent
- Two sessions with the same name can't be told apart; use the number. A long message is treated as an instruction even if it contains a word like `approve`

## Safety

- Only direct messages from the configured member ID are accepted. Channels and other people are ignored
- Instructing and approving must be turned on, and the setting explains the risk. If you lose your phone or Slack account, turn it off there or click **Forget tokens**
- Instructions that arrive more than 2 minutes late are not carried out, so old messages don't run after a reconnect
- Up to 30 instructions per 10 minutes, 4,000 characters each
- Text is not typed into a session that is waiting for approval (you are told to answer with yes or no), or into one whose prompt has unsent text typed on the PC
- Control characters are removed, and Slack's `&gt;`, `&amp;` and link formatting are turned back into the original text
- Work sent from Slack shows in the app's status bar. The log records only the kind of command and the session, never the text

## Where things are stored

| What | Where |
|---|---|
| App token and bot token | Windows Credential Manager, `MultiSessionManager:…`. Never in settings files or logs |
| Member ID and switches | `%LOCALAPPDATA%\MultiSessionManager\settings.json` |

## Troubleshooting

| Symptom | Check |
|---|---|
| Test reports an app token error | Socket Mode is on (it is when created from the manifest) and the app token has `connections:write` |
| Bot token error | The app is installed to the workspace and you entered the `xoxb-` token |
| Slack says you can't message the bot | In the app's **App Home**, turn on "Allow users to send…" under Messages Tab |
| Pressing a button shows that the app isn't configured | Paste the manifest under App Manifest again (turns on Interactivity) |
| No reply to commands | The app is running, the Slack connection window shows "Connected", and you are the configured member |
| Reply says the commands are off | Turn on instructing and approving |
