param(
    [string]$Exe = (Join-Path $PSScriptRoot "..\..\src\MultiSessionManager\bin\Debug\net9.0-windows\MultiSessionManager.exe"),
    [string]$OutDir = (Join-Path $env:TEMP "msm-e2e-phase5"),
    [string]$ConfigDir = (Join-Path $env:TEMP "msm-e2e-config"),
    [string]$DemoRoot = "D:\lab\msm-demo",
    [int]$Port = 0,  # 앱 시험 통로(MSM_TEST_CONTROL_PORT). 0 이면 띄우기 직전에 빈 포트를 고른다
    [switch]$SkipRelay,
    [switch]$SkipChain,
    [switch]$SkipContest,
    [ValidateSet("codex", "agy")][string]$ContestWith = "codex",  # 비교 실행에서 Claude 와 견줄 CLI
    [switch]$SkipBoard,
    [switch]$SkipWorktrees,
    [switch]$SkipVerify,
    [switch]$SkipOrder,
    [switch]$SkipMerge,
    [switch]$SkipSets,
    [switch]$SkipNotes,
    [switch]$SkipSchedule,
    [long]$TokenLimit = 0,  # 0 보다 크면 설정에 작업판 토큰 상한으로 넣고 I 를 돈다(다른 구간은 Skip 으로 끌 것)
    [switch]$ReuseConfig  # 앞에서 만든 시험 설정을 그대로 쓴다(복사에 10분쯤 걸린다)
)
# 5단계 E2E: 세션 오케스트레이션(0.14) 세 가지를 실제 앱 화면으로 끝까지 돌린다.
#  A. 세션끼리 일 넘기기: planner 칸의 Claude 가 list_sessions → ask_session(권한 확인 · 앱 확인 창) → worker 가 answer_request → get_answer
#  B. 작업 사슬: 저장해 둔 2단계 사슬을 사슬 창에서 시작 → worker 391 → planner 400
#  C. 비교 실행: race 저장소에서 Claude · Codex(-ContestWith agy 면 agy) 로 비교 실행 → 둘 다 끝남 → 교차 리뷰(저장소 허락) → Claude 고르기
#  E. 작업판 작업 트리: planner(git 저장소)가 일 둘을 new_session 으로 맡김 → 일마다 작업 트리 · 새 Claude 세션 → 각자 커밋 → 끝남 → 창에서 합치는 명령 · 작업 트리 지우기
#  F. 작업판 검증: 작업판 창에서 planner 저장소의 검증 명령 저장 → 일 하나를 작업 트리 · 새 세션에 → 앱 검증이 처음엔 일부러 실패 → 같은 세션에 출력과 함께 다시 맡김 → 두 번째 검증 통과 → 끝남
#  G. 작업판 순서 · 예약: planner 가 앞선 일(after)이 있는 일 둘을 한꺼번에 new_session 으로 맡김 → 둘째는 예약(확인은 그때 한 번) → 첫째가 끝나면 앱이 묻지 않고 둘째를 첫째 브랜치에서 시작
#  H. 끝난 일 합치기(G 뒤): 저장소 검증 명령을 두고 작업판 창 [끝난 일 합치기] → 확인 → 순서대로 main 에 합침 → 검증 통과 → 작업 트리 지우기 확인
#  I. 작업판 토큰 상한(-TokenLimit): worker 에 오래 걸리는 일을 맡김 → 1분 검사에서 상한을 넘음 → 앱이 턴을 멈추고(Esc) 막힘
#  J. 작업판 묶음 · 보고서: 설정에 둔 묶음을 판에 올림 → 목표 칸 → 나눠 맡기기 → 순서대로 worker 가 끝냄(새 일 없음) → [보고서] 파일 → [지금 판을 묶음으로]
#  K. 줄 메모 · PR 창: planner 의 README 를 고침 → 변경 보기에서 줄에 메모 → 보내기 → planner 가 반영. PR 창은 초안 부탁 글이 채워지는지만 본다(GitHub 저장소가 아니다)
#  L. 예약 실행: 예약 창에서 2분 뒤 한 번 → 떠 있는 worker 에 들어감. 설정에 둔 예약은 꺼진 race 세션을 켜서 넣음
#  D. 작업판 · 나눠 맡기기: 작업판 창에서 planner 에 목표 → board_add · board_assign → worker 답 → 작업판에 끝남 · 결과 → planner 가 모아 보고
# Claude 는 시험용 설정(acceptEdits, Haiku). Codex 는 사용자 설정 그대로라, 끝나면 시험이 만든 Codex 대화 · 신뢰 항목을 지운다.
$ErrorActionPreference = "Stop"
Import-Module (Join-Path $PSScriptRoot "AppDriver.psm1") -Force
Add-Type -ReferencedAssemblies UIAutomationClient, UIAutomationTypes, WindowsBase @"
using System;
using System.Threading;
using System.Windows.Automation;
public static class MsmUia {
  // 모달 창을 여는 버튼은 Invoke 가 창이 닫힐 때까지 돌아오지 않을 수 있다. 다른 스레드에서 누르고 잠깐만 기다린다.
  public static void InvokeSoon(AutomationElement e) {
    var t = new Thread(() => { try { ((InvokePattern)e.GetCurrentPattern(InvokePattern.Pattern)).Invoke(); } catch { } });
    t.IsBackground = true; t.Start(); t.Join(1500);
  }
}
"@
New-Item -ItemType Directory -Force $OutDir | Out-Null
$state = Join-Path $OutDir "state.json"
$settingsFile = Join-Path $OutDir "settings.json"
$started = Get-Date

# ── 실습 폴더 ──
$plan = Join-Path $DemoRoot "orch-plan"
$work = Join-Path $DemoRoot "orch-work"
$race = Join-Path $DemoRoot "race"
$raceTrees = Join-Path $DemoRoot "race-worktrees"
$contestName = "e2e"
$planTrees = Join-Path $DemoRoot "orch-plan-worktrees"
foreach ($d in @($race, $raceTrees, $planTrees)) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }
if (Test-Path (Join-Path $plan ".git")) { Remove-Item -Recurse -Force (Join-Path $plan ".git") }
foreach ($d in @($plan, $work, $race)) { New-Item -ItemType Directory -Force $d | Out-Null }
git -C $race init -q -b main
Set-Content (Join-Path $race "README.md") "race demo" -Encoding utf8
git -C $race add -A
git -C $race -c user.name=e2e -c user.email=e2e@example.invalid commit -q -m init
# E 를 위해 planner 폴더도 저장소로 둔다(작업판 작업 트리는 맡기는 세션의 저장소 옆에 생긴다).
# 지난 실행의 H 가 main 에 합친 파일은 .git 을 지우면 추적 밖 파일로 남아 이번 합치기를 막는다.
Remove-Item (Join-Path $plan "delta.txt") -ErrorAction SilentlyContinue
git -C $plan init -q -b main
git -C $plan config user.name e2e
git -C $plan config user.email e2e@example.invalid
Set-Content (Join-Path $plan "README.md") "board demo" -Encoding utf8
git -C $plan add README.md
git -C $plan commit -q -m init
$trusted = @($plan, $work, $race, (Join-Path $raceTrees "$contestName-claude"))
if (-not ($ReuseConfig -and (Test-Path (Join-Path $ConfigDir "settings.json")))) {
    python (Join-Path $PSScriptRoot "clone_config.py") $ConfigDir "--permission-mode=acceptEdits" @($trusted | ForEach-Object { $_ -replace '\\', '/' })
    if ($LASTEXITCODE) { throw "시험 설정을 만들지 못했습니다" }
}
$testEnv = Get-MsmTestEnvironment $ConfigDir
$testEnv["MSM_SETTINGS_FILE"] = $settingsFile
$testEnv["WEBVIEW2_USER_DATA_FOLDER"] = Join-Path $OutDir "webview2"
$boardFile = Join-Path $OutDir "board.json"
Remove-Item $boardFile -ErrorAction SilentlyContinue
$testEnv["MSM_BOARD_FILE"] = $boardFile
# 앱 시험 통로: 이 실행에서만 쓰는 토큰. WebView2 원격 디버깅 포트는 런타임에 따라 열리지 않아 쓰지 않는다.
# 고정 포트는 Windows 예약 범위(Hyper-V · WinNAT, netsh int ipv4 show excludedportrange)에 걸릴 수 있다. 9338 이 그랬다.
if ($Port -eq 0) {
    $probe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $probe.Start(); $Port = $probe.LocalEndpoint.Port; $probe.Stop()
}
$controlToken = -join ((1..32) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) })
$testEnv["MSM_TEST_CONTROL_PORT"] = "$Port"
$testEnv["MSM_TEST_CONTROL_TOKEN"] = $controlToken

$codexConfig = Join-Path $env:USERPROFILE ".codex\config.toml"
$codexBefore = if (Test-Path $codexConfig) { Get-Content $codexConfig -Raw -Encoding UTF8 } else { $null }

$sessions = @(
    @{ Id = "s0"; Title = "planner"; WorkingDirectory = $plan; Agent = "claude"; AgentSessionId = [guid]::NewGuid().ToString() },
    @{ Id = "s1"; Title = "worker"; WorkingDirectory = $work; Agent = "claude"; AgentSessionId = [guid]::NewGuid().ToString() },
    @{ Id = "s2"; Title = "race"; WorkingDirectory = $race; Agent = "claude"; AgentSessionId = [guid]::NewGuid().ToString() }
)
$layout = @{ Mode = 2; Slots = @("s0", "s1"); Focus = 0; ColumnRatio = 0.5; RowRatio = 0.5 }
@{ Version = 1; Sessions = $sessions; ActiveSessionId = "s0"; Layout = $layout } | ConvertTo-Json -Depth 5 | Set-Content $state -Encoding utf8

