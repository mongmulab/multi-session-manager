using System.IO;
using System.Text;
using System.Windows;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>
/// 작업판 [끝난 일 합치기]: 끝난 일의 작업 트리 브랜치를 저장소 브랜치에 after 순서대로 합치고, 저장소 검증 명령을 한 번 돌린다.
/// 사람이 누르고 확인할 때만 돈다. 충돌하면 그 합치기는 거두고 맡았던 세션에 풀어 달라고 맡길 수 있다.
/// </summary>
public partial class MainWindow
{
    private bool _boardMerging;

    private Window BoardOwner => _boardWindow is { IsVisible: true } ? _boardWindow : this;

    private async Task BoardMergeAllAsync()
    {
        if (_taskBoard is null || _boardMerging) return;
        _boardMerging = true;
        try
        {
            var groups = BoardMerge.Candidates(_taskBoard.Tasks);
            if (groups.Count == 0)
            {
                MergeInfo(Loc.T("board.mergeNone"), false);
                return;
            }
            foreach (var (root, tasks) in groups)
                if (!await BoardMergeRepoAsync(_taskBoard, root, tasks)) break;
        }
        finally
        {
            _boardMerging = false;
        }
    }

    private void MergeInfo(string text, bool error)
    {
        SetStatus(text.Split('\n')[0]);
        _boardWindow?.ShowMergeInfo(text, error);
    }

    /// <returns>다음 저장소로 넘어가도 되면 true.</returns>
    private async Task<bool> BoardMergeRepoAsync(TaskBoard board, string root, IReadOnlyList<BoardTask> tasks)
    {
        var (error, @base, before) = await Task.Run(() => BoardMerge.Check(root));
        if (error is not null)
        {
            AppLog.Info($"작업판 합치기 못 함 {root}: {error}");
            var why = error switch
            {
                "detached" => Loc.T("board.mergeDetached"),
                "merging" => Loc.T("board.mergeMerging"),
                "dirty" => Loc.T("board.mergeDirty"),
                _ => error,
            };
            MergeInfo(Loc.F("board.mergeCannot", root, why), true);
            return false;
        }

        var list = new StringBuilder();
        var uncommitted = new Dictionary<string, int>();
        for (var i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            var n = await Task.Run(() => BoardMerge.Uncommitted(t.Folder));
            uncommitted[t.Id] = n;
            list.Append(i + 1).Append(". ").Append(t.Id).Append("  ").Append(t.Title).Append('\n')
                .Append("    ").Append(t.Branch);
            if (n > 0) list.Append("  ").Append(Loc.F("board.mergeUncommitted", n));
            list.Append('\n');
        }
        var verify = App.Settings.Delegate.VerifyCommandFor(root);
        list.Append('\n').Append(verify is null ? Loc.T("board.mergeNoVerify") : Loc.F("board.mergeVerify", verify));
        if (!ConfirmDialog.Ask(BoardOwner, Loc.T("board.mergeTitle"), Loc.F("board.mergeHeading", tasks.Count, @base, root),
                list.ToString(), Loc.T("board.mergeOk")))
            return false;

        SetStatus(Loc.F("board.merging", tasks.Count, @base));
        var outcome = await Task.Run(() => BoardMerge.Run(root, @base, before, tasks, t => Loc.F("board.mergeCommit", t.Id, t.Title)));
        AppLog.Info($"작업판 합치기 {root} {@base} 전 {Short(before)}: " + string.Join(", ", outcome.Steps.Select(s => $"{s.Task.Id}={s.Kind}")));
        if (outcome.In.Count > 0) board.MarkMerged(outcome.In.Select(t => t.Id), @base);
        foreach (var s in outcome.Steps.Where(s => s.Kind == BoardMerge.StepKind.Missing))
            board.SetMergeNote(s.Task.Id, Loc.F("board.mergeMissing", s.Task.Branch ?? ""));

        // 합친 것이 있으면 저장소 검증을 한 번 돌린다. 실패하면 합치기 전으로 되돌릴지 묻는다.
        if (outcome.Merged.Count > 0 && verify is not null)
        {
            SetStatus(Loc.F("board.mergeVerifying", verify));
            var result = await VerifyRunner.RunAsync(root, verify, TimeSpan.FromMinutes(App.Settings.Delegate.BoardVerifyTimeoutMinutes));
            AppLog.Info($"작업판 합친 뒤 검증 {root}: {(result.Passed ? "통과" : result.TimedOut ? "시간 초과" : "실패 " + result.ExitCode)}");
            if (!result.Passed)
            {
                var why = result.TimedOut ? Loc.T("board.verifyTimeout") : Loc.F("board.verifyExit", result.ExitCode);
                var tail = result.Output.Length > 1500 ? "…" + result.Output[^1500..] : result.Output;
                if (ConfirmDialog.Ask(BoardOwner, Loc.T("board.mergeTitle"), Loc.F("board.mergeVerifyFailedHeading", verify),
                        Loc.F("board.mergeVerifyFailedBody", why, tail.Trim(), Short(before)), Loc.T("board.mergeUndoOk")))
                {
                    var undo = await Task.Run(() => BoardMerge.Undo(root, @base, before));
                    if (undo is null)
                    {
                        board.UnmarkMerged(outcome.Merged.Select(t => t.Id));
                        MergeInfo(Loc.F("board.mergeUndone", @base, Short(before)), true);
                    }
                    else
                    {
                        AppLog.Info($"작업판 합치기 되돌리기 실패 {root}: {undo}");
                        MergeInfo(Loc.F("board.mergeUndoFailed", undo, UndoCommand(root, before)), true);
                    }
                }
                else
                {
                    MergeInfo(Loc.F("board.mergeKept", UndoCommand(root, before)), true);
                }
                return false;
            }
        }

        if (outcome.Stopped is { } stop)
        {
            await BoardMergeStoppedAsync(board, outcome, stop);
            return false;
        }

        MergeInfo(Loc.F("board.mergeDone", outcome.Merged.Count, @base, outcome.In.Count - outcome.Merged.Count)
            + (outcome.Merged.Count > 0 && verify is not null ? " " + Loc.T("board.mergeVerified") : ""), false);
        await BoardMergeCleanupAsync(board, outcome.In.Where(t => t.HasWorktree && uncommitted.GetValueOrDefault(t.Id) == 0).ToList());
        return true;
    }

