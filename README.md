# AI CLI 멀티 세션 매니저

[English](README.en.md)

Claude Code · Codex · Antigravity CLI(agy) 를 여러 개 띄우면 PowerShell 창이 금방 대여섯 개가 됩니다.
어느 창이 어느 폴더였는지, 어제 하던 대화가 어느 것이었는지 찾다 보면 작업보다 창 정리에 시간이 더 갑니다.

이 프로그램은 그 창들을 한 화면의 세션 목록으로 모읍니다.
세션마다 이름과 폴더가 붙고, 앱을 껐다 켜도 세션마다 **같은 대화로** 이어집니다.

![세션 넷을 4칸으로 띄운 화면. 왼쪽은 두 줄 세션 목록, 칸마다 탭 모양 머리와 다시 시작 · 멈추기 단추가 있다](docs/images/main_status.png)

> 지금은 0.10.0 입니다. Codex · Antigravity CLI(agy), Claude · Codex · agy 상태 표시(agy 는 플러그인을 켜면), 이전 대화 이어 열기, 파일 끌어다 놓기, 하단 사용량 표시, 트레이로 접기와 세션별 Windows 알림, 명령 팔레트, Obsidian vault 연결, 프리셋, 작업 트리 세션, 변경 보기까지 들어 있습니다. Gemini CLI 연결은 0.9 부터 뺐습니다. Windows 10 1809 이상, Windows 전용입니다.

## 할 수 있는 것

- 폴더를 골라 **Claude Code · Codex · Antigravity CLI(`agy`)** 세션을 엽니다. 이 PC 에 둘 이상 있으면 새 세션 단추가 어느 CLI 로 열지 묻고, 목록에 CLI 이름이 붙습니다
- 세션 이름은 폴더 이름으로 시작하고 언제든 바꿀 수 있습니다
- 세션마다 독립된 터미널(ConPTY)이 붙어 입출력이 섞이지 않습니다
- 목록과 칸 머리에 세션 상태가 뜹니다. **작업 중**(파랑) · **입력 대기**(초록) · **확인 필요**(주황, 권한을 묻는 중) · **오류**(빨강)
- 보고 있지 않던 세션이 일을 끝내거나 답을 기다리게 되면 목록에 **새 결과** 가 붙습니다. 그 세션을 보면 지워집니다
- 화면을 1·2·4칸으로 나눠 세션 여러 개를 한 번에 봅니다. 칸막이는 끌어서 넓히고 좁힐 수 있습니다
- 앱을 다시 켜면 창 위치·크기·최대화, 칸 배치와 칸막이 위치가 그대로 돌아오고, 보이는 세션은 이전 대화로 이어서 뜹니다
- 저장한 창 위치가 지금 화면 밖이면(모니터를 뺀 경우) 보이는 곳으로 옮겨 띄웁니다
- 중지 · 다시 시작 · 닫기. 닫아도 Claude 쪽 대화 기록은 지우지 않습니다
- 앱을 닫으면 Claude 를 사용자가 나가는 것과 같은 길(Ctrl+C)로 끝냅니다. 그래서 Claude 의 SessionEnd 훅도 돕니다
- 앱이 어떻게 끝나든(강제 종료 포함) 띄운 claude 프로세스가 남지 않습니다
- 화면은 한국어와 영어를 지원합니다. 처음에는 Windows 표시 언어를 따르고, 설정에서 바꿀 수 있습니다
- 처음 켜면 **환경 점검** 창이 이 PC 의 Claude Code · Codex · agy 설치 여부와 버전을 보여 줍니다
- 상태줄의 톱니 단추에서 설정 · 환경 점검 · **피드백 보내기**를 엽니다. 피드백은 보낼 내용을 미리 보여 준 뒤 GitHub 이슈 작성 화면을 엽니다
- 자주 여는 폴더는 세션 메뉴의 **프리셋으로 저장** 으로 남겨, 새 세션 단추 · 명령 팔레트에서 폴더를 고르지 않고 엽니다. 설정에서 지웁니다
- git 저장소에서 연 세션은 세션 메뉴 · 명령 팔레트의 **작업 트리로 새 세션** 으로, 저장소 옆 `<저장소>-worktrees\<이름>` 에 브랜치 `msm/<이름>` 을 만들어 같은 CLI 로 엽니다. AI 여럿이 한 저장소에서 서로의 변경을 덮지 않습니다. 다 쓴 폴더는 `git worktree remove` 로 지웁니다(앱은 지우지 않습니다)
- 같은 메뉴의 **변경 보기** 는 세션 폴더의 바뀐 파일과 diff(줄 번호 포함)를 별도 창에 표시합니다. 읽기 전용이고, 창을 띄운 채 터미널을 계속 사용할 수 있습니다
  - 비교 기준을 고릅니다: **세션 시작**(이 세션을 시작한 때의 작업 트리, 기본) · **마지막 커밋** · **기본 브랜치**(main 등과 갈라진 곳)
  - 파일이 바뀌면 자동으로 다시 읽습니다. F5 로 직접 새로 고칠 수도 있습니다
  - 세션 시작 기준은 `git stash create` 로 찍습니다. 커밋 객체만 만들고 작업 트리 · 스테이지 · 스태시 목록은 바꾸지 않습니다
