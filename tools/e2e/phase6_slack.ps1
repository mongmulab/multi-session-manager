param(
    [string]$Exe = (Join-Path $PSScriptRoot "..\..\src\MultiSessionManager\bin\Debug\net9.0-windows\MultiSessionManager.exe"),
    [string]$OutDir = (Join-Path $env:TEMP "msm-e2e-phase6"),
    [string]$ConfigDir = (Join-Path $env:TEMP "msm-e2e-config"),
    [string]$DemoRoot = "D:\lab\msm-demo",
    [switch]$ReuseConfig  # 앞에서 만든 시험 설정을 그대로 쓴다(복사에 10분쯤 걸린다)
)
# 6단계 E2E: Slack 연결 1단계를 실제 앱으로 돌린다. 진짜 Slack 대신 이 PC 안의 가짜 Slack(HTTP + WebSocket)에 붙인다.
#  연결 · hello · ack → "목록" · "보기" 답 → 다른 사람 · 채널 메시지 무시 → Claude 턴 끝 알림(화면 포함) → 비밀값 가림 → 다시 연결
# 토큰은 시험용 이름(MSM_CRED_PREFIX)으로 자격 증명 관리자에 넣고, 끝나면 지운다.
$ErrorActionPreference = "Stop"
Import-Module (Join-Path $PSScriptRoot "AppDriver.psm1") -Force
Add-Type @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class FakeSlack {
  HttpListener listener = new HttpListener();
  WebSocket socket;
  public string Base;
  public int Opens;
  public List<string> Posts = new List<string>();
  public List<string> Updates = new List<string>();
  public List<string> Acks = new List<string>();
  public List<string> Calls = new List<string>();

  public FakeSlack(int port) {
    Base = "http://localhost:" + port + "/";
    listener.Prefixes.Add(Base);
    listener.Start();
    Task.Run(new Func<Task>(Serve));
  }

  async Task Serve() {
    while (listener.IsListening) {
      HttpListenerContext ctx;
      try { ctx = await listener.GetContextAsync(); } catch { return; }
      var c = ctx;
      var ignored = Task.Run(new Func<Task>(() => Handle(c)));
    }
  }

  async Task Handle(HttpListenerContext ctx) {
    if (ctx.Request.IsWebSocketRequest) {
      var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
      socket = ws;
      await Send("{\"type\":\"hello\"}");
      var buf = new byte[8192];
      try {
        while (ws.State == WebSocketState.Open) {
          var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
          if (r.MessageType == WebSocketMessageType.Close) break;
          lock (Acks) Acks.Add(Encoding.UTF8.GetString(buf, 0, r.Count));
        }
      } catch { }
      return;
    }
    var path = ctx.Request.Url.AbsolutePath;
    var body = new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEnd();
    var auth = ctx.Request.Headers["Authorization"] ?? "";
    lock (Calls) Calls.Add(path + " " + auth.Split(' ')[0]);
    string reply;
    if (path.EndsWith("apps.connections.open")) {
      Interlocked.Increment(ref Opens);
      reply = "{\"ok\":true,\"url\":\"" + Base.Replace("http", "ws") + "ws\"}";
    } else if (path.EndsWith("conversations.open")) {
      reply = "{\"ok\":true,\"channel\":{\"id\":\"D0E2EDM\"}}";
    } else if (path.EndsWith("chat.postMessage")) {
      lock (Posts) Posts.Add(auth + " " + body);
      reply = "{\"ok\":true}";
    } else if (path.EndsWith("chat.update")) {
      lock (Updates) Updates.Add(body);
      reply = "{\"ok\":true}";
    } else if (path.EndsWith("auth.test")) {
      reply = "{\"ok\":true,\"team\":\"e2e\",\"user\":\"bot\"}";
    } else reply = "{\"ok\":false,\"error\":\"unknown_method\"}";
    var bytes = Encoding.UTF8.GetBytes(reply);
    ctx.Response.ContentType = "application/json";
    ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    ctx.Response.Close();
  }

  public Task Send(string json) {
    var b = Encoding.UTF8.GetBytes(json);
    return socket.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, CancellationToken.None);
  }
  public bool Connected { get { return socket != null && socket.State == WebSocketState.Open; } }
  public void Push(string json) { Send(json).Wait(5000); }
  public string[] PostsSnapshot() { lock (Posts) return Posts.ToArray(); }
  public string[] AcksSnapshot() { lock (Acks) return Acks.ToArray(); }
  public void Stop() { try { listener.Stop(); listener.Close(); } catch { } }

  // 앱과 같은 방식(UTF-8)으로 자격 증명 관리자에 넣고 지운다.
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct Credential {
    public int Flags; public int Type; public string TargetName; public string Comment;
    public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
    public int CredentialBlobSize; public IntPtr CredentialBlob; public int Persist;
    public int AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName;
  }
  [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern bool CredWrite(ref Credential c, int flags);
  [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern bool CredDelete(string target, int type, int flags);
  public static void WriteCred(string target, string value) {
    var bytes = Encoding.UTF8.GetBytes(value);
    var blob = Marshal.AllocHGlobal(bytes.Length);
    Marshal.Copy(bytes, 0, blob, bytes.Length);
    var c = new Credential { Type = 1, TargetName = target, CredentialBlobSize = bytes.Length, CredentialBlob = blob, Persist = 2, UserName = "e2e" };
    try { if (!CredWrite(ref c, 0)) throw new Exception("CredWrite " + Marshal.GetLastWin32Error()); } finally { Marshal.FreeHGlobal(blob); }
  }
  public static void DeleteCred(string target) { CredDelete(target, 1, 0); }
}
"@

New-Item -ItemType Directory -Force $OutDir | Out-Null
$state = Join-Path $OutDir "state.json"
$settingsFile = Join-Path $OutDir "settings.json"
$plan = Join-Path $DemoRoot "orch-plan"
Remove-Item (Join-Path $plan "kiwi.txt"), (Join-Path $plan "lime.txt") -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $plan | Out-Null
if (-not ($ReuseConfig -and (Test-Path (Join-Path $ConfigDir "settings.json")))) {
    python (Join-Path $PSScriptRoot "clone_config.py") $ConfigDir "--permission-mode=acceptEdits" ($plan -replace '\\', '/')
    if ($LASTEXITCODE) { throw "시험 설정을 만들지 못했습니다" }
}

function FreePort() { $p = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0); $p.Start(); $n = $p.LocalEndpoint.Port; $p.Stop(); $n }
$slackPort = FreePort
$fake = [FakeSlack]::new($slackPort)
$credPrefix = "MSME2E-" + [guid]::NewGuid().ToString("N").Substring(0, 8)
$me = "U0E2ETEST1"
[FakeSlack]::WriteCred("${credPrefix}:slack-app-token", "xapp-e2e-app-token-000000000000")
[FakeSlack]::WriteCred("${credPrefix}:slack-bot-token", "xoxb-e2e-bot-token-000000000000")

