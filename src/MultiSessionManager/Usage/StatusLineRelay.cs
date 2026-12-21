using System.Text;
using System.Text.Json;

namespace MultiSessionManager.Usage;

/// <summary>
/// 사용량 표시를 켜면 앱에서 띄운 Claude 세션의 상태줄 명령을 이 중계로 바꾼다.
/// Claude 가 stdin 으로 준 JSON(사용 한도 rate_limits 가 들어 있다)을 앱에 넘기고,
/// 사용자가 원래 쓰던 상태줄 명령이 있으면 같은 입력으로 돌려 그 출력을 그대로 찍는다.
/// 그래서 사용량 표시를 켜도 Claude 화면의 상태줄은 전과 같다.
///
/// - Claude 는 Windows 에서 상태줄을 Git Bash 로, 못 찾으면 PowerShell 로 돌린다(같은 PC 에서도 띄운 환경에 따라 다르다).
///   그래서 명령은 두 셸에서 똑같이 읽히는 "powershell -File 스크립트" 한 줄로 하고,
///   스크립트가 자기를 띄운 셸(bash · PowerShell)을 보고 원래 명령을 그 셸로 돌린다.
/// - 값(주소 · 원래 명령)은 세션마다 쓰는 스크립트 파일에 넣는다. Claude 는 상태줄 명령 글자의 $변수를 넘겨주지 않는다.
/// </summary>
public static class StatusLineRelay
{
    /// <summary>세션별 PowerShell 스크립트 본문. 값은 작은따옴표 글자로 넣어 다시 해석되지 않게 한다.</summary>
    public static string Script(string url, string? original)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Multi Session Manager: Claude 상태줄 중계(사용량 표시). 앱이 세션을 띄울 때마다 새로 쓴다.");
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$utf8 = New-Object System.Text.UTF8Encoding($false)");
        sb.AppendLine("$stdin = [Console]::OpenStandardInput(); $ms = New-Object System.IO.MemoryStream; $stdin.CopyTo($ms); $bytes = $ms.ToArray()");
        sb.AppendLine($"$url = {Quote(url)}");
        sb.AppendLine($"$original = {Quote(original ?? "")}");
        // 원래 상태줄: 이 스크립트를 띄운 셸(Claude 가 고른 셸)로 같은 입력을 넣어 돌리고 출력을 그대로 넘긴다.
        sb.AppendLine("$proc = $null");
        sb.AppendLine("if ($original) {");
        sb.AppendLine("  $parent = Get-CimInstance Win32_Process -Filter \"ProcessId=$PID\" | ForEach-Object { Get-CimInstance Win32_Process -Filter \"ProcessId=$($_.ParentProcessId)\" }");
        sb.AppendLine("  $arg = '\"' + ($original -replace '(\\\\*)\"', '$1$1\\\"' -replace '(\\\\+)$', '$1$1') + '\"'");
        sb.AppendLine("  if ($parent -and $parent.Name -match '^(bash|sh)\\.exe$') { $psi = [System.Diagnostics.ProcessStartInfo]::new($parent.ExecutablePath, '-c ' + $arg) }");
        sb.AppendLine("  else { $psi = [System.Diagnostics.ProcessStartInfo]::new('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command ' + $arg) }");
        sb.AppendLine("  $psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true");
        sb.AppendLine("  $proc = [System.Diagnostics.Process]::Start($psi)");
        sb.AppendLine("  if ($proc) { $proc.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length); $proc.StandardInput.Close() }");
        sb.AppendLine("}");
        // 앱에 넘기기: 원래 상태줄이 도는 동안 한다. 앱이 닫혀 있으면 곧바로 실패하고 넘어간다.
        sb.AppendLine("try { $req = [System.Net.WebRequest]::Create($url); $req.Method = 'POST'; $req.ContentType = 'application/json'; $req.Timeout = 1500; $req.Proxy = $null");
        sb.AppendLine("  $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close(); $req.GetResponse().Close() } catch { }");
        sb.AppendLine("if ($proc) { $out = [Console]::OpenStandardOutput(); $proc.StandardOutput.BaseStream.CopyTo($out); $out.Flush(); [void]$proc.WaitForExit(5000) }");
        return sb.ToString();
    }

    /// <summary>상태줄 명령. bash 와 PowerShell 어느 쪽이 읽어도 같은 뜻이 되도록 큰따옴표 경로 하나만 둔다.</summary>
    public static string Command(string scriptPath) =>
        $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{scriptPath.Replace('\\', '/')}\"";

    /// <summary>--settings 에 넣을 상태줄 한 덩이.</summary>
    public static object Setting(string scriptPath) => new { type = "command", command = Command(scriptPath), padding = 0 };

    /// <summary>PowerShell 작은따옴표 글자: 안의 ' 는 '' 로.</summary>
    internal static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>
    /// 이 폴더에서 Claude 가 쓸 상태줄 명령. 높은 곳부터: 프로젝트 local → 프로젝트 → 사용자 설정.
    /// (관리 설정의 상태줄은 --settings 보다 앞서 우리 것이 쓰이지 않으니 볼 필요가 없다.)
    /// </summary>
    public static string? OriginalCommand(string workingDirectory, string configDirectory)
    {
        foreach (var file in new[]
        {
            Path.Combine(workingDirectory, ".claude", "settings.local.json"),
            Path.Combine(workingDirectory, ".claude", "settings.json"),
            Path.Combine(configDirectory, "settings.json"),
        })
        {
            try
            {
                if (!File.Exists(file)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (!doc.RootElement.TryGetProperty("statusLine", out var line) || line.ValueKind != JsonValueKind.Object) continue;
                if (line.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                    return c.GetString();
                return null; // 상태줄을 두었지만 명령이 아닌 경우: 그 위에서 끝난다.
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return null;
    }
}