- 세션 목록의 **±숫자** 는 그 세션을 시작한 뒤 바뀐 파일 수입니다. 시작 전부터 있던 변경은 세지 않고, 누르면 변경 보기가 열립니다
- 톱니 메뉴의 **배우기** 창에 요령 · 단축키 · 문서 링크를 모았습니다. 만든 사람 사이트로 가는 링크에만 이 앱에서 왔다는 utm 표시가 붙고, 앱이 따로 보내는 것은 없습니다
- **Obsidian vault 연결**: Claude Code · Codex 세션이 vault 의 노트를 찾고 읽게 합니다. 쓰기는 끔 · 읽기 전용 · 받은 편지함 · 양방향 중에 고릅니다(아래 참고)

### Obsidian vault 연결

설정 → **Obsidian vault** 에서 vault 폴더와 모드를 고르면, 그 뒤에 띄우는 Claude Code · Codex 세션에 vault MCP 서버(`vault`)가 붙습니다.
서버는 이 앱 실행 파일이 `--vault-mcp` 인자로 겸하므로 따로 설치할 것이 없고, 사용자의 Claude · Codex 설정 파일도 고치지 않습니다.

| 모드 | AI 가 할 수 있는 것 |
|---|---|
| 끔 | 붙이지 않습니다 |
| 읽기 전용 | `search` · `read` · `list` 만. 쓰기 도구를 내놓지 않습니다 |
| 받은 편지함 | 위에 더해 정한 폴더(기본 `AI-Inbox`) 아래에만 `write` |
| 양방향 | vault 어디든 `write`(만들기 · 덧붙이기 · 덮어쓰기) |