$testEnv = Get-MsmTestEnvironment $ConfigDir
$testEnv["MSM_SETTINGS_FILE"] = $settingsFile
$testEnv["WEBVIEW2_USER_DATA_FOLDER"] = Join-Path $OutDir "webview2"
$testEnv["MSM_SLACK_API"] = $fake.Base + "api/"
$testEnv["MSM_CRED_PREFIX"] = $credPrefix
$Port = FreePort
$controlToken = -join ((1..32) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) })
$testEnv["MSM_TEST_CONTROL_PORT"] = "$Port"
$testEnv["MSM_TEST_CONTROL_TOKEN"] = $controlToken

@{ Version = 1; Sessions = @(@{ Id = "s0"; Title = "planner"; WorkingDirectory = $plan; Agent = "claude"; AgentSessionId = [guid]::NewGuid().ToString() })
   ActiveSessionId = "s0"; Layout = @{ Mode = 1; Slots = @("s0"); Focus = 0; ColumnRatio = 0.5; RowRatio = 0.5 } } |
    ConvertTo-Json -Depth 5 | Set-Content $state -Encoding utf8
@{
    Language = "ko"; WelcomeShown = $true; ShowUsage = $false; AgyPluginAsked = $true
    Slack = @{ Enabled = $true; UserId = $me; NotifyDone = $true; WhenLooking = $true; NoticeLines = 15; AllowInput = $true }
} | ConvertTo-Json -Depth 6 | Set-Content $settingsFile -Encoding utf8