$chain = @{
    Name = "e2e chain"; CarryAnswer = $true; StepTimeoutMinutes = 10
    Steps = @(
        @{ SessionId = "s1"; Instruction = "Compute 17 * 23. Do not use any tools other than answer_request." },
        @{ SessionId = "s0"; Instruction = "Add 9 to the number the previous step sent. Do not use any tools other than answer_request." }
    )
}
@{
    Language = "ko"; WelcomeShown = $true; ShowUsage = $false; AgyPluginAsked = $true
    Delegate = @{
        SessionTool = $true; SessionToolConfirm = $true; SessionMaxPerHour = 10; BoardWorktrees = $true; BoardTokenLimit = $TokenLimit
        BoardTemplates = @(@{ Name = "e2e set"; Tasks = @(
            @{ Title = "Compute 19 * 21 and answer with only the number"; Detail = ""; After = @() },
            @{ Title = "Compute 13 * 17 and answer with only the number"; Detail = ""; After = @(0) }) })
    }
    Chains = @($chain)
    Schedules = @(if (-not $SkipSchedule) { @{
        Id = "s-e2e"; Name = "e2e stopped"; SessionId = "s2"; At = (Get-Date).AddMinutes(4).ToString("HH:mm"); CheckedUntil = (Get-Date).ToString("s")
        Instruction = "Create a file named sched2.txt containing the single line: stopped. Do nothing else."
    } })
} | ConvertTo-Json -Depth 10 | Set-Content $settingsFile -Encoding utf8

# ── 판정 · 도구 ──
$results = [System.Collections.Generic.List[object]]::new()
function Skip([string]$Name, [string]$Detail) {
    $results.Add([pscustomobject]@{ Check = $Name; Ok = $null; Detail = $Detail })
    "SKIP {0} — {1}" -f $Name, $Detail
}
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    $results.Add([pscustomobject]@{ Check = $Name; Ok = $Ok; Detail = $Detail })
    "{0} {1} — {2}" -f ($(if ($Ok) { "PASS" } else { "FAIL" })), $Name, $Detail
}
function Ctl([string]$op, [hashtable]$body = @{}) {
    $json = [System.Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/test/$controlToken/$op" -Body $json -ContentType "application/json; charset=utf-8" -TimeoutSec 30
}
# 앱이 막 떠서 통로가 아직 열리지 않았으면 빈 글로 본다(기다리는 쪽이 다시 묻는다).
function Text([string]$id) { try { $t = (Ctl "text" @{ id = $id }).value } catch { $t = $null }; if ($null -eq $t) { "" } else { [string]$t } }
# 단계: text:<글> · key:<Enter|Escape> · wait:<ms>. 칸에서 친 것과 같은 길로 세션에 들어간다.
$Keys = @{ Enter = "`r"; Escape = [string][char]27 }
function Send([string]$id, [string[]]$steps) {
    foreach ($step in $steps) {
        $kind, $arg = $step -split ':', 2
        switch ($kind) {
            "text" { Ctl "input" @{ id = $id; data = $arg } | Out-Null }
            "key" { Ctl "input" @{ id = $id; data = $Keys[$arg] } | Out-Null }
            "wait" { Start-Sleep -Milliseconds ([int]$arg) }
        }
    }
}
function Item([string]$title) { @(Get-MsmListText $app) | Where-Object { $_ -like "$title |*" } | Select-Object -First 1 }
function Status([string]$title) { ((Item $title) -split ' \| ')[1] }
$UIA = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
function Cond($prop, $value) { New-Object System.Windows.Automation.PropertyCondition $prop, $value }
function Windows() { @($UIA::RootElement.FindAll($Tree::Children, (Cond $UIA::ProcessIdProperty $app.Id))) }
# 이 프로세스의 창 가운데 AutomationId 가 $id 인 컨트롤을 가진 첫 창
function WindowWith([string]$id, [int]$Seconds = 40) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        foreach ($w in Windows) {
            $hit = $w.FindFirst($Tree::Descendants, (Cond $UIA::AutomationIdProperty $id))
            if ($hit) {
                # 대화 창은 주인 창 아래에 잡힌다. 그 컨트롤을 품은 가장 가까운 창을 돌려준다.
                $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
                $e = $hit
                while ($e -and $e.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $e = $walker.GetParent($e) }
                if ($e) { return $e } else { return $w }
            }
        }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    $null
}
function WindowTitled([string]$title, [int]$Seconds = 15) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $w = Windows | Where-Object { $_.Current.Name -eq $title } | Select-Object -First 1
        if ($w) { return $w }
        Start-Sleep -Milliseconds 300
    } while ((Get-Date) -lt $deadline)
    $null
}
function ById($root, [string]$id) { $root.FindFirst($Tree::Descendants, (Cond $UIA::AutomationIdProperty $id)) }
function Buttons($root, [string]$name) {
    $c = New-Object System.Windows.Automation.AndCondition @((Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)), (Cond $UIA::NameProperty $name))
    @($root.FindAll($Tree::Descendants, $c))
}
function Press($element) { [MsmUia]::InvokeSoon($element) }
function AllText($root) {
    $textType = Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text)
    $names = foreach ($t in $root.FindAll($Tree::Descendants, $textType)) { $t.Current.Name }
    @($names) -join " / "
}
# 앱 메뉴(톱니)에서 항목을 누른다. 메뉴는 따로 뜨는 창이라 프로세스의 창 전체에서 찾는다.
function AppMenu([string]$name) {
    Press (ById (Get-MsmRoot $app) "AppMenuButton")
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $c = New-Object System.Windows.Automation.AndCondition @((Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::MenuItem)), (Cond $UIA::NameProperty $name))
        foreach ($w in Windows) { $m = $w.FindFirst($Tree::Descendants, $c); if ($m) { Press $m; return } }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $deadline)
    throw "메뉴 '$name' 을 찾지 못했습니다"
}
function Value($element, [string]$text) { $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text) }
function CloseWindow($w) { try { $w.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { } }
function WaitUntil([scriptblock]$Done, [int]$Seconds, [scriptblock]$Each = {}) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        & $Each
        if (& $Done) { return $true }
        Start-Sleep -Milliseconds 700
    } while ((Get-Date) -lt $deadline)
    [bool](& $Done)
}
function Ready([string]$id) { (Text $id) -match '─{20,}' }
# 상태줄 단추(사슬 · 비교 실행)는 숨으면 UI Automation 에서 빠진다. 매번 새로 찾는다.
function BarButton([string]$id) { $b = ById (Get-MsmRoot $app) $id; if ($b -and -not $b.Current.IsOffscreen) { $b.Current.Name } else { "" } }
function PaneOf([string]$pattern) {
    # 새 세션 칸은 조금 늦게 생긴다. 생길 때까지 기다린다(30초).
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $hit = (Ctl "panes").value | Where-Object { $_ -and $_[1] -match $pattern } | Select-Object -First 1
        if ($null -ne $hit) { return $hit[0] }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    throw "칸을 찾지 못함: $pattern"
}