- 모드는 세 곳에서 지킵니다. **서버**가 경로와 모드를 검사해 거절하고, **CLI 권한**으로 한 번 더 막고(Claude 읽기 전용이면 `--disallowedTools mcp__vault__write`, Codex 는 쓰기마다 승인을 묻습니다), **앱**이 세션 카드와 상태줄에 지금 모드를 띄웁니다
- vault 밖 경로 · 정션(링크) 폴더 · `.obsidian` · `.git` · `.trash` 는 읽지도 쓰지도 않습니다. 쓰기는 `.md` · `.txt` 만, 한 번에 1MB 까지입니다
- 덮어쓰거나 덧붙이기 전 파일은 `%LOCALAPPDATA%\MultiSessionManager\vault-backups\` 에 남기고, 모든 쓰기를 `vault-audit.log` 에 적습니다
- vault 가 git 저장소이고 "커밋 남기기"를 켜 두면, 양방향 모드에서 쓰기 전에 사용자의 커밋 안 한 변경을 먼저 한 번 커밋하고 AI 의 변경을 따로 커밋합니다. 그래서 AI 가 바꾼 것만 되돌릴 수 있습니다
- 세션 메뉴의 **이 세션에 vault 붙이기** 로 세션마다 끌 수 있습니다. 바꾼 설정은 새로 띄우는(다시 시작하는) 세션부터 적용됩니다
- agy 는 시작 인자로 MCP 서버를 더할 수 없어, 설정의 **agy 플러그인**을 켜야 붙습니다(아래 "agy 플러그인")

### CLI 별 차이

| | 이어 가기 | 상태 표시(작업 중·확인 필요) |
|---|---|---|
| Claude Code | 앱이 대화 ID 를 정해 넘기고 `--resume` 으로 이어 갑니다 | 됩니다(Hook) |
| Codex CLI | Codex 는 ID 를 미리 받지 않습니다. 첫 질문 뒤 Codex 가 남긴 기록(`~/.codex/sessions`)에서 같은 폴더·띄운 뒤에 생긴 대화를 찾아 묶고, 다음부터 `codex resume <ID>` 로 이어 갑니다 | 됩니다. Codex 의 터미널 알림(OSC 9)으로 턴 끝 · 승인 요청을 받고, 작업 중은 글을 치고 Enter 를 누른 때로 봅니다 |
| Antigravity CLI(`agy`) | ID 를 미리 받지 않습니다. 첫 질문 뒤 agy 가 남긴 대화(`~/.gemini/antigravity-cli/conversations/<ID>.db`)에서 같은 폴더·띄운 뒤에 생긴 것을 찾아 묶고, 다음부터 `agy --conversation <ID>` 로 이어 갑니다. agy 플러그인을 켜면 agy 가 Hook 으로 알려 주는 대화 ID 로 바로 묶습니다 | agy 플러그인을 켜면 작업 중 · 입력 대기. 확인 필요(권한 요청)는 agy 가 알려 주는 Hook 이 없어 보이지 않습니다 |

- Codex 세션 둘을 **같은 폴더에서 거의 동시에** 처음 띄우면 두 대화가 서로 바뀌어 묶일 수 있습니다. 묶은 뒤에는 바뀌지 않습니다
- Codex 세션에서 아무것도 묻지 않고 닫으면 기록이 없어 다음에 새 대화로 시작합니다
- agy 는 PATH 에 없으면 설치 기본 위치(`%LOCALAPPDATA%\agy\bin\agy.exe`)도 찾습니다. agy 1.5.32 로 처음 띄우기 · 묶기 · 이어 가기를 확인했습니다. 처음 여는 폴더는 agy 가 신뢰 여부를 묻습니다
- **이전 대화 이어 열기**의 목록은 CLI 가 남긴 기록에서 읽습니다. Claude 는 `~/.claude/projects`, Codex 는 `~/.codex/sessions`(제목은 `session_index.jsonl`, `codex exec` 기록은 뺍니다), agy 는 대화 파일에 적힌 작업 폴더로 골라내고 제목은 `agy conversations list` 에서 붙입니다. agy 는 이 답이 오는 데 10초쯤 걸립니다. 이미 목록에 있는 대화는 빼고 보여 줍니다
- 하단 사용량 표시(설정에서 켬): Claude 는 상태줄로 받습니다. 앱에서 띄운 Claude 세션의 상태줄을 작은 PowerShell 스크립트가 중계하고, 원래 쓰던 상태줄은 Claude 가 고른 셸(Git Bash · PowerShell)로 그대로 돌려 보여 줍니다. 값은 구독 계정에서 세션의 첫 답 뒤에 나옵니다. Codex 는 세션 기록 파일, agy 는 `agy usage` 로 읽습니다
- Windows 알림은 상태를 알려 주는 세션(Claude · Codex · agy 플러그인)만 띄웁니다. agy 는 확인 필요를 알리는 Hook 이 없어 작업 완료만 옵니다. 알림은 Windows 의 알림 영역 알림을 쓰고, 방해 금지 모드에서는 Windows 가 미룹니다
- 0.9 부터 Gemini CLI 연결은 뺐습니다. Google 쪽 CLI 는 Antigravity CLI(agy) 로 씁니다. 예전 목록의 Gemini 세션은 agy 세션으로 바뀌고, 두 CLI 의 대화 ID 가 서로 통하지 않아 다음에 띄우면 새 대화로 시작합니다

### agy 플러그인

agy 는 Claude 처럼 세션마다 Hook 이나 MCP 서버를 인자로 받지 않습니다(`--settings` 도 hooks · mcpServers 를 받지 않습니다). 그래서 **설정 → Antigravity CLI(agy)** 를 켜면 agy 의 전역 플러그인 폴더에 이 앱 몫의 폴더 하나를 만듭니다. agy 세션을 처음 만들 때도 한 번 묻습니다.

```
%USERPROFILE%\.gemini\config\plugins\multi-session-manager\
  plugin.json       이름표
  hooks.json        SessionStart · PreInvocation · PostToolUse · Stop 을 앱에 알림
  mcp_config.json   vault 서버(앱 exe --vault-mcp-env)