    /// <summary>충돌 · 실패: 판에 까닭을 적고, 충돌이면 맡았던 세션에 저장소 브랜치를 받아 풀어 달라고 맡길지 묻는다.</summary>
    private async Task BoardMergeStoppedAsync(TaskBoard board, BoardMerge.Outcome outcome, BoardMerge.Step stop)
    {
        var t = stop.Task;
        var before = outcome.Merged.Count > 0 ? Loc.F("board.mergeEarlier", outcome.Merged.Count) + " " : "";
        if (stop.Kind == BoardMerge.StepKind.Failed)
        {
            board.SetMergeNote(t.Id, stop.Error ?? "");
            MergeInfo(before + Loc.F("board.mergeFailed", t.Id, stop.Error ?? ""), true);
            return;
        }
        var files = string.Join(", ", stop.Conflicts.Take(10)) + (stop.Conflicts.Count > 10 ? $" (+{stop.Conflicts.Count - 10})" : "");
        board.SetMergeNote(t.Id, Loc.F("board.mergeConflictNote", outcome.Base, files));
        var session = t.AssigneeId is { } id ? Find(id) : null;
        if (_relay is null || session is null || !t.HasWorktree || !_relay.CanReceive(session))
        {
            MergeInfo(before + Loc.F("board.mergeConflict", t.Id, files) + "\n" + Loc.F("board.mergeConflictByHand", t.Folder ?? outcome.Root, outcome.Base), true);
            return;
        }
        MergeInfo(before + Loc.F("board.mergeConflict", t.Id, files), true);
        if (!ConfirmDialog.Ask(BoardOwner, Loc.T("board.mergeTitle"), Loc.F("board.mergeConflictHeading", t.Id, outcome.Base),
                Loc.F("board.mergeConflictBody", files, session.Title, outcome.Base), Loc.T("board.mergeConflictOk")))
            return;
        var sent = await _relay.SendAsync("merge-" + t.Id, session, Loc.F("board.mergeConflictMessage", outcome.Base, files, t.Title),
            Loc.F("board.label", t.Id) + " · " + Loc.T("board.mergeConflictHead"));
        AppLog.Info($"작업판 충돌 맡김 {t.Id} → {session.Id} " + (sent?.Id ?? "실패"));
        MergeInfo(sent is null ? Loc.F("board.mergeConflictNotSent", session.Title) : Loc.F("board.mergeConflictSent", session.Title), sent is null);
    }

    /// <summary>합친 일의 작업 트리를 지울지 묻는다(커밋하지 않은 변경이 없는 것만). 세션이 열려 있으면 닫는다.</summary>
    private async Task BoardMergeCleanupAsync(TaskBoard board, IReadOnlyList<BoardTask> tasks)
    {
        if (tasks.Count == 0) return;
        var body = string.Join("\n", tasks.Select(t => $"{t.Id}  {t.Folder}\n    {t.Branch}"));
        if (!ConfirmDialog.Ask(BoardOwner, Loc.T("board.cleanTitle"), Loc.F("board.mergeCleanHeading", tasks.Count), Loc.F("board.mergeCleanBody", body), Loc.T("board.cleanOk")))
            return;
        var removed = 0;
        foreach (var t in tasks)
        {
            if (t.Root is null || t.Folder is null || t.Branch is null) continue;
            if (t.AssigneeId is { } id && Find(id) is { } open) RemoveSession(open);
            var error = await Task.Run(() => Git.GitWorktree.Remove(t.Root, t.Folder, t.Branch));
            if (error is null)
            {
                board.MarkWorktreeRemoved(t.Id);
                removed++;
            }
            else
            {
                AppLog.Info($"작업판 작업 트리 지우기 실패 {t.Id} {t.Folder}: {error}");
            }
        }
        SetStatus(Loc.F("board.mergeCleaned", removed, tasks.Count));
    }

    private static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;

    private static string UndoCommand(string root, string before) => $"git -C \"{root}\" reset --hard {Short(before)}";
}
