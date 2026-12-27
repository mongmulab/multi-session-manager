param(
    [string]$Exe = (Join-Path $PSScriptRoot "..\..\src\MultiSessionManager\bin\Debug\net9.0-windows\MultiSessionManager.exe"),
    [string]$OutDir = (Join-Path $env:TEMP "msm-e2e-codexprobe"),
    [string]$ConfigDir = (Join-Path $env:TEMP "msm-e2e-config"),
    [string]$Folder = "D:\lab\msm-demo\codex-test",
    [string[]]$Before = @()   # 지시 전에 칸에 넣을 글(예: 포커스 알림 "`e[I")
)
# 앱 안에서 Codex 한 턴의 끝이 앱에 닿는지 본다. 앱 로그의 "터미널 알림" 줄과 목록 상태로 판정한다.
$ErrorActionPreference = "Stop"
Import-Module (Join-Path $PSScriptRoot "AppDriver.psm1") -Force
New-Item -ItemType Directory -Force $OutDir, $Folder | Out-Null
$state = Join-Path $OutDir "state.json"
$settingsFile = Join-Path $OutDir "settings.json"
@{ Version = 1; Sessions = @(@{ Id = "c0"; Title = "probe"; WorkingDirectory = $Folder; Agent = "codex" }); ActiveSessionId = "c0"; Layout = @{ Mode = 1; Slots = @("c0"); Focus = 0; ColumnRatio = 0.5; RowRatio = 0.5 } } | ConvertTo-Json -Depth 5 | Set-Content $state -Encoding utf8
@{ Language = "ko"; WelcomeShown = $true; ShowUsage = $false; AgyPluginAsked = $true } | ConvertTo-Json | Set-Content $settingsFile -Encoding utf8
$probe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $probe.Start(); $Port = $probe.LocalEndpoint.Port; $probe.Stop()
$token = -join ((1..32) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) })
$testEnv = Get-MsmTestEnvironment $ConfigDir
$testEnv["MSM_SETTINGS_FILE"] = $settingsFile
$testEnv["WEBVIEW2_USER_DATA_FOLDER"] = Join-Path $OutDir "webview2"
$testEnv["MSM_TEST_CONTROL_PORT"] = "$Port"
$testEnv["MSM_TEST_CONTROL_TOKEN"] = $token
function Ctl([string]$op, [hashtable]$body = @{}) {
    $json = [System.Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/test/$token/$op" -Body $json -ContentType "application/json; charset=utf-8" -TimeoutSec 30
}
function Text { try { [string](Ctl "text" @{ id = "c0" }).value } catch { "" } }
$log = Join-Path $env:LOCALAPPDATA "MultiSessionManager\logs\app-$(Get-Date -Format yyyyMMdd).log"
$logStart = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }
$started = Get-Date
$app = Start-MsmApp -Exe $Exe -State $state -Environment $testEnv
try {
    $deadline = (Get-Date).AddSeconds(90); $answered = 0; $stable = 0
    while ((Get-Date) -lt $deadline) {
        $t = Text; $tail = $t.Substring([math]::Max(0, $t.Length - 1500))
        if ($answered -lt 4 -and $tail -match 'Trust\s*and\s*continue|Continue\s*without\s*trusting' -and $tail.LastIndexOf('enter') -gt $tail.Length - 300) {
            $key = if ($tail -match 'Continue\s*without\s*trusting') { "3" } else { "`r" }
            Ctl "input" @{ id = "c0"; data = $key } | Out-Null; $answered++; Start-Sleep 2; continue
        }
        # 훅 검토 질문은 입력칸이 보인 뒤에 뜰 수 있다. 질문이 없고 입력칸이 몇 초 그대로일 때 넘어간다.
        if ($tail -match 'Ask\s*Codex|for\s*shortcuts' -and $tail -notmatch 'Hooks\s*need\s*review|enter\s*confirm') { $stable++; if ($stable -ge 5) { break } } else { $stable = 0 }
        Start-Sleep -Milliseconds 700
    }
    foreach ($b in $Before) { Ctl "input" @{ id = "c0"; data = $b } | Out-Null; Start-Sleep -Milliseconds 300 }
    Ctl "input" @{ id = "c0"; data = "What is 20000 plus 4321? Reply with the number only." } | Out-Null
    Start-Sleep -Milliseconds 700
    Ctl "input" @{ id = "c0"; data = "`r" } | Out-Null
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline -and (Text) -notmatch 'Worked\s*for') { Start-Sleep 1 }
    Start-Sleep 5
    "턴 끝 화면: " + [bool]((Text) -match 'Worked\s*for') + " · 신뢰 응답 $answered"
    "목록: " + (@(Get-MsmListText $app) -join " // ")
    Set-Content (Join-Path $OutDir "codex.txt") (Text) -Encoding utf8
}
finally {
    try { Stop-MsmApp $app } catch { "앱 종료: $_" }
    $fs = [System.IO.File]::Open($log, 'Open', 'Read', 'ReadWrite'); $fs.Seek($logStart, 'Begin') | Out-Null
    $new = (New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)).ReadToEnd(); $fs.Close()
    "앱 로그(알림 · 세션):"; $new -split "`n" | Where-Object { $_ -match '터미널 알림|세션 시작|대화 묶음' }
    # 이 시도가 만든 Codex 대화만 지운다.
    Get-ChildItem (Join-Path $env:USERPROFILE ".codex\sessions") -Recurse -Filter "rollout-*.jsonl" -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -gt $started } | ForEach-Object {
            $head = Get-Content $_.FullName -TotalCount 1 -Encoding UTF8
            if ($head -like "*codex-test*") { $id = ($head | ConvertFrom-Json).payload.id; if ($id) { codex delete --force $id 2>$null | Out-Null; "Codex 대화 지움 $id" } }
        }
}
