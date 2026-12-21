# 기여 안내 / Contributing

한국어와 영어 어느 쪽으로 이슈와 PR 을 남겨도 됩니다. Issues and pull requests are welcome in Korean or English.

## 시작 / Getting started

```powershell
git clone https://github.com/mongmulab/multi-session-manager.git
cd multi-session-manager
dotnet build
dotnet test
```

Windows 10 1809 이상과 .NET 9 SDK 가 필요합니다. 시험 일부는 실제 ConPTY 를 띄우므로 Windows 에서만 돕니다.
Requires Windows 10 1809+ and the .NET 9 SDK. Some tests start a real ConPTY, so they run on Windows only.

## PR 전에 / Before opening a PR

- `dotnet test` 가 모두 통과해야 합니다. `main` 은 CI(빌드와 시험)가 통과해야 합칠 수 있습니다.
  All tests must pass. `main` requires the CI build and test job.
- 화면 글자는 코드에 직접 쓰지 않고 `src/MultiSessionManager/Localization/Strings.cs` 의 **두 언어 표에 함께** 넣습니다.
  XAML 에서는 `{l:T 열쇠}`, 코드에서는 `Loc.T("열쇠")` · `Loc.F("열쇠", 값)` 를 씁니다. 한쪽만 넣으면 `LocalizationTests` 가 실패합니다.
  Do not hard-code UI text. Add every string to **both** tables in `Strings.cs` and use `{l:T key}` in XAML or `Loc.T` / `Loc.F` in code.
- 실행 기록(`AppLog`)에는 대화 내용이나 터미널 출력을 남기지 않습니다.
  Never write conversation content or terminal output to the log.
- 사용자의 `~/.claude/settings.json` 같은 CLI 설정 파일은 고치지 않습니다. 세션별 설정은 시작 인자로 넘깁니다.
  Do not modify the user's CLI config files. Pass per-session settings as start arguments instead.

## 새 CLI 붙이기 / Adding a CLI

`src/MultiSessionManager/Agents/IAgentAdapter.cs` 를 구현하고 `AgentRouter.FromSettings` 와 `CliProbe.All` 에 넣습니다.
대화 ID 를 미리 넘길 수 있는 CLI 는 `ClaudeAdapter.cs`, 띄운 뒤에야 알 수 있는 CLI 는 `CodexAdapter.cs`(`NeedsBinding` · `Bind`)를 참고하세요.
Implement `IAgentAdapter` and register it in `AgentRouter.FromSettings` and `CliProbe.All`.
See `ClaudeAdapter.cs` for a CLI that accepts a conversation ID up front, and `CodexAdapter.cs` (`NeedsBinding`, `Bind`) for one whose ID is only known after launch.

어댑터가 정해야 하는 것 / An adapter decides:

1. 새 대화와 이어 가기의 시작 인자 / start arguments for a new and a resumed conversation
2. 이어 갈 대화가 디스크에 있는지 판단하는 방법 / how to tell whether a conversation exists on disk
3. 상태(작업 중 · 입력 대기 · 확인 필요)를 받는 방법. 훅이 없는 CLI 는 그 사실을 화면에 밝힙니다
   how status is reported; if the CLI has no hooks, say so in the UI instead of guessing

## E2E

`tools/e2e/` 의 스크립트는 사용자 Claude 설정을 복제한 시험용 설정으로만 돕니다. 자세한 내용은 [tools/e2e/README.md](tools/e2e/README.md).
The E2E scripts run only against a cloned test config; see the README there.