$results = [System.Collections.Generic.List[object]]::new()
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    $results.Add([pscustomobject]@{ Check = $Name; Ok = $Ok; Detail = $Detail })
    "{0} {1} — {2}" -f ($(if ($Ok) { "PASS" } else { "FAIL" })), $Name, $Detail
}
function Ctl([string]$op, [hashtable]$body = @{}) {
    $json = [System.Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Compress))
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/test/$controlToken/$op" -Body $json -ContentType "application/json; charset=utf-8" -TimeoutSec 30
}
function Text([string]$id) { try { $t = (Ctl "text" @{ id = $id }).value } catch { $t = $null }; if ($null -eq $t) { "" } else { [string]$t } }
function WaitUntil([scriptblock]$Done, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do { if (& $Done) { return $true }; Start-Sleep -Milliseconds 400 } while ((Get-Date) -lt $deadline)
    [bool](& $Done)
}
$script:n = 0
function Event([string]$user, [string]$channelType, [string]$text, [int]$AgeSeconds = 0) {
    $script:n++
    $ts = ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000.0 - $AgeSeconds).ToString("F6", [Globalization.CultureInfo]::InvariantCulture)
    @{ envelope_id = "env-$($script:n)"; type = "events_api"
       payload = @{ event_id = "Ev$($script:n)"; event = @{ type = "message"; user = $user; channel = "D0E2EDM"; channel_type = $channelType; text = $text; ts = $ts } } } |
        ConvertTo-Json -Depth 5 -Compress
}
# 받은 메시지의 버튼을 누른다(Socket Mode 의 interactive · block_actions 봉투). 누른 뒤 새로 온 답 하나.
function Press([string]$post, [string]$actionId, [string]$user = $me, [int]$Seconds = 20) {
    $j = $post.Substring($post.IndexOf('{')) | ConvertFrom-Json
    $button = @($j.blocks | Where-Object { $_.type -eq 'actions' } | ForEach-Object { $_.elements } | Where-Object { $_.action_id -eq $actionId }) | Select-Object -First 1
    if (-not $button) { return $null }
    $script:n++
    $ts = ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000.0).ToString("F6", [Globalization.CultureInfo]::InvariantCulture)
    $env = @{ envelope_id = "env-$($script:n)"; type = "interactive"
        payload = @{ type = "block_actions"; user = @{ id = $user }; channel = @{ id = "D0E2EDM" }
            container = @{ type = "message"; message_ts = "1700000000.$($script:n)"; channel_id = "D0E2EDM" }
            message = @{ ts = "1700000000.$($script:n)"; blocks = $j.blocks }
            actions = @(@{ action_id = $actionId; value = $button.value; text = $button.text; action_ts = $ts }) } } |
        ConvertTo-Json -Depth 12 -Compress
    $before = $fake.PostsSnapshot().Count
    $fake.Push($env)
    if (WaitUntil { $fake.PostsSnapshot().Count -gt $before } $Seconds) { $fake.PostsSnapshot()[$before] } else { $null }
}
# 보낸 뒤 새로 온 답 하나(없으면 $null)
function Ask([string]$user, [string]$channelType, [string]$text, [int]$Seconds = 15, [int]$AgeSeconds = 0) {
    $before = $fake.PostsSnapshot().Count
    $fake.Push((Event $user $channelType $text $AgeSeconds))
    if (WaitUntil { $fake.PostsSnapshot().Count -gt $before } $Seconds) { $fake.PostsSnapshot()[$before] } else { $null }
}
# 보낸 글 + 블록 글(Block Kit 섹션 · 컨텍스트 · 머리글)을 한데 모은다.
function Body([string]$post) {
    if (-not $post) { return "" }
    $j = $post.Substring($post.IndexOf('{')) | ConvertFrom-Json
    $parts = @($j.text)
    foreach ($b in @($j.blocks)) {
        if ($b.text) { $parts += $b.text.text }
        foreach ($e in @($b.elements)) { if ($e.text) { $parts += $e.text } }
    }
    $parts -join "`n"
}
function Blocks([string]$post) { if (-not $post) { return @() }; @(($post.Substring($post.IndexOf('{')) | ConvertFrom-Json).blocks) }

