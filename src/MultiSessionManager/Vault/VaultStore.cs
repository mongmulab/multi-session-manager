using System.Diagnostics;
using System.Text;

namespace MultiSessionManager.Vault;

/// <summary>AI 에게 돌려줄 거절. 메시지는 그대로 모델에게 보인다(영어, 짧게, 다음에 할 일까지).</summary>
public sealed class VaultException(string message) : Exception(message);

/// <summary>
/// vault 파일 다루기. 모든 경로는 vault 안의 상대 경로로만 받고, 밖으로 나가는 경로·링크(정션)·숨은 폴더는 막는다.
/// 쓰기 규칙(모드·받은 편지함·확장자·크기)은 여기서 마지막으로 지킨다. CLI 권한이나 화면 설정이 어긋나도 이 층에서 막힌다.
/// </summary>
public sealed class VaultStore
{
    public const int MaxWriteBytes = 1024 * 1024;
    public const int MaxReadChars = 256 * 1024;
    private const long MaxSearchFileBytes = 2 * 1024 * 1024;
    private const int MaxSearchFiles = 20000;

    /// <summary>읽지도 쓰지도 않는 폴더. Obsidian 설정·git·휴지통.</summary>
    internal static readonly string[] Protected = [".obsidian", ".git", ".trash"];

    /// <summary>쓸 수 있는 확장자. 노트만 쓴다(설정·첨부는 건드리지 않는다).</summary>
    internal static readonly string[] WritableExtensions = [".md", ".txt"];

    private readonly VaultOptions _options;
    private readonly string _root;

    public VaultStore(VaultOptions options)
    {
        _options = options;
        _root = Path.GetFullPath(options.Root).TrimEnd('\\', '/');
        if (!Directory.Exists(_root))
            throw new VaultException($"Vault folder not found: {options.Root}");
    }

    public VaultOptions Options => _options;

    // ── 경로 ─────────────────────────────────────────────

    /// <summary>vault 안의 상대 경로를 절대 경로로. 밖으로 나가거나 보호 폴더·링크를 지나면 거절.</summary>
    public string Resolve(string relative, bool allowRoot = false)
    {
        relative = (relative ?? "").Trim().Replace('/', '\\').Trim('\\');
        if (relative.Length == 0)
        {
            if (allowRoot) return _root;
            throw new VaultException("Path is empty.");
        }
        if (Path.IsPathRooted(relative) || relative.Contains(':'))
            throw new VaultException("Use a path relative to the vault root, e.g. 'Projects/note.md'.");
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(_root, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new VaultException("Invalid path.");
        }
        if (!full.StartsWith(_root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new VaultException("Path is outside the vault.");
        // Relative 는 '/' 로 잇는다. 첫 칸이 보호 폴더면 거절.
        var first = Relative(full).Split('/')[0];
        if (Protected.Contains(first, StringComparer.OrdinalIgnoreCase))
            throw new VaultException($"'{first}' is off limits.");
        // 정션·심볼릭 링크로 vault 밖을 가리키는 길을 막는다. 있는 조상만 본다.
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > _root.Length; dir = Path.GetDirectoryName(dir))
        {
            if (Directory.Exists(dir) && new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new VaultException("Linked folders are not followed.");
        }
        if (File.Exists(full) && new FileInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new VaultException("Linked files are not followed.");
        return full;
    }

    public string Relative(string full) => Path.GetRelativePath(_root, full).Replace('\\', '/');

    // ── 읽기 ─────────────────────────────────────────────

    public string Read(string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full)) throw new VaultException($"No such note: {path}. Use 'search' or 'list' to find it.");
        var text = File.ReadAllText(full);
        return text.Length <= MaxReadChars ? text : text[..MaxReadChars] + $"\n\n[truncated: {text.Length:N0} chars, showing the first {MaxReadChars:N0}]";
    }

    public IReadOnlyList<string> List(string? folder)
    {
        var full = Resolve(folder ?? "", allowRoot: true);
        if (!Directory.Exists(full)) throw new VaultException($"No such folder: {folder}");
        var entries = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(full).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            if (IsHidden(name, dir)) continue;
            entries.Add(Relative(dir) + "/");
        }
        foreach (var file in Directory.EnumerateFiles(full).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (IsHidden(Path.GetFileName(file), file)) continue;
            entries.Add(Relative(file));
        }
        return entries;
    }

    private bool IsHidden(string name, string path) =>
        name.StartsWith('.') || Protected.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    public sealed record Hit(string Path, string Snippet);