```

- 세션마다 다른 값(Hook 주소, vault 폴더 · 모드)은 앱이 agy 를 띄울 때 환경 변수로 넘깁니다. 앱 밖에서 agy 를 쓰면 그 변수가 없어서 Hook 은 `{}` 만 돌려주고 vault 서버는 도구를 내놓지 않습니다
- `PreToolUse` 는 걸지 않습니다. agy 는 이 Hook 의 답에 결정이 없으면 "허용" 으로 읽어, 사용자가 정한 권한 확인을 건너뛸 수 있기 때문입니다
- Hook 은 Windows 에 들어 있는 `curl.exe` 로 앱(127.0.0.1)에 보냅니다
- 사용자의 `hooks.json` · `mcp_config.json` 은 고치지 않습니다. 설정에서 끄면 위 폴더만 지웁니다
- agy 1.6.1 로 확인했습니다: 상태(작업 중 → 입력 대기), 대화 ID 묶기, vault 읽기, 앱 밖 실행

## 설치와 실행

### 받아서 쓰기

[릴리스](https://github.com/mongmulab/multi-session-manager/releases) 에서 `MultiSessionManager-<버전>-win-x64.zip` 을 받아 아무 폴더에 풀고 `MultiSessionManager.exe` 를 켭니다. .NET 은 따로 설치하지 않아도 됩니다.

- 실행 파일에 코드 서명이 없어 처음 켤 때 Windows SmartScreen 이 "알 수 없는 게시자" 로 막을 수 있습니다. **추가 정보 → 실행** 으로 엽니다. 받은 zip 이 릴리스에 적힌 SHA256 과 같은지 먼저 확인하세요(`Get-FileHash <zip>`)
- 새 버전은 톱니 메뉴의 **새 버전 확인** 으로 봅니다. 설정에서 "켤 때 새 버전이 있는지 확인" 을 켜면 시작할 때 GitHub 에 최근 릴리스만 묻습니다(기본은 꺼짐). 앱이 직접 내려받거나 바꾸지는 않습니다. 새 zip 을 같은 폴더에 덮어 풀면 되고, 세션 목록과 설정은 그대로 남습니다

### 소스에서 빌드

필요한 것은 세 가지입니다.

| 준비물 | 확인 방법 |
|---|---|
| Claude Code · Codex · agy 중 하나 이상(PATH 에 있거나 설정에서 경로 지정) | `claude --version` · `codex --version` · `agy --version` |
| .NET 9 SDK | `dotnet --list-sdks` |
| WebView2 런타임 (Windows 11 은 기본 설치) | 없으면 첫 실행 때 상태줄에 안내가 뜹니다 |

```powershell
git clone https://github.com/mongmulab/multi-session-manager.git
cd multi-session-manager
dotnet run --project src/MultiSessionManager
```

시험은 `dotnet test` 로 돌립니다. 실제 ConPTY 를 띄우는 시험이 들어 있어 Windows 에서만 돕니다.

실행 파일 하나로 쓰려면 단일 파일로 게시합니다. .NET 을 따로 설치하지 않아도 되고, 측정한 PC 에서는 일반 빌드보다 앱이 2~3배 빨리 떴습니다.

```powershell
dotnet publish src/MultiSessionManager -p:PublishProfile=win-x64   # → publish\win-x64\MultiSessionManager.exe (약 130MB)
```

## 쓰는 법

| 하고 싶은 것 | 방법 |
|---|---|
| 새 세션 | **[+ 새 세션]** 또는 `Ctrl+Shift+T` → (CLI 가 여럿이면 고르기) → 폴더 선택 |
| 무엇이든 찾아 실행 | `Ctrl+Shift+P` **명령 팔레트**. 세션 이름·폴더나 명령 이름을 치고 Enter. 한글은 초성으로도 찾습니다(`ㅅㅅ` → 새 세션). 터미널을 쓰는 중에도 됩니다 |
| 세션 찾기 | 목록 위 찾기 칸, 또는 목록에서 `Ctrl+F`. 이름·폴더·CLI·상태로 거릅니다. Enter 는 첫 세션으로 갑니다 |
| 이름 바꾸기 | 목록에서 더블클릭, `F2`, 또는 **[이름 변경]** |
| 복사 | 글자를 드래그한 뒤 `Ctrl+C`(또는 `Ctrl+Shift+C` · 오른쪽 클릭). 고른 글자가 없으면 `Ctrl+C` 는 그대로 Claude 에 가서 작업을 멈춥니다. Claude 전체 화면에서 마우스로 고른 글자도 클립보드에 들어갑니다 |
| 붙여넣기 | `Ctrl+V` · `Ctrl+Shift+V` · 고른 글자가 없을 때 오른쪽 클릭 |
| 줄 바꿈 | `Shift+Enter` (Claude · Codex · agy 모두 제출하지 않고 줄만 바꿉니다) |
| 파일 경로 넣기 | 탐색기에서 파일을 터미널 칸으로 끌어다 놓습니다. 빈칸이 있는 경로는 큰따옴표로 감쌉니다 |
| 사용량 보기 | 설정 → **사용량** 을 켜면 하단에 CLI 별 사용 한도(5시간 · 주간)가 나옵니다. 마우스를 올리면 다시 차는 시각이 보입니다 |
| 트레이로 접기 | 최소화하면 알림 영역(트레이)으로 숨습니다. 아이콘을 누르면 다시 열리고, 오른쪽 클릭 메뉴에서 세션으로 바로 가거나 종료합니다. 확인을 기다리는 세션이 있으면 아이콘에 주황 점이 붙습니다 |
| 알림 받기 | 창을 보고 있지 않을 때 세션이 작업을 마치거나 확인을 기다리거나 오류가 나면 Windows 알림이 뜹니다. 누르면 그 세션으로 갑니다. 설정 → **트레이 · 알림** 에서 끄거나 "작업 완료" 알림만 뺄 수 있습니다 |
| 대화 이어 가기 | 멈춘 세션을 고르고 **[다시 시작]** |
| 예전 대화 가져오기 | **[+ 새 세션]** → **이전 대화 이어 열기** → CLI · 폴더를 고르면 그 폴더에서 했던 대화가 새 것부터 나옵니다. 앱 밖에서 시작한 대화도 됩니다(Claude Code · Codex · agy) |
| 화면 나누기 | **[1칸] [2칸] [4칸]** 또는 `Ctrl+Alt+1` · `2` · `4`. 터미널을 쓰는 중에도 됩니다 |
| 칸 고르기 | 칸을 누르면 파란 테두리가 옮겨 가고, 왼쪽 목록 선택도 따라옵니다 |
| 다른 세션을 칸에 넣기 | 칸을 고른 뒤 목록에서 세션을 누릅니다. 이미 다른 칸에 떠 있으면 그 칸으로 옮겨 갑니다 |
| 칸 크기 | 칸 사이의 막대를 끕니다 |
| 설정 | 상태줄 톱니 단추 → **설정…** 또는 `Ctrl+,`. 언어와 CLI 별 실행 파일 경로를 바꿉니다(다시 시작하면 적용) |
| 문제 알리기 · 제안 | 상태줄 톱니 단추 → **피드백 보내기…** |

앱을 보고 있는 동안 다른 세션이 **확인 필요**나 **오류**가 되면 터미널 오른쪽 아래에 알림이 8초 뜹니다. 누르면 그 세션으로 갑니다.
다른 앱을 쓰는 중이면 알림 대신 작업 표시줄 단추가 깜박입니다.

2칸·4칸으로 늘리면 아직 안 보이던 세션이 목록 순서대로 채워지고, 칸에 보이는 세션은 그때 자동으로 뜹니다.
줄일 때는 지금 보고 있는(파란 테두리) 세션이 남습니다.

### 무엇이 어디에 저장되나

| 내용 | 위치 |
|---|---|
| 세션 목록(이름 · 폴더 · Claude 대화 ID) · 칸 배치 · 창 위치 | `%APPDATA%\MultiSessionManager\sessions.json` (바꿀 수 있음) |
| 대화 본문 | Claude Code 가 `~/.claude/projects/` 에 직접 저장합니다. 이 앱은 대화 ID 만 기억합니다 |
| 실행 기록 | `%LOCALAPPDATA%\MultiSessionManager\logs\` 하루 한 파일. 기동 단계별 시간과 오류만 적고, 대화 내용은 적지 않습니다 |
| vault 쓰기 기록 · 덮어쓰기 전 사본 | `%LOCALAPPDATA%\MultiSessionManager\vault-audit.log` · `vault-backups\` |
| 앱 설정(언어 · CLI 경로 · vault · 첫 실행 안내 여부) | `%LOCALAPPDATA%\MultiSessionManager\settings.json`. `MSM_SETTINGS_FILE` 로 다른 파일을 쓸 수 있습니다 |
| 세션별 상태 훅 설정 · 터미널 화면 캐시 | `%LOCALAPPDATA%\MultiSessionManager\hooks\` · `WebView2\`. 지워도 다시 만들어집니다 |

목록 저장 위치는 상태줄 오른쪽의 폴더 단추에서 바꿉니다.

- **저장 위치 바꾸기…** — 폴더를 고르면 지금 목록을 그리로 옮깁니다. 새 자리에 다 쓴 뒤에야 옛 파일을 지웁니다.
  그 폴더에 이미 목록이 있으면 **그 목록 열기**(앱을 다시 시작합니다)와 **지금 목록으로 덮기**(그 자리의 것은 `.bak` 으로 남깁니다) 중에 고릅니다.
- **기본 위치로 되돌리기** — 목록을 `%APPDATA%` 로 다시 옮깁니다.
- 고른 위치는 `%APPDATA%\MultiSessionManager\location.json` 에 적어 둡니다. 그 폴더가 없으면(빠진 USB 등) 기본 위치로 열고 상태줄에 알립니다.
- OneDrive 같은 동기화 폴더에 두면 다른 PC 에서도 같은 목록이 보입니다. 다만 대화 본문은 PC 마다 따로라, 다른 PC 에서는 새 대화로 시작합니다.
  두 PC 에서 동시에 열어 두면 나중에 저장한 쪽이 이깁니다.

녹화나 시연처럼 평소 목록과 떼어 두고 싶을 때는 환경변수 `MSM_STATE_FILE` 로 다른 파일을 지정합니다. 이 값이 있으면 화면에서는 위치를 바꾸지 않습니다.

## 이렇게 동작합니다

```
WPF 창 (세션 목록 · 버튼)
  └ SessionManager ─ 생성 · 이름 변경 · 저장(JSON)
      └ Session ─ ClaudeAdapter 가 만든 명령으로 PseudoConsoleProcess 실행
          └ ConPTY ─ claude.exe          ← 세션마다 하나, 모두 Job Object 안
  └ WebView2 하나 ─ 세션마다 xterm.js 인스턴스 하나