$app = Start-MsmApp -Exe $Exe -State $state -Environment $testEnv
try {
    $ok = WaitUntil { $fake.Connected } 60
    Check "연결: 앱이 가짜 Slack 에 붙음(연결 주소 → WebSocket → hello)" $ok "연결 주소 요청 $($fake.Opens)번"
    $ok = WaitUntil { (Text "s0") -match '─{20,}' } 90
    Check "처음: planner Claude 가 입력을 기다림" $ok ""

    $post = Ask $me "im" "목록"
    $body = Body $post
    Check "목록: 답이 옴" ($null -ne $post) $body
    Check "목록: 세션 이름 · 번호" ($body -match '1\. \*planner\*' -and $body -match '세션 1개') $body
    Check "목록: 봇 토큰으로 보냄" ($post -like "Bearer xoxb-e2e-*") ""
    $types = (Blocks $post | ForEach-Object { $_.type }) -join ","
    Check "모양: 목록은 머리글 · 상태 점 · 안내 블록" ($types -match '^header,section.*context$' -and $body -match ':[a-z_]+circle:') $types
    Check "목록: 받은 봉투에 ack" (@($fake.AcksSnapshot() | Where-Object { $_ -match 'env-1' }).Count -ge 1) (($fake.AcksSnapshot()) -join " ")

    $post = Ask $me "im" "보기 1"
    $body = Body $post
    Check "보기: 화면을 코드 블록으로" ($body -match '\*planner\*' -and $body -match '```') ($body.Substring(0, [math]::Min(300, $body.Length)))

    $post = Ask "U0OTHER999" "im" "목록" 4
    Check "막기: 다른 사람이 보낸 명령에는 답하지 않음" ($null -eq $post) "$post"
    $post = Ask $me "channel" "목록" 4
    Check "막기: 채널에서 보낸 명령에는 답하지 않음" ($null -eq $post) "$post"

    $post = Ask $me "im" "rm -rf /"
    Check "모르는 명령: 안내만 함" ((Body $post) -match '도움') (Body $post)

    # Claude 턴 끝 알림. 화면에 비밀값처럼 보이는 줄을 띄우게 해 가려지는지도 본다.
    $before = $fake.PostsSnapshot().Count
    Ctl "input" @{ id = "s0"; data = "Reply with exactly these two lines and nothing else: PINEAPPLE-42 and password = hunter2secret" } | Out-Null
    Start-Sleep -Milliseconds 400
    Ctl "input" @{ id = "s0"; data = "`r" } | Out-Null
    $ok = WaitUntil { @($fake.PostsSnapshot() | Select-Object -Skip $before | Where-Object { (Body $_) -match 'PINEAPPLE-42' }).Count -ge 1 } 120
    $notice = Body (@($fake.PostsSnapshot() | Select-Object -Skip $before | Where-Object { (Body $_) -match 'PINEAPPLE-42' }) | Select-Object -First 1)
    Check "알림: 턴이 끝나면 1:1 대화로 알림(화면 포함)" $ok ($notice.Substring(0, [math]::Min(400, $notice.Length)))
    Check "알림: 보기 번호 안내" ($notice -match '보기 1') ""
    Check "알림: 비밀값은 가림" ($notice -and $notice -notmatch 'hunter2secret') ""
    Check "알림: conversations.open 으로 1:1 대화를 엶" (@($fake.Calls | Where-Object { $_ -match 'conversations.open' }).Count -ge 1) ""

    # ── 2단계: Slack 에서 지시 · 승인 ──
    function NewPost([int]$from, [string]$pattern, [int]$Seconds) {
        WaitUntil { $script:hit = @($fake.PostsSnapshot() | Select-Object -Skip $from | Where-Object { (Body $_) -match $pattern }) | Select-Object -First 1; $null -ne $script:hit } $Seconds | Out-Null
        if ($script:hit) { Body $script:hit } else { "" }
    }
    $post = Ask $me "im" "보내기 1 늦게 온 글" 10 -AgeSeconds 600
    Check "입력: 늦게 온 메시지는 하지 않음" ((Body $post) -match '늦게 도착') (Body $post)

    $before = $fake.PostsSnapshot().Count
    $post = Ask $me "im" "보내기 1 Reply with exactly MANGO-7 and nothing else" 20
    Check "입력: 보내기 답(보냈습니다)" ((Body $post) -match '보냈습니다') ((Body $post) -split "`n" | Select-Object -First 1)
    $done = NewPost $before '작업을 마쳤습니다[\s\S]*MANGO-7' 120
    Check "입력: Slack 에서 보낸 지시로 Claude 가 일하고 끝 알림" ($done -ne "") ($done.Substring(0, [math]::Min(200, $done.Length)))

    $post = Ask $me "im" "승인" 10
    Check "입력: 기다리는 세션이 없으면 승인하지 않음" ((Body $post) -match '어느 세션|기다리고 있지') (Body $post)

    $before = $fake.PostsSnapshot().Count
    # Slack 이 바꿔 보내는 꼴(&gt; · &amp;) 그대로. python 실행은 acceptEdits 에서도 확인을 묻는다.
    Ask $me "im" "보내기 1 Use the Bash tool to run exactly this command: python -c `"print('KIWI-' + str(3*3))`" &gt; kiwi.txt &amp;&amp; cat kiwi.txt" 20 | Out-Null
    $ask = NewPost $before '승인 1' 120
    Check "입력: 확인 필요 알림에 승인 안내" ($ask -ne "") ($ask.Substring(0, [math]::Min(300, $ask.Length)))
    if ($ask) {
        $before = $fake.PostsSnapshot().Count
        $post = Ask $me "im" "승인" 20
        Check "입력: 승인(세션 생략) → Enter" ((Body $post) -match '승인했습니다') ((Body $post) -split "`n" | Select-Object -First 1)
        $done = NewPost $before '작업을 마쳤습니다[\s\S]*KIWI-9' 120
        Check "입력: 승인 뒤 명령이 돌고 끝 알림" ($done -ne "") ($done.Substring(0, [math]::Min(200, $done.Length)))
        Check "입력: 실제로 파일이 생김" (Test-Path (Join-Path $plan "kiwi.txt")) ""
    }

    # ── 말로 하기: 명령 꼴이 아니어도 알아듣는다. 글을 넣는 것은 되묻고 "네" 를 기다린다 ──
    $post = Ask $me "im" "planner 상황 알려줘" 15
    Check "말: 세션 이름 + 상황 → 화면 보기" ((Body $post) -match '```' -and (Body $post) -match '알아들었습니다: `보기 1`') ((Body $post) -split "`n" | Select-Object -Last 1)
    $post = Ask $me "im" "planner 에 Reply with exactly PAPAYA-5 and nothing else" 10
    Check "말: 지시는 되물음(바로 넣지 않음)" ((Body $post) -match '보낼까요' -and (Body $post) -match 'Reply with exactly PAPAYA-5') ((Body $post) -split "`n" | Select-Object -First 1)
    $post = Ask $me "im" "아니" 10
    Check "말: 아니 → 보내지 않음" ((Body $post) -match '보내지 않았습니다') (Body $post)
    Ask $me "im" "planner 에 Reply with exactly PAPAYA-5 and nothing else" 10 | Out-Null
    $before = $fake.PostsSnapshot().Count
    $post = Ask $me "im" "네" 20
    Check "말: 네 → 보냄" ((Body $post) -match '보냈습니다') ((Body $post) -split "`n" | Select-Object -First 1)
    $done = NewPost $before '작업을 마쳤습니다[\s\S]*PAPAYA-5' 120
    Check "말: 되물은 지시로 Claude 가 일하고 끝 알림" ($done -ne "") ($done.Substring(0, [math]::Min(200, $done.Length)))
    $post = Ask $me "im" "네" 10
    Check "말: 되물은 것이 없으면 네 는 하지 않음" ((Body $post) -notmatch '보냈습니다') ((Body $post) -split "`n" | Select-Object -First 1)

    # ── 버튼: 확인 알림의 [승인] · 되물음의 [보내기] ──
    function RawPost([int]$from, [string]$pattern, [int]$Seconds) {
        WaitUntil { $script:raw = @($fake.PostsSnapshot() | Select-Object -Skip $from | Where-Object { (Body $_) -match $pattern }) | Select-Object -First 1; $null -ne $script:raw } $Seconds | Out-Null
        $script:raw
    }
    $before = $fake.PostsSnapshot().Count
    Ask $me "im" "보내기 1 Use the Bash tool to run exactly this command: python -c `"print('LIME-' + str(2*2))`" &gt; lime.txt &amp;&amp; cat lime.txt" 20 | Out-Null
    $askPost = RawPost $before '승인 1' 120
    $types = (@(Blocks $askPost) | ForEach-Object { $_.type }) -join ","
    Check "버튼: 확인 알림에 승인 · 2번 · 거절 버튼" ($types -match 'actions') $types
    if ($askPost) {
        $updates = $fake.Updates.Count
        $before = $fake.PostsSnapshot().Count
        $post = Press $askPost "msm_approve"
        Check "버튼: 승인 누름 → Enter" ((Body $post) -match '승인했습니다') ((Body $post) -split "`n" | Select-Object -First 1)
        $ok = WaitUntil { $fake.Updates.Count -gt $updates } 5
        $upd = if ($ok) { $fake.Updates[$updates] } else { "" }
        $uj = if ($upd) { $upd | ConvertFrom-Json } else { $null }
        $utypes = if ($uj) { (@($uj.blocks) | ForEach-Object { $_.type }) -join "," } else { "" }
        Check "버튼: 누른 알림에서 버튼을 거둠(chat.update)" ($ok -and $utypes -notmatch 'actions' -and $uj.text -match '누름: 승인') "$utypes · $($uj.text)"
        $done = NewPost $before '작업을 마쳤습니다[\s\S]*LIME-4' 120
        Check "버튼: 승인 뒤 명령이 돌고 파일이 생김" ($done -ne "" -and (Test-Path (Join-Path $plan "lime.txt"))) ""
        $post = Press $askPost "msm_approve" "U0OTHER999" 5
        Check "버튼: 다른 사람이 누른 것은 하지 않음" ($null -eq $post) "$post"
    }
    $before = $fake.PostsSnapshot().Count
    Ask $me "im" "planner 에 Reply with exactly GUAVA-8 and nothing else" 10 | Out-Null
    $proposal = RawPost $before '보낼까요' 10
    Ask $me "im" "planner 에 Reply with exactly GUAVA-8 and nothing else" 10 | Out-Null
    $post = Press $proposal "msm_confirm" $me 10
    Check "버튼: 지난 되물음의 보내기는 보내지 않음" ((Body $post) -match '지난 제안') ((Body $post) -split "`n" | Select-Object -First 1)
    $proposal = RawPost ($before + 1) '보낼까요' 10
    $before = $fake.PostsSnapshot().Count
    $post = Press $proposal "msm_confirm"
    Check "버튼: 보내기 누름 → 보냄" ((Body $post) -match '보냈습니다') ((Body $post) -split "`n" | Select-Object -First 1)
    $done = NewPost $before '작업을 마쳤습니다[\s\S]*GUAVA-8' 120
    Check "버튼: 되물은 지시로 끝 알림" ($done -ne "") ""

    # Slack 이 연결을 바꾸라고 하면 다시 붙고, 그 뒤에도 답한다.
    $opens = $fake.Opens
    $fake.Push('{"type":"disconnect","reason":"refresh_requested"}')
    $ok = WaitUntil { $fake.Opens -gt $opens -and $fake.Connected } 30
    Check "다시 연결: disconnect 뒤 새 주소로 붙음" $ok "연결 주소 요청 $($fake.Opens)번"
    Start-Sleep -Seconds 1
    $post = Ask $me "im" "목록"
    Check "다시 연결: 그 뒤에도 답함" ((Body $post) -match 'planner') (Body $post)

    $log = Get-Content (Join-Path $env:LOCALAPPDATA "MultiSessionManager\logs\app-$(Get-Date -Format yyyyMMdd).log") -Encoding UTF8 -ErrorAction SilentlyContinue
    $leak = @($log | Where-Object { $_ -match 'xoxb-e2e|xapp-e2e|hunter2secret|PINEAPPLE|MANGO-7|KIWI-9|PAPAYA-5|LIME-4|GUAVA-8' })
    Check "기록: 토큰 · 메시지 글이 앱 기록에 없음" ($leak.Count -eq 0) ($leak -join " / ")
}
finally {
    try { Stop-MsmApp $app } catch { "앱 종료: $_" }
    $fake.Stop()
    [FakeSlack]::DeleteCred("${credPrefix}:slack-app-token")
    [FakeSlack]::DeleteCred("${credPrefix}:slack-bot-token")
}

$fake.PostsSnapshot() | ForEach-Object { Body $_; "-----" } | Set-Content (Join-Path $OutDir "posts.txt") -Encoding utf8
$results | Export-Csv (Join-Path $OutDir "results.csv") -NoTypeInformation -Encoding utf8
"--- {0}/{1} PASS · 결과: {2}" -f @($results | Where-Object { $_.Ok }).Count, $results.Count, $OutDir
if (@($results | Where-Object { -not $_.Ok }).Count) { exit 1 }