    /// <summary>파일 이름과 본문에서 찾는다. 낱말이 여럿이면 모두 들어 있어야 한다.</summary>
    public IReadOnlyList<Hit> Search(string query, int limit)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) throw new VaultException("Query is empty.");
        limit = Math.Clamp(limit, 1, 100);
        var hits = new List<Hit>();
        var scanned = 0;
        foreach (var file in Notes(_root))
        {
            if (++scanned > MaxSearchFiles) break;
            var rel = Relative(file);
            string text;
            try
            {
                if (new FileInfo(file).Length > MaxSearchFileBytes) continue;
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!words.All(w => rel.Contains(w, StringComparison.OrdinalIgnoreCase) || text.Contains(w, StringComparison.OrdinalIgnoreCase)))
                continue;
            hits.Add(new Hit(rel, Snippet(text, words)));
            if (hits.Count >= limit) break;
        }
        return hits;
    }

    private static IEnumerable<string> Notes(string dir)
    {
        IEnumerable<string> files, dirs;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.md").ToList();
            dirs = Directory.EnumerateDirectories(dir).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var f in files.Order(StringComparer.OrdinalIgnoreCase)) yield return f;
        foreach (var d in dirs.Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.') || Protected.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var f in Notes(d)) yield return f;
        }
    }

    private static string Snippet(string text, string[] words)
    {
        foreach (var line in text.Split('\n'))
            if (words.Any(w => line.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                var t = line.Trim();
                return t.Length <= 160 ? t : t[..160] + "…";
            }
        var first = text.TrimStart().Split('\n')[0].Trim();
        return first.Length <= 160 ? first : first[..160] + "…";
    }

    // ── 쓰기 ─────────────────────────────────────────────

    public enum WriteKind { Create, Append, Overwrite }

    public static WriteKind ParseKind(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "create" => WriteKind.Create,
        "append" => WriteKind.Append,
        "overwrite" => WriteKind.Overwrite,
        _ => throw new VaultException("mode must be create, append or overwrite."),
    };

    /// <summary>모드 규칙을 지켜 쓴다. 돌려주는 글은 모델에게 보여 줄 결과다.</summary>
    public string Write(string path, string content, WriteKind kind)
    {
        if (!_options.CanWrite)
            throw new VaultException("This vault is read-only for AI sessions. Ask the user to change the vault mode in the app settings.");
        var full = Resolve(path);
        var rel = Relative(full);
        if (!WritableExtensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            throw new VaultException("Only .md and .txt notes can be written.");
        if (_options.Mode == VaultMode.Inbox && !IsInInbox(rel))
            throw new VaultException($"In inbox mode you may only write under '{InboxPrefix}/'. Write there, e.g. '{InboxPrefix}/{Path.GetFileName(rel)}'.");
        content ??= "";
        if (Encoding.UTF8.GetByteCount(content) > MaxWriteBytes)
            throw new VaultException($"Content is larger than {MaxWriteBytes / 1024} KiB.");

        var exists = File.Exists(full);
        if (kind == WriteKind.Create && exists)
            throw new VaultException($"{rel} already exists. Use mode 'append', or 'overwrite' to replace it.");

        var notes = new List<string>();
        string? backup = null;
        if (exists)
        {
            backup = Backup(full, rel);
            if (_options.Mode == VaultMode.ReadWrite && _options.Snapshot)
                notes.Add(Git.Snapshot(_root, $"msm: snapshot before AI {Name(kind)} {rel}"));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var utf8 = new UTF8Encoding(false);
        if (kind == WriteKind.Append && exists)
        {
            var existing = File.ReadAllText(full);
            var glue = existing.Length == 0 || existing.EndsWith('\n') ? "" : "\n";
            File.AppendAllText(full, glue + content, utf8);
        }
        else
        {
            File.WriteAllText(full, content, utf8);
        }

        if (_options.Snapshot)
            notes.Add(Git.Commit(_root, rel, $"msm(ai): {Name(kind)} {rel}"));
        Audit(Name(kind), rel, content.Length, backup);
        var result = $"{(kind == WriteKind.Append && exists ? "Appended to" : exists ? "Replaced" : "Created")} {rel}.";
        var extra = string.Join(" ", notes.Where(n => n.Length > 0));
        return extra.Length == 0 ? result : result + " " + extra;
    }

    private string InboxPrefix => _options.InboxFolder.Replace('\\', '/').Trim('/');

    private bool IsInInbox(string rel) =>
        InboxPrefix.Length > 0 && rel.StartsWith(InboxPrefix + "/", StringComparison.OrdinalIgnoreCase);

    private static string Name(WriteKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>바꾸기 전 파일을 앱 데이터 폴더에 남긴다. git 이 없는 vault 에서도 되돌릴 수 있게.</summary>
    private string Backup(string full, string rel)
    {
        var target = Path.Combine(_options.Backups, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"), rel.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(full, target, overwrite: true);
        return target;
    }

    private void Audit(string op, string rel, int chars, string? backup)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_options.Audit)!);
            var line = $"{DateTimeOffset.Now:O}\t{_options.SessionId ?? "-"}\t{VaultOptions.ModeName(_options.Mode)}\t{op}\t{_root}\t{rel}\t{chars}\t{backup ?? "-"}";
            File.AppendAllText(_options.Audit, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 기록 실패로 쓰기를 되돌리지는 않는다.
        }
    }

    /// <summary>vault 가 git 저장소일 때만 커밋을 남긴다. 실패해도 쓰기는 진행하고, 결과 글에 한 줄 적는다.</summary>
    internal static class Git
    {
        public static bool IsRepo(string root) => Directory.Exists(Path.Combine(root, ".git"));

        /// <summary>사용자가 아직 커밋하지 않은 변경까지 한 번 남긴다. 그래야 AI 의 변경만 따로 되돌릴 수 있다.</summary>
        public static string Snapshot(string root, string message)
        {
            if (!IsRepo(root)) return "";
            var (code, status) = Run(root, "status", "--porcelain");
            if (code != 0) return "(git snapshot skipped)";
            if (status.Trim().Length == 0) return "";
            if (Run(root, "add", "-A").Code != 0) return "(git snapshot failed)";
            return Run(root, "commit", "-q", "-m", message).Code == 0 ? "" : "(git snapshot failed)";
        }

        public static string Commit(string root, string rel, string message)
        {
            if (!IsRepo(root)) return "";
            if (Run(root, "add", "--", rel).Code != 0) return "(git commit failed)";
            var (code, _) = Run(root, "commit", "-q", "-m", message, "--", rel);
            return code == 0 ? "Committed to the vault's git history." : "(git commit failed)";
        }

        private static (int Code, string Output) Run(string root, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                psi.ArgumentList.Add("-C");
                psi.ArgumentList.Add(root);
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync();
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000))
                {
                    p.Kill(entireProcessTree: true);
                    return (-1, "");
                }
                return (p.ExitCode, output.Result);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return (-1, "");
            }
        }
    }
}