```

몇 가지는 일부러 이렇게 정했습니다.

- **세션 ID 는 앱이 먼저 정합니다.** `claude --session-id <UUID>` 로 띄우고, 다음에는 같은 값으로 `--resume` 합니다. CLI 화면을 읽어 ID 를 알아낼 필요가 없기 때문입니다
- **대화 파일이 있을 때만 재개합니다.** 띄우기만 하고 아무 말도 안 한 세션은 파일이 없어서, 그대로 `--resume` 하면 실패합니다
- **WebView2 는 하나만 씁니다.** 세션마다 따로 두면 브라우저 프로세스가 늘어나기 때문입니다
- **세션 시작은 UI 스레드 밖에서 합니다.** 대화 기록 조회와 프로세스 생성에 세션 하나당 0.5~0.9초가 걸려, 4칸을 한꺼번에 띄우면 그동안 화면이 멈췄기 때문입니다. 지금은 넷이 0.1초 안에 함께 뜹니다
- **가상 호스트 이름은 `msm.example` 입니다.** 처음 쓴 `msm.local` 은 `.local` 이라 이름 조회를 거치느라 페이지 준비가 2.2초 걸렸고, 바꾼 뒤 0.7~1.3초가 됐습니다
- **Job Object 로 묶습니다.** 앱이 죽어도 OS 가 자식·손자 프로세스를 함께 끝내기 때문에 백그라운드에 claude 가 쌓이지 않습니다
- **끌 때 바로 죽이지 않습니다.** 나가는 입력(Claude 는 Ctrl+C) → 콘솔 닫기 → 강제 종료 순으로 기회를 줍니다. 바로 죽이면 Claude 의 SessionEnd 훅이 돌지 않고, 기동 중에 죽이면 Claude 가 전체 화면 렌더러 실패로 기록해 두 번째에는 그 PC 의 모든 세션에서 렌더러를 끕니다
- **상태는 Claude 의 Hook 으로 받습니다.** 화면 글자를 읽어 짐작하지 않습니다. 앱이 127.0.0.1 의 빈 포트에서 작은 수신기를 열고, 세션마다 HTTP Hook 설정 파일을 만들어 `--settings` 로 넘깁니다. 사용자의 settings.json 은 고치지 않고, 사용자 Hook 도 그대로 함께 돕니다. 주소에는 실행마다 새로 만든 토큰이 들어갑니다
- **Esc · Ctrl+C 로 끊은 턴은 키 입력으로 압니다.** 이때 Claude 는 Stop Hook 을 보내지 않아, 그대로 두면 "작업 중" 에 머물기 때문입니다
- **바깥 Claude 세션의 환경변수는 지웁니다.** 이 앱을 Claude Code 안에서 띄우면 `CLAUDECODE` 같은 값이 따라오는데, 그대로 두면 자식 claude 가 자기를 중첩 실행으로 여깁니다

기술을 고른 이유와 버린 대안(Go·Tauri·Electron·Python, Monaco 기반)은 [docs/design/01_기술선정_검토.md](docs/design/01_기술선정_검토.md) 에 있습니다.

![4칸으로 나눈 화면](docs/images/phase2_four_panes.png)

## 시험

```powershell
dotnet test                                                    # 268건(화면 그리기 5건은 MSM_UI_PREVIEW=1, 실제 Codex 2건은 MSM_CODEX_LIVE=1, 실제 agy 1건은 MSM_AGY_LIVE=1 일 때만). 실제 ConPTY 를 띄우는 시험, 100회 열고 닫기 포함
powershell -ExecutionPolicy Bypass -File tools/e2e/phase2.ps1   # 칸 분할 19가지
powershell -ExecutionPolicy Bypass -File tools/e2e/phase3.ps1   # 창 복원·기동 시간 16가지
powershell -ExecutionPolicy Bypass -File tools/e2e/plugins.ps1  # Claude 플러그인·훅·상태줄 8가지
powershell -ExecutionPolicy Bypass -File tools/e2e/phase4.ps1   # 상태 표시·권한 확인·강제 종료 11가지
```

E2E 는 모두 사용자 Claude 설정을 복제한 시험용 설정으로 돕니다. 훅과 상태줄은 기록기로 바꿔 두어 실제 훅이 하는 일(외부 전송 등)은 일어나지 않고,
로그인은 `claude setup-token` 으로 따로 받은 토큰을 씁니다.

E2E 는 칸을 바꿀 때마다 Claude 가 그린 가로줄 길이를 터미널 폭과 대조합니다. 자세한 내용은 [tools/e2e/README.md](tools/e2e/README.md) 에 있습니다.

## 메모리

이 PC(Windows 11, Claude Code 2.1.307)에서 잰 Private 메모리입니다.
세션 하나는 프롬프트 대기, 나머지는 폴더 신뢰 질문 화면에서 잰 값이라 작업 중일 때와는 다릅니다.

| 세션 수 | 앱 본체 | WebView2 (6개 프로세스 합) | claude 합 |
|---|---|---|---|
| 0 | 41.4MB | 162.1MB | - |
| 1 | 31.5MB | 195.8MB | 500.6MB |
| 3 | 32.9MB | 193.4MB | 1,167.6MB |
| 4 (4칸, Release 빌드) | 25.0MB | 195.2MB | 1,527.7MB |

세션을 1개에서 4개로 늘려도 앱과 WebView2 쪽은 거의 그대로입니다. 늘어나는 것은 claude 프로세스 자체입니다.
5·10세션 측정과 장시간 출력 시험은 4단계에서 합니다.

## 단계

| 단계 | 내용 | 상태 |
|---|---|---|
| 1 기반 | 세션 생성 · 이름 · 폴더 · 실행 · 재개 · 프로세스 정리 | 완료 |
| 2 레이아웃 | 1 · 2 · 4칸, 칸막이, 크기 변경, 배치 저장 | 완료 |
| 3 복원 보강 | 창 위치 · 크기 저장, 기동 시간 줄이기, 종료 정리 | 완료 |
| 4 안정화 | 입력 대기 · 완료 표시(Hook), 오류 기록, 반복 생성 · 삭제 시험 | 완료 |
| 4.5 화면 정리 | 어두운 테마 · 세션 카드 · 상태 색 · 확인 창 | 1차 완료 |
| 5.0 공개판 기반 | 한국어 · 영어 화면, 설정 창, 첫 실행 환경 점검, 피드백 보내기, 이슈 양식 | 완료 |
| 5.1 여러 CLI | Codex · Gemini CLI 세션, CLI 고르기, Codex 대화 묶기 | 완료 |
| 5.2 화면 1차 | 명령 팔레트, 세션 찾기(초성 포함), 확인 필요 알림 | 완료 |
| 5.3 Obsidian vault | vault MCP 서버(같은 실행 파일), 읽기 전용 · 받은 편지함 · 양방향, 백업 · 기록 · git 커밋 | 완료 |
| 5.4 배우기 · 프리셋 | 배우기 창(요령 · 단축키 · 문서), 세션 프리셋, 바깥 링크 utm 표시 | 완료 |
| 5.5 공개 배포 | 새 버전 확인(켜야 동작, 내려받기 없음), 0.5.0 | 완료 |
| | 코드 서명 · 자동 설치 | 인증서가 필요해 보류 |
| 5.6 Codex 상태 표시 | 터미널 알림으로 입력 대기 · 확인 필요, Enter 를 누르면 작업 중 | 완료 |
| 5.7 작업 트리 | git worktree 로 새 브랜치 · 폴더를 만들어 세션 열기 | 완료 |
| 5.8 변경 보기 | 세션 폴더의 바뀐 파일 · diff 창(읽기 전용) | 완료 |
| 5.10 변경 보기 보강 | 세션 시작 · 기본 브랜치 대비, 자동 새로 고침, 목록의 바뀐 파일 수 | 완료 |
| 0.6.0 | 5.6 · 5.7 묶어 배포 | 완료 |
| 0.7.0 | 5.8 · 5.9 묶어 배포 | 완료 |
| 0.8.0 | 화면 정리(VS Code 처럼) · 5.10 묶어 배포 | 완료 |
| 0.9.0 | 5.11 · Shift+Enter 줄 바꿈 · 파일 끌어다 놓기 · 복사 보강 묶어 배포 | 완료 |
| 0.9.1 | 하단 사용량 표시(설정에서 켬) · Claude 대화 ID 따라가기 | 완료 |
| 0.10.0 | 트레이로 접기 · 세션별 Windows 알림(작업 완료 · 확인 필요 · 오류) | 완료 |
| 5.9 agy | Antigravity CLI 세션, 대화 묶기 · 이어 가기 | 완료 |
| 5.11 agy 보강 | Gemini CLI 를 빼고 agy 로 대신, agy 플러그인(상태 표시 · vault · 대화 묶기), 이전 대화 이어 열기 | 완료 |

## 알려진 점

- 한글은 Claude Code 와 같은 유니코드 11 폭으로 셉니다. 글꼴(Cascadia Mono)에 한글이 없어 맑은 고딕으로 넘어가기 때문에 한글 글자 사이가 조금 벌어져 보입니다
- 한글 입력은 Chromium 의 조합 이벤트로 시험했습니다. Windows 한글 IME 로 직접 친 결과는 사람이 확인하는 항목으로 남아 있습니다
- 일반 빌드(exe)는 이 PC 에서 앱 코드에 닿기까지 2.6~5.3초 걸렸고, 같은 dll 을 `dotnet` 으로 켜면 훨씬 빨랐습니다. 런타임 DLL 을 여는 구간이 느렸고, 단일 파일 게시본은 0.95~1.5초였습니다. 원인(백신 등)은 확정하지 않았습니다
- 네 칸이 모두 뜨는 시간은 claude 4개의 기동이 좌우합니다. 바쁜 PC 에서는 10~19초까지 걸렸습니다
- 실행 중에 탭 이름을 바꾸면 앱 목록에는 바로 보이지만, Claude 입력칸 테두리의 이름은 다음에 시작할 때 바뀝니다

## 피드백과 기여

- 앱 안의 **피드백 보내기**가 가장 빠릅니다. 앱 · Windows · CLI 버전을 미리 채워 GitHub 이슈 화면을 엽니다. 실행 기록은 넣을지 고를 수 있고, 사용자 폴더와 PC 이름은 가립니다
- 앱은 사용 기록을 어디에도 보내지 않습니다
- 코드 기여 방법은 [CONTRIBUTING.md](CONTRIBUTING.md) 에 있습니다

## 라이선스

MIT. 터미널 화면에 쓰는 [xterm.js](https://github.com/xtermjs/xterm.js) 는 MIT 이고, 라이선스 원문을 `src/MultiSessionManager/Web/vendor/LICENSE-xterm.txt` 에 같이 두었습니다.

이 프로그램은 Anthropic 의 공식 도구가 아닙니다.