$app = Start-MsmApp -Exe $Exe -State $state -Environment $testEnv
try {
    $ok = WaitUntil { (Ready "s0") -and (Ready "s1") } 90
    Check "처음: planner · worker Claude 가 입력을 기다림" $ok ((@(Get-MsmListText $app)) -join " // ")
    Set-MsmActive $app | Out-Null

    # ── K. 줄 메모 · PR 창 ──
    if (-not $SkipNotes) {
        Set-Content (Join-Path $plan "README.md") "board demo`ncolour: TODO" -Encoding utf8
        Ctl "open" @{ id = "s0"; window = "diff" } | Out-Null
        $dw = WindowWith "DiffLines" 40
        Check "줄 메모: 변경 보기 창" ([bool]$dw) ""
        if ($dw) {
            $item = Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem)
            $pick = {
                $lines = ById $dw "DiffLines"
                @($lines.FindAll($Tree::Descendants, $item)) | Where-Object { (AllText $_) -match 'colour: TODO' } | Select-Object -First 1
            }
            $row = $null
            WaitUntil { $script:noteRow = & $pick; [bool]$script:noteRow } 30 | Out-Null
            $row = $script:noteRow
            Check "줄 메모: 더한 줄이 보임" ([bool]$row) $(if ($row) { AllText $row } else { AllText $dw })
            if ($row) {
                $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                Start-Sleep -Milliseconds 500
                Value (ById $dw "NoteBox") "Replace TODO on this line with the word green. Change nothing else."
                Start-Sleep -Milliseconds 300
                Press (ById $dw "AddNoteButton")
                $can = WaitUntil { $b = ById $dw "SendButton"; $b -and $b.Current.IsEnabled } 30
                Check "줄 메모: 메모를 달면 보내기를 누를 수 있음" $can (AllText $dw)
                Save-MsmShot $app (Join-Path $OutDir "p5_k_notes.png")
                Press (ById $dw "SendButton")
                $fixed = WaitUntil { (Get-Content (Join-Path $plan "README.md") -Raw) -match 'colour: green' } 240 {
                    if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                }
                Check "줄 메모: planner 가 그 줄을 고침" $fixed ((Get-Content (Join-Path $plan "README.md")) -join "|")
                $left = ById $dw "SendButton"
                Check "줄 메모: 보낸 메모는 사라짐" (-not $left -or $left.Current.IsOffscreen) ""
            }
            CloseWindow $dw
        }
        WaitUntil { (Status "planner") -match '입력 대기' } 90 | Out-Null
        Ctl "open" @{ id = "s0"; window = "pr" } | Out-Null
        $pw = WindowWith "DraftButton" 40
        Check "PR 창: 열림" ([bool]$pw) ""
        if ($pw) {
            WaitUntil { (ById $pw "RefreshButton").Current.IsEnabled } 30 | Out-Null
            Press (ById $pw "DraftButton"); Start-Sleep -Seconds 1
            $draft = (ById $pw "PreviewBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
            $canSend = WaitUntil { (ById $pw "SendButton").Current.IsEnabled } 15
            Check "PR 창: GitHub 저장소가 아니어도 초안 부탁 글이 채워지고 보낼 수 있음" ($draft.Length -gt 20 -and $canSend) ("{0} // {1}" -f (ById $pw "InfoText").Current.Name, $draft.Substring(0, [math]::Min(120, $draft.Length)))
            CloseWindow $pw
        }
    }

    # ── L. 예약 실행 ──
    if (-not $SkipSchedule) {
        Remove-Item (Join-Path $work "sched1.txt") -ErrorAction SilentlyContinue
        Select-MsmSession $app 1
        AppMenu "예약 실행…"
        $sw = WindowWith "InstructionBox" 40
        Check "예약: 창이 열리고 설정의 예약이 보임" ($sw -and (ById $sw "NameBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -eq "e2e stopped") ""
        if ($sw) {
            $box = ById $sw "SavedBox"
            $box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 700
            $first = $box.FindFirst($Tree::Descendants, (Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem)))
            $first.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 300
            $box.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
            Value (ById $sw "NameBox") "e2e once"
            Value (ById $sw "InstructionBox") "Create a file named sched1.txt containing the single line: running. Do nothing else."
            $at = (Get-Date).AddMinutes(2).ToString("HH:mm")
            Value (ById $sw "TimeBox") $at
            Press (ById $sw "SaveButton"); Start-Sleep -Seconds 1
            $stored = @((Get-Content $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json).Schedules | Where-Object { $_.Name -eq "e2e once" })
            Check "예약: 새 예약이 worker 로 저장됨" ($stored.Count -eq 1 -and $stored[0].SessionId -eq "s1" -and $stored[0].At -eq $at) "$((ById $sw 'WhenText').Current.Name)"
            CloseWindow $sw
            $answer = { foreach ($n in @(@("worker", "s1"), @("race", "s2"))) { if ((Status $n[0]) -match '확인 필요') { Send $n[1] @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 } } }
            $one = WaitUntil { Test-Path (Join-Path $work "sched1.txt") } 300 $answer
            Check "예약: 떠 있는 worker 가 정한 시각에 일함" ($one -and (Get-Item (Join-Path $work "sched1.txt")).LastWriteTime.ToString("HH:mm") -ge $at) "$at"
            $two = WaitUntil { Test-Path (Join-Path $race "sched2.txt") } 420 $answer
            Check "예약: 꺼져 있던 race 를 켜서 넣음" $two (Item "race")
            $after = @((Get-Content $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json).Schedules)
            Check "예약: 한 번짜리는 꺼지고 결과가 남음" (@($after | Where-Object { -not $_.Enabled -and $_.LastResult -eq "Sent" }).Count -eq 2) (($after | ForEach-Object { "$($_.Name) $($_.Enabled) $($_.LastResult)" }) -join " // ")
            Save-MsmShot $app (Join-Path $OutDir "p5_l_schedule.png")
        }
        Remove-Item (Join-Path $race "sched2.txt") -ErrorAction SilentlyContinue
    }

    # ── I. 작업판 토큰 상한 ──
    if ($TokenLimit -gt 0) {
        Get-ChildItem $work -Filter "n*.txt" -ErrorAction SilentlyContinue | Remove-Item -Force
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        if ($bw) {
            (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                "Put one task on the board and assign it to the session titled worker (no new session): create the files n1.txt through n60.txt in its folder, one Write call per file, one at a time, each containing only its number. Then wait for the task with board_list.")
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $blocked = WaitUntil {
                if (-not (Test-Path $boardFile)) { return $false }
                @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.Status -eq 3 -and "$($_.Result)" -match '토큰 상한' }).Count -ge 1
            } 420 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                if ((Status "worker") -match '확인 필요') { Send "s1" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) { $b = Buttons $w "넣기"; if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break } }
            }
            $tasks = if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) } else { @() }
            $summary = ($tasks | ForEach-Object { "$($_.Id) $($_.Status) $($_.AssigneeTitle) [$($_.Result)] tokens=$($_.Tokens.Input)/$($_.Tokens.Output)" }) -join " // "
            Check "토큰 상한: worker 의 일이 상한을 넘어 막힘" $blocked $summary
            $log = Join-Path $env:LOCALAPPDATA ("MultiSessionManager\logs\app-{0:yyyyMMdd}.log" -f (Get-Date))
            $hit = if (Test-Path $log) { Select-String -Path $log -SimpleMatch "작업판 토큰 상한" | Where-Object { $_.Line -match '턴 멈춤' } | Select-Object -Last 1 } else { $null }
            Check "토큰 상한: 앱이 턴을 멈춤(로그)" ([bool]$hit) "$hit"
            $idle = WaitUntil { (Status "worker") -match '입력 대기' } 60 { if ((Status "worker") -match '확인 필요') { Send "s1" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 } }
            $made = @(Get-ChildItem $work -Filter "n*.txt" -ErrorAction SilentlyContinue).Count
            Check "토큰 상한: worker 가 멈춰 입력을 기다림(60개를 다 만들지 못함)" ($idle -and $made -lt 60) "파일 $made 개"
            Start-Sleep -Seconds 70
            $after = @(Get-ChildItem $work -Filter "n*.txt" -ErrorAction SilentlyContinue).Count
            $still = @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.Status -eq 3 -and "$($_.Result)" -match '토큰 상한' }).Count
            Check "토큰 상한: 멈춘 뒤 더 만들지 않고 막힘이 그대로" ($after -eq $made -and $still -ge 1) "$made → $after"
            $listText = AllText $bw
            Check "토큰 상한: 창에 막힘 · 까닭" ($listText -match '막힘' -and $listText -match '토큰 상한') ($listText.Substring(0, [math]::Min(300, $listText.Length)))
            Save-MsmShot $app (Join-Path $OutDir "p5_i_tokens.png")
            try { $bw.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
        }
    }

    # ── J. 작업판 묶음 · 보고서 ──
    if (-not $SkipSets) {
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        Check "묶음: 설정의 묶음이 목록에 보임" ($bw -and (WaitUntil { (AllText $bw) -match 'e2e set \(일 2개\)' -or ((ById $bw "TemplateBox").Current.IsEnabled -and (ById $bw "TemplateLoadButton").Current.IsEnabled) } 10)) ""
        if ($bw) {
            $before = if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_.Id }) } else { @() }
            $box = ById $bw "WorktreeBox"
            if ($box.Current.IsEnabled -and $box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') { Press $box; Start-Sleep -Milliseconds 500 }
            Press (ById $bw "TemplateLoadButton"); Start-Sleep -Seconds 1
            $setTasks = { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_.Id -notin $before }) }
            $loaded = & $setTasks
            $goal = (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
            $chained = $loaded.Count -eq 2 -and @($loaded[1].After) -contains $loaded[0].Id
            Check "묶음: 판에 두 일이 새 번호로, 순서(after)째로 올라감" $chained (($loaded | ForEach-Object { "$($_.Id) after=[$($_.After -join ',')] $($_.Title)" }) -join " // ")
            Check "묶음: 목표 칸에 올린 일 번호" ($loaded.Count -eq 2 -and $goal -match $loaded[0].Id -and $goal -match $loaded[1].Id) $goal
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $done = WaitUntil { @(& $setTasks | Where-Object { $_.Status -eq 2 -and -not $_.Unconfirmed }).Count -ge 2 } 480 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                if ((Status "worker") -match '확인 필요') { Send "s1" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) { $b = Buttons $w "넣기"; if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break } }
            }
            $now = & $setTasks
            $summary = ($now | ForEach-Object { "$($_.Id) $($_.Status) $($_.AssigneeTitle) [$($_.Result)]" }) -join " // "
            Check "묶음: 올린 두 일이 끝남(399 · 221)" ($done -and "$summary" -match '399' -and "$summary" -match '221') $summary
            Check "묶음: planner 가 새 일을 더하지 않음" ($now.Count -eq 2) $summary
            $first = $now | Where-Object { $_.Id -eq $loaded[0].Id }; $second = $now | Where-Object { $_.Id -eq $loaded[1].Id }
            Check "묶음: 앞선 일이 먼저 시작(순서)" ($first.StartedAt -and $second.StartedAt -and [datetimeoffset]$first.StartedAt -lt [datetimeoffset]$second.StartedAt) "$($first.StartedAt) / $($second.StartedAt)"
            # 보고서
            $reports = Join-Path $OutDir "reports"
            $old = @(Get-ChildItem $reports -Filter "board-*.md" -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
            Press (ById $bw "ReportButton"); Start-Sleep -Seconds 2
            $new = @(Get-ChildItem $reports -Filter "board-*.md" -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notin $old })
            $report = if ($new.Count) { Get-Content $new[-1].FullName -Raw -Encoding UTF8 } else { "" }
            Check "보고서: 버튼으로 reports 에 저장, 두 일 · 결과 · 표" ($report -match '# 작업판 보고서' -and $report -match $loaded[0].Id -and $report -match $loaded[1].Id -and $report -match '399' -and $report -match '\| 번호 \|') "$($new.Count)개 $($report.Length)자"
            $info = (ById $bw "MergeInfoText").Current.Name
            Check "보고서: 창에 저장 경로" ($info -match '보고서를 저장' -and $info -match 'reports') $info
            # 지금 판을 묶음으로
            Press (ById $bw "TemplateSaveButton")
            $named = WaitUntil { foreach ($w in Windows) { $n = ById $w "NameBox"; if ($n) { $n.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("e2e copy"); Start-Sleep -Milliseconds 300; $b = Buttons $w "저장"; if ($b.Count) { Press $b[0]; return $true } } }; $false } 10
            Start-Sleep -Seconds 1
            $saved = (Get-Content $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json).Delegate.BoardTemplates | Where-Object { $_.Name -eq "e2e copy" }
            Check "묶음: 지금 판을 이름 붙여 저장(설정 파일)" ($named -and $saved -and @($saved.Tasks).Count -ge 2) "$(@($saved.Tasks).Count)개"
            Save-MsmShot $app (Join-Path $OutDir "p5_j_sets.png")
            try { $bw.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
            WaitUntil { (Status "planner") -match '입력 대기' -and (Status "worker") -match '입력 대기' } 120 { if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 } } | Out-Null
        }
    }

    # ── D. 작업판 · 나눠 맡기기 (A 보다 먼저: 두 세션이 비어 있을 때) ──
    if (-not $SkipBoard) {
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        Check "작업판: 앱 메뉴로 창이 열림" ($null -ne $bw) ""
        if ($bw) {
            (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                "Work out two numbers: task 1 is 19 * 21, task 2 is 13 * 17. Put each on the board as its own task and assign both to the session titled worker, one after the other (assign the second only after the first is done). Report both numbers at the end.")
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $script:approved = 0; $script:boardDialogs = 0
            $ok = WaitUntil {
                if (-not (Test-Path $boardFile)) { return $false }
                $tasks = @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json)
                @($tasks | ForEach-Object { $_ } | Where-Object { $_.Status -eq 2 }).Count -ge 2
            } 480 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); $script:approved++; Start-Sleep -Seconds 2 }
                if ((Status "worker") -match '확인 필요') { Send "s1" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) { $b = Buttons $w "넣기"; if ($b.Count) { Press $b[0]; $script:boardDialogs++; Start-Sleep -Seconds 1; break } }
            }
            $tasks = if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) } else { @() }
            $summary = ($tasks | ForEach-Object { "$($_.Id) $($_.Status) $($_.AssigneeTitle) [$($_.Result)]" }) -join " // "
            Check "작업판: planner 가 일을 둘 이상 올림(board_add)" ($tasks.Count -ge 2) $summary
            Check "작업판: worker 에 맡김(board_assign)" (@($tasks | Where-Object { $_.AssigneeTitle -eq 'worker' }).Count -ge 1) $summary
            Check "작업판: worker 답으로 끝남 · 결과가 붙음" (@($tasks | Where-Object { $_.Status -eq 2 -and "$($_.Result)" -match '399|221' }).Count -ge 1) $summary
            Check "작업판: 맡긴 일이 모두 끝남(대기 안)" $ok ""
            # planner 가 board_list 로 모아 보고하고 턴을 마칠 때까지 기다린 뒤 화면을 읽는다.
            WaitUntil { (Status "planner") -match '입력 대기' -and (Text "s0") -match '399' -and (Text "s0") -match '221' } 180 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
            } | Out-Null
            $plannerText = Text "s0"
            Check "작업판: planner 가 두 결과를 모아 보고" ($plannerText -match '399' -and $plannerText -match '221') ((($plannerText -split "`n") | Where-Object { $_ -match '399|221' } | Select-Object -Last 3) -join " / ")
            Check "작업판: worker 입력칸에 작업판 머리" ((Text "s1") -match '\[작업판 t-[0-9a-f]{4}\]') ""
            $listText = AllText $bw
            Check "작업판: 창에 끝남 · 결과가 보임" ($listText -match '끝남' -and $listText -match '399|221') ($listText.Substring(0, [math]::Min(300, $listText.Length)))
            Save-MsmShot $app (Join-Path $OutDir "p5_d_board.png")
            try { $bw.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
            WaitUntil { (Status "planner") -match '입력 대기' -and (Status "worker") -match '입력 대기' } 90 | Out-Null
        }
    }

    # ── A. 세션끼리 일 넘기기 ──
    if (-not $SkipRelay) {
        Send "s0" @("text:Call list_sessions. Then call ask_session to send this message to the session titled worker: What is 17 * 23? Reply with the number only. Then call get_answer and wait for the reply, and tell me the number.", "wait:700", "key:Enter")
        $script:approved = 0; $script:dialog = $null; $script:seenWindows = @{}
        $ok = WaitUntil { (Text "s0") -match 'get_answer[\s\S]*\b391\b' } 240 {
            if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); $script:approved++; Start-Sleep -Seconds 2 }
            # 확인 창은 '넣기' 단추로 찾는다(제목만으로는 못 찾은 적이 있다). 본 창 이름은 진단용으로 남긴다.
            foreach ($w in Windows) {
                $script:seenWindows[$w.Current.Name] = 1
                $b = Buttons $w "넣기"
                if ($b.Count) { $script:dialog = "$($w.Current.Name) / " + (AllText $w); Press $b[0]; Start-Sleep -Seconds 1; break }
            }
        }
        $worker = Text "s1"
        Check "넘기기: Claude 권한 확인을 거침" ($script:approved -ge 1) "권한 확인에 Enter $($script:approved)번"
        Check "넘기기: 앱 확인 창에 보낸 쪽 · 받는 쪽 · 글" ($script:dialog -match 'planner' -and $script:dialog -match 'worker' -and $script:dialog -match '17') "$($script:dialog) · 본 창: $($script:seenWindows.Keys -join ', ')"
        Check "넘기기: worker 입력칸에 요청이 들어감" ($worker -match '요청 번호' -and $worker -match '17 \* 23') (($worker -split "`n" | Where-Object { $_ -match '요청 번호|answer_request' } | Select-Object -First 3) -join " / ")
        Check "넘기기: worker 가 answer_request 로 답함" ($worker -match 'answer_request') ""
        Check "넘기기: planner 가 get_answer 로 391 을 받음" $ok (((Ctl "snapshot").value | Where-Object id -eq "s0").tail | Select-Object -Last 6) -join " / "
        Save-MsmShot $app (Join-Path $OutDir "p5_a_relay.png")
        WaitUntil { (Status "planner") -match '입력 대기' -and (Status "worker") -match '입력 대기' } 60 | Out-Null
    }

    # ── B. 작업 사슬 ──
    if (-not $SkipChain) {
        # 버퍼 길이는 Claude 가 화면을 다시 그리면 줄어들 수 있다. 사슬 머리 뒤에 나온 것으로 판정한다.
        function After([string]$t, [string]$mark) { $i = $t.LastIndexOf($mark); if ($i -lt 0) { "" } else { $t.Substring($i) } }
        AppMenu "작업 사슬…"
        $dlg = WindowWith "SavedBox"  # StackPanel(StepRows)은 UI Automation 에 나오지 않는다
        $chainName = if ($dlg) { try { (ById $dlg "NameBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { "" } } else { "" }
        Check "사슬: 사슬 창이 열리고 저장한 사슬이 골라져 있음" ($chainName -eq 'e2e chain') "이름 칸 '$chainName'"
        if (-not $dlg) {
            Save-MsmShot $app (Join-Path $OutDir "p5_b_nodialog.png")
            throw ("사슬 창을 찾지 못했습니다. 창: " + ((Windows | ForEach-Object { "$($_.Current.Name)[$($_.Current.ClassName)] " + (AllText $_).Substring(0, [math]::Min(300, (AllText $_).Length)) }) -join " || "))
        }
        Press (ById $dlg "StartButton")
        $seen = [System.Collections.Generic.List[string]]::new()
        $ok = WaitUntil { (After (Text "s0") "'e2e chain' 2/2") -match '\b400\b' -and (Status "planner") -match '입력 대기' } 300 {
            $n = BarButton "ChainStatus"
            if ($n -and ($seen.Count -eq 0 -or $seen[$seen.Count - 1] -ne $n)) { $seen.Add($n) }
        }
        $w1 = After (Text "s1") "작업 사슬 'e2e chain' 1/2"
        $w0 = After (Text "s0") "작업 사슬 'e2e chain' 2/2"
        Check "사슬: 1단계 worker 에 사슬 머리 · 지시" ($w1 -match "작업 사슬 'e2e chain' 1/2") (($w1 -split "`n" | Where-Object { $_ -match '작업 사슬' } | Select-Object -First 1))
        Check "사슬: 2단계 planner 에 앞 결과 391 이 붙음" ($w0 -match "작업 사슬 'e2e chain' 2/2" -and $w0 -match '391') ""
        Check "사슬: planner 가 400 을 냄" $ok ""
        Start-Sleep -Seconds 4
        Check "사슬: 상태줄 사슬 표시가 진행을 보이고 끝나면 사라짐" ((($seen -join " → ") -match '사슬 1/2') -and -not (BarButton "ChainStatus")) ("표시 변화: " + ($seen -join " → "))
        Save-MsmShot $app (Join-Path $OutDir "p5_b_chain.png")
    }

    # ── C. 비교 실행 ──
    if (-not $SkipContest) {
        $rival = if ($ContestWith -eq "agy") { "Antigravity CLI" } else { "Codex" }  # 세션 이름에 쓰는 CLI 이름의 앞부분
        $tokenRows = if ($ContestWith -eq "agy") { 1 } else { 2 }  # agy 기록에는 토큰이 없다
        Select-MsmSession $app 2
        Start-Sleep -Milliseconds 500
        AppMenu "비교 실행…"
        $dlg = WindowWith "TaskBox"
        if (-not $dlg) { throw "비교 실행 창이 열리지 않았습니다" }
        (ById $dlg "TaskBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("Create a file named hello.txt containing the single line: hello. Change nothing else.")
        (ById $dlg "NameBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($contestName)
        # 검증 명령: hello.txt 가 있어야 통과한다. 출력에 폴더 이름이 나와 어느 작업 트리에서 돌았는지도 본다.
        (ById $dlg "VerifyBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("cd && findstr hello hello.txt")
        $boxes = @($dlg.FindAll($Tree::Descendants, (Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::CheckBox))))
        foreach ($b in $boxes) {
            $want = $b.Current.Name -match "Claude|$rival"
            $tp = $b.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if (($tp.Current.ToggleState -eq 'On') -ne $want) { $tp.Toggle() }
        }
        Check "비교 실행: 시작 창에서 Claude · $rival 고름" ($boxes.Count -ge 2) (($boxes | ForEach-Object { "$($_.Current.Name)=$($_.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState)" }) -join ", ")
        Press (Buttons $dlg "시작")[0]
        $ok = WaitUntil { (Test-Path (Join-Path $raceTrees "$contestName-claude")) -and (Test-Path (Join-Path $raceTrees "$contestName-$ContestWith")) } 30
        $branches = (git -C $race branch --list "msm/*") -join ","
        Check "비교 실행: CLI 마다 작업 트리 · 브랜치" $ok $branches
        Start-Sleep -Seconds 3
        $codexId = PaneOf "$contestName · $rival"
        $claudeId = PaneOf "$contestName · Claude"
        $board = WindowWith "ReviewButton"
        Check "비교 실행: 판이 열림" ($null -ne $board) ""
        $answered = @{}; $script:codexPrompts = [System.Collections.Generic.List[string]]::new(); $script:claudePrompts = [System.Collections.Generic.List[string]]::new(); $script:claudeAsks = 0
        $ok = WaitUntil { (BarButton "ContestStatus") -match '비교 2/2' } 420 {
            # Codex 는 사용자 설정이라 처음 여는 폴더에서 신뢰 · 훅 검토를 묻는다. 앞의 실측 시험과 같이 넘긴다.
            $tail = Text $codexId
            $tail = $tail.Substring([math]::Max(0, $tail.Length - 1500))
            $key = $null
            # Codex 0.174 의 신뢰 질문은 글자를 띄우지 않고 그릴 때가 있다("Trustandcontinue"). 공백을 \s* 로 본다.
            if ($tail -match 'without.{0,3}trusting') { $key = @("text:3") }
            elseif ($tail -match 'Trust\s*and\s*continue|Do\s*you\s*trust|trust\s*the\s*(contents|files)|Trust\s*this') { $key = @("key:Enter") }
            elseif ($ContestWith -eq 'agy' -and $tail -match 'Do\s*you\s*want\s*to|Allow\s*(this|once|edit|write|creat)|Requesting\s*permission') { $key = @("key:Enter") }
            elseif ($tail -match 'Would\s*you\s*like\s*to\s*(run|make)|Allow\s*command|approve\s*this') { $key = @("key:Enter") }
            if ($key) {
                $sig = $tail.GetHashCode()
                if (-not $answered.ContainsKey($sig)) { $answered[$sig] = 1; $script:codexPrompts.Add(($tail -replace '\s+', ' ').Substring([math]::Max(0, ($tail -replace '\s+', ' ').Length - 200))); Send $codexId ($key + @("wait:300")); Start-Sleep -Seconds 2 }
            }
            # Claude 참가자가 확인을 기다리면 무엇을 묻는지 남기고 허락한다(시험 작업 트리 안의 일이다).
            if ($script:claudeAsks -lt 5 -and ((@(Get-MsmListText $app) | Where-Object { $_ -match "$contestName · Claude" }) -join "") -match '확인 필요') {
                $t = Text $claudeId
                $script:claudePrompts.Add((($t.Substring([math]::Max(0, $t.Length - 600))) -replace '\s+', ' '))
                Send $claudeId @("key:Enter", "wait:300"); $script:claudeAsks++; Start-Sleep -Seconds 2
            }
        }
        $c1 = Join-Path $raceTrees "$contestName-claude\hello.txt"; $c2 = Join-Path $raceTrees "$contestName-$ContestWith\hello.txt"
        Check "비교 실행: 둘 다 끝남(상태줄 비교 2/2)" $ok ("상태줄 '$(BarButton "ContestStatus")' · 판: " + (AllText $board))
        Check "비교 실행: 각 작업 트리에 hello.txt" ((Test-Path $c1) -and (Test-Path $c2)) "Claude $(Test-Path $c1) · $rival $(Test-Path $c2) · $rival 프롬프트 응답 $($answered.Count)번"
        $ok = WaitUntil { ([regex]::Matches((AllText (WindowWith "ReviewButton")), '검증 통과')).Count -eq 2 } 60
        $boardText = AllText (WindowWith "ReviewButton")
        Check "비교 실행: 끝나면 저절로 검증 · 둘 다 통과" $ok $boardText
        Check "비교 실행: 줄 수 · 토큰 표시" (([regex]::Matches($boardText, '\+1 -0')).Count -eq 2 -and ([regex]::Matches($boardText, '토큰 입력')).Count -eq $tokenRows) ""
        Save-MsmShot $app (Join-Path $OutDir "p5_c1_done.png")
        # 판에서 명령을 바꿔 다시 검증: Codex 작업 트리에서만 실패하게 한다.
        $bw = WindowWith "ReviewButton"
        (ById $bw "VerifyBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("cd | findstr claude || exit 3")
        Press (ById $bw "VerifyButton")
        $ok = WaitUntil { $t = AllText (WindowWith "ReviewButton"); $t -match '검증 실패\(종료 코드 3\)' -and ([regex]::Matches($t, '검증 통과')).Count -eq 1 } 60
        Check "비교 실행: 판에서 다시 검증 · $rival 만 실패(종료 코드 3)" $ok (AllText (WindowWith "ReviewButton"))
        $board = WindowWith "ReviewButton"
        Set-Content (Join-Path $OutDir "p5_c_$ContestWith.txt") (Text $codexId) -Encoding utf8
        Set-Content (Join-Path $OutDir "p5_c_claude.txt") (Text $claudeId) -Encoding utf8
        Check "비교 실행: 참가자 확인 질문 기록" $true ("${rival}: " + ($script:codexPrompts -join " || ") + " · Claude($($script:claudeAsks)): " + ($script:claudePrompts -join " || "))

        # 교차 리뷰: 저장소 허락을 한 번 묻는다.
        Press (ById $board "ReviewButton")
        $allowBtn = $null
        $deadline = (Get-Date).AddSeconds(15)
        do { foreach ($w in Windows) { $b = Buttons $w "허락하고 리뷰"; if ($b.Count) { $allowBtn = $b[0]; break } }; Start-Sleep -Milliseconds 300 } while (-not $allowBtn -and (Get-Date) -lt $deadline)
        Check "교차 리뷰: 저장소 허락을 물음" ($null -ne $allowBtn) ""
        if ($allowBtn) { Press $allowBtn }
        $items = @(Get-MsmListText $app)
        $claudeTitle = ($items | Where-Object { $_ -match "$contestName · Claude" } | Select-Object -First 1) -split ' \| ' | Select-Object -First 1
        $codexTitle = ($items | Where-Object { $_ -match "$contestName · $rival" } | Select-Object -First 1) -split ' \| ' | Select-Object -First 1
        $script:seenRun = $false
        $ok = WaitUntil { $script:seenRun -and (Item $claudeTitle) -notmatch '리뷰 중' -and (Item $codexTitle) -notmatch '리뷰 중' } 600 {
            if ((Item $claudeTitle) -match '리뷰 중' -or (Item $codexTitle) -match '리뷰 중') { $script:seenRun = $true }
        }
        Check "교차 리뷰: 두 참가자 리뷰가 돌고 끝남" $ok "Claude 쪽 '$(Item $claudeTitle)' · $rival 쪽 '$(Item $codexTitle)'"
        Check "교차 리뷰: 실패 없음" ((Item $claudeTitle) -notmatch '리뷰 실패' -and (Item $codexTitle) -notmatch '리뷰 실패') ""
        Save-MsmShot $app (Join-Path $OutDir "p5_c2_reviewed.png")

        # 고르기: 첫 줄(Claude)
        $board = WindowWith "ReviewButton"
        Press (Buttons $board "고르기")[0]
        $pickBtn = $null
        $deadline = (Get-Date).AddSeconds(10)
        # 확인 창은 주인 창 안쪽에 잡힌다. 제목 '하나 고르기' 인 창 요소를 찾아 그 안의 단추를 누른다.
        $winType = New-Object System.Windows.Automation.AndCondition @((Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::Window)), (Cond $UIA::NameProperty "하나 고르기"))
        do {
            foreach ($w in Windows) {
                $d = if ($w.Current.Name -eq "하나 고르기") { $w } else { $w.FindFirst($Tree::Descendants, $winType) }
                if ($d) { $b = Buttons $d "고르기"; if ($b.Count) { $pickBtn = $b[0]; $pickText = AllText $d; break } }
            }
            Start-Sleep -Milliseconds 300
        } while (-not $pickBtn -and (Get-Date) -lt $deadline)
        Check "고르기: 확인 창에 합치는 명령" ($pickText -match 'git -C' -and $pickText -match "msm/$contestName-claude") $pickText
        if ($pickBtn) { Press $pickBtn }
        Start-Sleep -Seconds 2
        $clip = try { Get-Clipboard -Raw } catch { $null }
        $items = @(Get-MsmListText $app)
        Check "고르기: $rival 세션이 닫힘" (-not ($items -match "$contestName · $rival")) ($items -join " // ")
        # 원격 · 서비스 세션처럼 클립보드가 없는 곳에서 돌리면 확인하지 못한다. 실패가 아니라 따로 적는다.
        if ($null -eq $clip) { Skip "고르기: 합치는 명령이 클립보드에" "이 실행 환경에서 클립보드를 읽을 수 없음" }
        else { Check "고르기: 합치는 명령이 클립보드에" ($clip -match "merge msm/$contestName-claude") "$clip" }
        Check "고르기: 작업 트리는 남아 있음" ((Test-Path $c1) -and (Test-Path $c2)) ""
        Save-MsmShot $app (Join-Path $OutDir "p5_c3_picked.png")

        # 정리: 고르지 않은 Codex 의 작업 트리 · 브랜치만 지운다.
        Check "정리: 고른 뒤 상태줄에 정리 표시" ((BarButton "ContestStatus") -match '비교 정리 1') "상태줄 '$(BarButton "ContestStatus")'"
        $board = WindowWith "CleanupButton"
        Press (ById $board "CleanupButton")
        $okBtn = $null; $cleanText = ""
        $cleanType = New-Object System.Windows.Automation.AndCondition @((Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::Window)), (Cond $UIA::NameProperty "비교 실행 정리"))
        $deadline = (Get-Date).AddSeconds(10)
        do {
            foreach ($w in Windows) {
                $d = if ($w.Current.Name -eq "비교 실행 정리") { $w } else { $w.FindFirst($Tree::Descendants, $cleanType) }
                if ($d) { $b = Buttons $d "지우기"; if ($b.Count) { $okBtn = $b[0]; $cleanText = AllText $d; break } }
            }
            Start-Sleep -Milliseconds 300
        } while (-not $okBtn -and (Get-Date) -lt $deadline)
        Check "정리: 확인 창에 $rival 폴더 · 브랜치만" ($cleanText -match "$contestName-$ContestWith" -and $cleanText -match "msm/$contestName-$ContestWith" -and $cleanText -notmatch "$contestName-claude") $cleanText
        if ($okBtn) { Press $okBtn }
        # 폴더를 지운 뒤 브랜치를 지우고, 다 끝나야 상태줄을 고친다. 상태줄이 바뀔 때까지 기다린다.
        $ok = WaitUntil { -not (Test-Path (Join-Path $raceTrees "$contestName-$ContestWith")) -and -not (BarButton "ContestStatus") } 90
        $branches = (git -C $race branch --list "msm/$contestName-*") -join ","
        Check "정리: $rival 작업 트리 · 브랜치가 지워짐" ($ok -and $branches -notmatch $ContestWith) "남은 브랜치: $branches"
        Check "정리: 고른 Claude 작업 트리 · 브랜치는 그대로" ((Test-Path $c1) -and $branches -match "msm/$contestName-claude") ""
        Check "정리: 상태줄 비교 실행 표시가 사라짐" (-not (BarButton "ContestStatus")) "상태줄 '$(BarButton "ContestStatus")'"
        Save-MsmShot $app (Join-Path $OutDir "p5_c4_cleaned.png")
    }

    # ── E. 작업판 작업 트리 (마지막: 새 세션이 칸을 차지한다) ──
    if (-not $SkipWorktrees) {
        Remove-Item $boardFile -ErrorAction SilentlyContinue
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        Check "작업 트리: 작업판 창 · 작업 트리 칸이 켜져 있음" ($bw -and (ById $bw "WorktreeBox").GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') ""
        if ($bw) {
            (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                "In this repository, create two files as two separate tasks: alpha.txt containing the single line alpha, and beta.txt containing the single line beta. Give each task its own worktree and a new claude session.")
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $script:spawnDialogs = 0; $script:answered = @{}
            $tasksNow = { if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) } else { @() } }
            $ok = WaitUntil {
                $t = & $tasksNow
                $t.Count -ge 2 -and @($t | Where-Object { $_.Branch -and $_.Status -eq 2 }).Count -ge 2
            } 720 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) {
                    $b = Buttons $w "만들고 맡기기"
                    if ($b.Count) { Press $b[0]; $script:spawnDialogs++; Start-Sleep -Seconds 2; break }
                    $b = Buttons $w "넣기"
                    if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break }
                }
                # 새 세션: 처음 여는 폴더의 신뢰 질문 · 커밋 같은 명령 허락에 Enter.
                foreach ($t in (& $tasksNow | Where-Object { $_.AssigneeId -and $_.Branch -and $_.Status -eq 1 })) {
                    $tail = Text $t.AssigneeId
                    $tail = $tail.Substring([math]::Max(0, $tail.Length - 1200))
                    $asking = ((Status $t.AssigneeTitle) -match '확인 필요') -or ($tail -match 'trust\s*the\s*files|Do\s*you\s*trust|Yes,\s*I\s*trust|Yes,\s*proceed')
                    if ($asking) {
                        $sig = "$($t.AssigneeId)/" + $tail.GetHashCode()
                        if (-not $script:answered.ContainsKey($sig)) { $script:answered[$sig] = 1; Send $t.AssigneeId @("key:Enter", "wait:300"); Start-Sleep -Seconds 2 }
                    }
                }
            }
            $tasks = & $tasksNow
            $summary = ($tasks | ForEach-Object { "$($_.Id) $($_.Status) $($_.Branch) [$("$($_.Result)".Substring(0, [math]::Min(60, "$($_.Result)".Length)))]" }) -join " // "
            Check "작업 트리: 확인 창(만들고 맡기기)을 일마다 한 번" ($script:spawnDialogs -eq 2) "$($script:spawnDialogs)번"
            Check "작업 트리: 일 둘이 각자 작업 트리에서 끝남" $ok $summary
            $branches = @(git -C $plan branch --list "msm/board-*" | ForEach-Object { $_.Trim(' ', '*', '+') })
            Check "작업 트리: 일마다 브랜치 msm/board-… 하나씩(다시 맡긴 것 없음)" ($branches.Count -eq 2) ($branches -join ", ")
            $alpha = $tasks | Where-Object { $_.Folder -and (Test-Path (Join-Path $_.Folder "alpha.txt")) } | Select-Object -First 1
            $beta = $tasks | Where-Object { $_.Folder -and (Test-Path (Join-Path $_.Folder "beta.txt")) } | Select-Object -First 1
            Check "작업 트리: alpha · beta 가 서로 다른 작업 트리에" ($alpha -and $beta -and $alpha.Id -ne $beta.Id) (($tasks | ForEach-Object { "$($_.Folder): " + ((Get-ChildItem $_.Folder -Name -ErrorAction SilentlyContinue) -join ",") }) -join " // ")
            Check "작업 트리: 원래 폴더는 그대로" (-not (Test-Path (Join-Path $plan "alpha.txt")) -and -not (Test-Path (Join-Path $plan "beta.txt"))) ""
            $committed = @($branches | Where-Object { [int](git -C $plan rev-list --count "main..$_") -ge 1 })
            Check "작업 트리: 각 브랜치에 커밋" ($committed.Count -ge 2) (($branches | ForEach-Object { "$_=" + (git -C $plan rev-list --count "main..$_") }) -join ", ")
            Save-MsmShot $app (Join-Path $OutDir "p5_e_worktrees.png")

            # 창: 일을 골라 합치는 명령 복사 · 작업 트리 지우기
            $first = $tasks | Where-Object { $_.Branch } | Select-Object -First 1
            $items = @($bw.FindAll($Tree::Descendants, (Cond $UIA::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem))))
            $item = $items | Where-Object { (AllText $_) -match $first.Id } | Select-Object -First 1
            if ($item) { $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500 }
            Press (ById $bw "MergeButton"); Start-Sleep -Seconds 1
            # 다른 프로그램이 클립보드를 잡고 있으면 읽기가 실패한다. 몇 번 다시 읽고, 끝내 못 읽으면 확인 못 함으로 둔다.
            $clip = $null
            foreach ($i in 1..5) { try { $clip = Get-Clipboard -Raw -ErrorAction Stop; break } catch { Start-Sleep -Milliseconds 400 } }
            if ($null -eq $clip) { Skip "작업 트리: 합치는 명령이 클립보드에" "클립보드를 읽을 수 없음" }
            else { Check "작업 트리: 합치는 명령이 클립보드에" ("$clip" -match [regex]::Escape("merge $($first.Branch)")) "$clip" }
            Press (ById $bw "CleanButton")
            $confirmed = WaitUntil { foreach ($w in Windows) { $b = Buttons $w "지우기"; if ($b.Count) { $script:cleanText = AllText $w; Press $b[0]; return $true } }; $false } 10
            # 폴더 → 브랜치 → 판 표시 순서로 지운다. 셋 다 끝나기를 기다린다.
            WaitUntil { -not (Test-Path $first.Folder) -and -not (git -C $plan branch --list $first.Branch) -and (& $tasksNow | Where-Object Id -eq $first.Id).WorktreeRemoved } 30 | Out-Null
            $gone = -not (Test-Path $first.Folder)
            $branchLeft = git -C $plan branch --list $first.Branch
            $after = & $tasksNow | Where-Object Id -eq $first.Id
            Check "작업 트리: 지우기 확인 창에 폴더 · 브랜치" ($confirmed -and $script:cleanText -match [regex]::Escape($first.Branch)) "$($script:cleanText)"
            Check "작업 트리: 폴더 · 브랜치가 지워지고 판에 표시" ($gone -and -not $branchLeft -and $after.WorktreeRemoved) "폴더 남음 $(-not $gone) · 브랜치 '$branchLeft' · 표시 $($after.WorktreeRemoved)"
            Check "작업 트리: 다른 일의 작업 트리는 그대로" (@($tasks | Where-Object { $_.Branch -and $_.Id -ne $first.Id -and (Test-Path $_.Folder) }).Count -ge 1) ""
        }
    }

    # ── F. 작업판 검증 통과 조건 ──
    if (-not $SkipVerify) {
        # 앱이 판을 들고 있어 파일을 지워도 앞 단계의 일이 다시 적힌다. 지금 있는 일은 빼고 본다.
        $tasksNow = { if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) } else { @() } }
        $oldIds = @(& $tasksNow | ForEach-Object { $_.Id })
        $mark = Join-Path $OutDir "verify-mark"
        Remove-Item $mark -ErrorAction SilentlyContinue
        # 앱이 돌릴 때(MSM_VERIFY=1)만 처음 한 번 일부러 실패한다. 세션이 스스로 돌려 보면 표시 파일을 만들지 않는다.
        $verifyCommand = "if `"%MSM_VERIFY%`"==`"1`" if not exist `"$mark`" (type nul > `"$mark`" & echo first board check fails on purpose & exit /b 1) & findstr /x gamma gamma.txt"
        # 앞 단계의 planner 가 정리를 마치고 입력을 기다릴 때까지. 그 사이 뜬 확인 창(더 맡기기)은 닫는다.
        WaitUntil { (Status "planner") -match '입력 대기' -and -not @(Windows | Where-Object { (Buttons $_ "취소").Count }).Count } 180 {
            if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
            foreach ($w in Windows) { $b = Buttons $w "취소"; if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break } }
        } | Out-Null
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        $verifyReady = $bw -and (WaitUntil { (ById $bw "VerifyBox").Current.IsEnabled } 20)
        if (-not $verifyReady) { Check "검증: 작업판 창의 검증 명령 칸이 켜짐" $false (($(foreach ($w in Windows) { $w.Current.Name })) -join " / ") }
        if ($verifyReady) {
            (ById $bw "VerifyBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($verifyCommand)
            Press (ById $bw "VerifySaveButton"); Start-Sleep -Seconds 1
            $saved = Get-Content $settingsFile -Raw -Encoding UTF8 | ConvertFrom-Json
            $entry = @($saved.Delegate.BoardVerify) | Where-Object { $_.Command -eq $verifyCommand }
            Check "검증: 작업판 창에서 저장소 검증 명령 저장" ($entry -and $entry.Path -like "*orch-plan*") "$(@($saved.Delegate.BoardVerify) | ConvertTo-Json -Compress)"
            (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                "In this repository, as a single task in its own worktree and a new claude session, create gamma.txt containing the single line gamma.")
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $script:spawnText = ""; $script:answered = @{}
            $newTasks = { @(& $tasksNow | Where-Object { $_.Id -notin $oldIds }) }
            $ok = WaitUntil {
                $t = & $newTasks
                @($t | Where-Object { $_.Branch -and $_.Status -in 2, 3 -and -not $_.Verifying }).Count -ge 1
            } 900 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) {
                    $b = Buttons $w "만들고 맡기기"
                    if ($b.Count) { $script:spawnText = AllText $w; Press $b[0]; Start-Sleep -Seconds 2; break }
                    $b = Buttons $w "넣기"
                    if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break }
                }
                foreach ($t in (& $newTasks | Where-Object { $_.AssigneeId -and $_.Branch -and $_.Status -eq 1 })) {
                    $tail = Text $t.AssigneeId
                    $tail = $tail.Substring([math]::Max(0, $tail.Length - 1200))
                    $asking = ((Status $t.AssigneeTitle) -match '확인 필요') -or ($tail -match 'trust\s*the\s*files|Do\s*you\s*trust|Yes,\s*I\s*trust|Yes,\s*proceed')
                    if ($asking) {
                        $sig = "$($t.AssigneeId)/" + $tail.GetHashCode()
                        if (-not $script:answered.ContainsKey($sig)) { $script:answered[$sig] = 1; Send $t.AssigneeId @("key:Enter", "wait:300"); Start-Sleep -Seconds 2 }
                    }
                }
            }
            $task = & $newTasks | Where-Object { $_.Branch } | Select-Object -First 1
            $summary = if ($task) { "$($task.Id) 상태 $($task.Status) 다시 $($task.Retries) [$($task.VerifyNote)]" } else { "일 없음" }
            Check "검증: 맡길 때 확인 창에 검증 명령" ($script:spawnText -match 'findstr /x gamma') ""
            Check "검증: 일이 끝남(검증 통과)" ($ok -and $task.Status -eq 2) $summary
            Check "검증: 앱이 검증을 돌렸고 처음엔 실패" (Test-Path $mark) ""
            Check "검증: 실패하자 같은 세션에 한 번 다시 맡김" ($task.Retries -eq 1) $summary
            # 긴 붙여넣기는 Claude Code 화면에서 접혀 보여, 앱 기록으로 본다(글의 내용은 단위 시험이 본다).
            $log = Join-Path $env:LOCALAPPDATA ("MultiSessionManager\logs\app-{0:yyyyMMdd}.log" -f (Get-Date))
            $handBack = if ($task -and (Test-Path $log)) { Select-String -Path $log -SimpleMatch "작업판 다시 맡김 $($task.Id) → $($task.AssigneeId) $($task.RequestId)" | Select-Object -Last 1 } else { $null }
            Check "검증: 실패 출력을 붙여 같은 세션에 다시 넣음" ($handBack -and "$handBack" -notmatch '출력 0자') "$handBack"
            Check "검증: 판에 통과 기록" ("$($task.VerifyNote)" -match '통과') $summary
            Check "검증: 작업 트리에 gamma.txt" ($task.Folder -and (Test-Path (Join-Path $task.Folder "gamma.txt"))) ""
            $listText = AllText $bw
            Check "검증: 창에 검증 줄이 보임" ($listText -match '검증:') ""
            Save-MsmShot $app (Join-Path $OutDir "p5_f_verify.png")
            try { $bw.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
        }
    }
    # ── G. 작업판 순서 · 맡기기 예약 ──
    if (-not $SkipOrder) {
        $tasksNow = { if (Test-Path $boardFile) { @(Get-Content $boardFile -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ }) } else { @() } }
        $oldIds = @(& $tasksNow | ForEach-Object { $_.Id })
        WaitUntil { (Status "planner") -match '입력 대기' -and -not @(Windows | Where-Object { (Buttons $_ "취소").Count }).Count } 180 {
            if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
            foreach ($w in Windows) { $b = Buttons $w "취소"; if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break } }
        } | Out-Null
        AppMenu "작업판…"
        $bw = WindowWith "GoalBox" 10
        if ($bw -and (WaitUntil { (ById $bw "VerifyBox").Current.IsEnabled } 20)) {
            # F 의 검증 명령을 비운다(이 단계는 순서만 본다).
            (ById $bw "VerifyBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("")
            Press (ById $bw "VerifySaveButton"); Start-Sleep -Seconds 1
        }
        if ($bw) {
            (ById $bw "GoalBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
                "In this repository, as two tasks that each get their own worktree and a new claude session: task 1 creates delta.txt containing the single line delta. Task 2 must run after task 1 (pass task 1's id in after): it appends a second line epsilon to delta.txt. Add both tasks and assign both right away, then wait.")
            Press (Buttons $bw "나눠 맡기기" | Select-Object -Last 1)
            $script:spawnDialogs = 0; $script:answered = @{}
            $newTasks = { @(& $tasksNow | Where-Object { $_.Id -notin $oldIds }) }
            $script:sawQueued = $false
            $ok = WaitUntil {
                $t = & $newTasks
                if (@($t | Where-Object { $_.Queue -and $_.Status -eq 0 }).Count) { $script:sawQueued = $true }
                $t.Count -ge 2 -and @($t | Where-Object { $_.Branch -and $_.Status -eq 2 }).Count -ge 2
            } 900 {
                if ((Status "planner") -match '확인 필요') { Send "s0" @("wait:500", "key:Enter"); Start-Sleep -Seconds 2 }
                foreach ($w in Windows) {
                    $b = Buttons $w "만들고 맡기기"
                    if ($b.Count) { Press $b[0]; $script:spawnDialogs++; Start-Sleep -Seconds 2; break }
                    $b = Buttons $w "넣기"
                    if ($b.Count) { Press $b[0]; Start-Sleep -Seconds 1; break }
                }
                foreach ($t in (& $newTasks | Where-Object { $_.AssigneeId -and $_.Branch -and $_.Status -eq 1 })) {
                    $tail = Text $t.AssigneeId
                    $tail = $tail.Substring([math]::Max(0, $tail.Length - 1200))
                    $asking = ((Status $t.AssigneeTitle) -match '확인 필요') -or ($tail -match 'trust\s*the\s*files|Do\s*you\s*trust|Yes,\s*I\s*trust|Yes,\s*proceed')
                    if ($asking) {
                        $sig = "$($t.AssigneeId)/" + $tail.GetHashCode()
                        if (-not $script:answered.ContainsKey($sig)) { $script:answered[$sig] = 1; Send $t.AssigneeId @("key:Enter", "wait:300"); Start-Sleep -Seconds 2 }
                    }
                }
            }
            $tasks = & $newTasks
            $summary = ($tasks | ForEach-Object { "$($_.Id) $($_.Status) after=[$($_.After -join ',')] $($_.Branch)" }) -join " // "
            $second = $tasks | Where-Object { @($_.After).Count -ge 1 } | Select-Object -First 1
            $first = if ($second) { $tasks | Where-Object { $_.Id -eq @($second.After)[0] } | Select-Object -First 1 } else { $null }
            Check "순서: planner 가 둘째 일에 앞선 일(after)을 적음" ($second -and $first) $summary
            Check "순서: 둘째 일이 예약됨(앞선 일이 끝나기 전)" $script:sawQueued $summary
            Check "순서: 두 일 모두 끝남" $ok $summary
            Check "순서: 확인 창은 맡길 때와 예약할 때 한 번씩(자동으로 넘길 때는 묻지 않음)" ($script:spawnDialogs -eq 2) "$($script:spawnDialogs)번"
            $log = Join-Path $env:LOCALAPPDATA ("MultiSessionManager\logs\app-{0:yyyyMMdd}.log" -f (Get-Date))
            $auto = if ($second -and (Test-Path $log)) { Select-String -Path $log -SimpleMatch "작업판 자동 맡김 $($second.Id)" | Select-Object -Last 1 } else { $null }
            Check "순서: 앞선 일이 끝나자 앱이 둘째를 맡김" ([bool]$auto) "$auto"
            $lines = if ($second -and $second.Folder) { @(Get-Content (Join-Path $second.Folder "delta.txt") -ErrorAction SilentlyContinue) } else { @() }
            Check "순서: 둘째 작업 트리가 첫째 브랜치에서 시작(delta · epsilon)" ($lines -contains "delta" -and $lines -contains "epsilon") ($lines -join "|")
            $contains = if ($first -and $second) { git -C $plan merge-base --is-ancestor $first.Branch $second.Branch; $LASTEXITCODE -eq 0 } else { $false }
            Check "순서: 둘째 브랜치에 첫째 커밋이 들어 있음" $contains "$($first.Branch) → $($second.Branch)"
            Save-MsmShot $app (Join-Path $OutDir "p5_g_order.png")
            if (-not $SkipMerge -and $ok) {
                # H. 합친 뒤 돌릴 저장소 검증 명령(둘째 일의 줄이 main 에 들어왔는지).
                (ById $bw "VerifyBox").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("findstr /c:epsilon delta.txt")
                Press (ById $bw "VerifySaveButton"); Start-Sleep -Seconds 1
                $script:mergeText = ""; $script:cleanText = ""
                Press (ById $bw "MergeAllButton")
                $asked = WaitUntil { foreach ($w in Windows) { $b = Buttons $w "합치기"; if ($b.Count) { $script:mergeText = AllText $w; Press $b[0]; return $true } }; $false } 20
                Check "합치기: 확인 창에 두 일 · main · 검증 명령" ($asked -and $script:mergeText -match 'main' -and $script:mergeText -match [regex]::Escape($first.Branch) -and $script:mergeText -match [regex]::Escape($second.Branch) -and $script:mergeText -match 'findstr') "$($script:mergeText)"
                $cleanAsked = WaitUntil { foreach ($w in Windows) { $b = Buttons $w "지우기"; if ($b.Count) { $script:cleanText = AllText $w; Press $b[0]; return $true } }; $false } 120
                Check "합치기: 검증 통과 뒤 작업 트리 지우기를 물음" ($cleanAsked -and $script:cleanText -match '합친 일의 작업 트리') "$($script:cleanText)"
                $merged = WaitUntil { @(& $tasksNow | Where-Object { $_.Id -in @($first.Id, $second.Id) -and $_.MergedInto -eq 'main' -and $_.WorktreeRemoved }).Count -eq 2 } 60
                Check "합치기: 판에 두 일 모두 main 에 합침 · 작업 트리 지움" $merged (((& $tasksNow) | ForEach-Object { "$($_.Id) $($_.MergedInto) $($_.WorktreeRemoved)" }) -join " // ")
                $rootLines = @(Get-Content (Join-Path $plan "delta.txt") -ErrorAction SilentlyContinue)
                Check "합치기: main 에 delta · epsilon" ($rootLines -contains "delta" -and $rootLines -contains "epsilon") ($rootLines -join "|")
                $subjects = @(git -C $plan log --format=%s -n 5)
                $order = @($subjects | Where-Object { $_ -like "작업판 t-*" })
                Check "합치기: 합치기 커밋이 순서대로(첫째 다음 둘째)" ($order.Count -ge 2 -and $order[0] -like "*$($second.Id)*" -and $order[1] -like "*$($first.Id)*") ($subjects -join " // ")
                $left = @(git -C $plan branch --list "msm/board-*")
                Check "합치기: 두 일의 브랜치 · 폴더가 지워짐" (-not (Test-Path $first.Folder) -and -not (Test-Path $second.Folder) -and -not ($left -match [regex]::Escape($second.Branch))) ($left -join ",")
                $info = (ById $bw "MergeInfoText").Current.Name
                Check "합치기: 창에 결과 한 줄(합쳤습니다 · 검증 통과)" ($info -match '합쳤습니다' -and $info -match '검증 통과') $info
                $auto = @(Get-ChildItem (Join-Path $OutDir "reports") -Filter "board-*.md" -ErrorAction SilentlyContinue | Where-Object { (Get-Content $_.FullName -Raw -Encoding UTF8) -match [regex]::Escape($second.Id) })
                Check "보고서: 모두 끝남 때 저절로 남김" ($auto.Count -ge 1) "$($auto.Count)개"
                Save-MsmShot $app (Join-Path $OutDir "p5_h_merge.png")
            }
            try { $bw.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
        }
    }
}
finally {
    try { Stop-MsmApp $app } catch { "앱 종료: $_" }
    # 시험이 만든 Codex 대화를 지운다(작업 트리에서 연 것만).
    Get-ChildItem (Join-Path $env:USERPROFILE ".codex\sessions") -Recurse -Filter "rollout-*.jsonl" -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -gt $started } | ForEach-Object {
            $head = Get-Content $_.FullName -TotalCount 1 -Encoding UTF8
            if ($head -like "*race-worktrees*") {
                $id = ($head | ConvertFrom-Json).payload.id
                if ($id) { codex delete --force $id 2>$null | Out-Null; "Codex 대화 지움 $id" }
            }
        }
    # Codex 가 신뢰 목록에 더한 실습 폴더 항목만 뺀다(그 밖의 변경은 건드리지 않는다).
    # 작업판 작업 트리: 남은 것을 git 으로 지운다(이 시험이 만든 저장소다).
    if (Test-Path (Join-Path $plan ".git")) {
        foreach ($b in @(git -C $plan branch --list "msm/board-*" | ForEach-Object { $_.Trim(' ', '*', '+') })) {
            $wt = Join-Path $planTrees ($b -replace '^msm/', '')
            if (Test-Path $wt) { git -C $plan worktree remove --force $wt 2>$null }
            git -C $plan branch -D $b 2>$null | Out-Null
        }
    }
    if ($null -ne $codexBefore -and (Test-Path $codexConfig)) {
        # Codex 는 작업 트리를 원본 저장소(race) 이름으로 적기도 한다. 둘 다 뺀다.
        python (Join-Path $PSScriptRoot "untrust_codex.py") $codexConfig "msm-demo\race"
    }
    if (-not $SkipContest -and $ContestWith -eq "agy") {
        python (Join-Path $PSScriptRoot "forget_agy.py") "msm-demo/race" ([DateTimeOffset]$started).ToUnixTimeSeconds()
    }
}

$results | Export-Csv (Join-Path $OutDir "results.csv") -NoTypeInformation -Encoding utf8
$skipped = @($results | Where-Object { $null -eq $_.Ok }).Count
"--- {0}/{1} PASS · 확인 못 함 {2} · 결과와 캡처: {3}" -f @($results | Where-Object { $_.Ok -eq $true }).Count, ($results.Count - $skipped), $skipped, $OutDir
if (@($results | Where-Object { $_.Ok -eq $false }).Count) { exit 1 }
