using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MultiSessionManager.Git;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>변경 보기의 줄 메모: 줄을 골라 메모를 달고, 모아서 그 세션의 입력칸에 넣는다.</summary>
public partial class DiffDialog
{
    /// <summary>모은 글을 세션에 넣는다. 넣었으면 true. 없으면 메모 칸을 쓰지 않는다.</summary>
    public Func<string, Task<bool>>? Send { get; init; }

    /// <summary>지금 넣을 수 있는지(세션이 입력을 기다리고 쓰던 글이 없음).</summary>
    public Func<bool>? CanSend { get; init; }

    private ObservableCollection<DiffNote> _notes = [];
    private DiffNote? _target;
    private bool _sending;
    // 세션 상태는 창 밖에서 바뀐다. 메모가 있는 동안만 1초마다 넣을 수 있는지 다시 본다.
    private readonly DispatcherTimer _sendCheck = new() { Interval = TimeSpan.FromSeconds(1) };

    private void StartNotes()
    {
        if (Send is null) return;
        // 창을 닫았다 열어도 보내지 않은 메모가 남게 세션에 둔다.
        if (_session is not null) _notes = _session.DiffNotes;
        NoteList.ItemsSource = _notes;
        SendButton.Content = Loc.F("note.send", _session?.Title ?? "");
        _sendCheck.Tick += (_, _) => UpdateSend();
        Closed += (_, _) => _sendCheck.Stop();
        ShowNotes();
    }

    private void OnLinesSelected(object sender, SelectionChangedEventArgs e)
    {
        // 파일이 바뀌어 목록을 다시 그리면 선택이 풀린다. 쓰던 메모를 잃지 않게 빈 선택은 무시한다.
        if (Send is null || _shownPath is null || DiffLines.SelectedItems.Count == 0) return;
        var picked = DiffLines.SelectedItems.Cast<Row>().ToHashSet();
        if (DiffNote.At(_shownPath, DiffLines.Items.Cast<Row>().Where(picked.Contains).Select(r => (r.OldNo, r.NewNo, r.Text))) is not { } target) return;
        _target = target;
        ShowNotes();
    }

    private void OnLinesKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _target is null) return;
        NoteBox.Focus();
        e.Handled = true;
    }

    private void OnNoteKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                AddNote();
                e.Handled = true;
                break;
            case Key.Escape:
                // Esc 는 창을 닫는 키이기도 하다. 메모를 쓰는 중이면 메모만 거둔다.
                CancelNote();
                e.Handled = true;
                break;
        }
    }

    private void OnNoteText(object sender, TextChangedEventArgs e) => AddNoteButton.IsEnabled = NoteBox.Text.Trim().Length > 0;

    private void OnAddNote(object sender, RoutedEventArgs e) => AddNote();

    private void AddNote()
    {
        var text = NoteBox.Text.Trim();
        if (_target is null || text.Length == 0) return;
        _notes.Add(_target with { Text = text });
        CancelNote();
    }

    private void CancelNote()
    {
        _target = null;
        NoteBox.Clear();
        DiffLines.SelectedItems.Clear();
        ShowNotes();
        DiffLines.Focus();
    }

    private void OnRemoveNote(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DiffNote note }) return;
        _notes.Remove(note);
        ShowNotes();
    }

    private void OnNotePicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DiffNote note }) return;
        if (FileList.Items.Cast<GitDiff.FileChange>().FirstOrDefault(c => c.Path == note.Path) is { } change) FileList.SelectedItem = change;
    }

    private async void OnSendNotes(object sender, RoutedEventArgs e)
    {
        UpdateSend();
        if (Send is null || !SendButton.IsEnabled) return;
        var sent = _notes.ToList();
        _sending = true;
        UpdateSend();
        var ok = false;
        try
        {
            ok = await Send(DiffNote.Compose(sent));
        }
        catch (Exception ex)
        {
            AppLog.Error("줄 메모를 넣지 못함", ex);
        }
        _sending = false;
        // 넣는 사이에 더 단 메모는 남긴다.
        if (ok) foreach (var note in sent) _notes.Remove(note);
        ShowNotes();
        if (!ok) NoteInfo.Text = Loc.T("review.cannotReturn");
    }

    private void ShowNotes()
    {
        NoteEditor.Visibility = _target is null ? Visibility.Collapsed : Visibility.Visible;
        NoteWhere.Text = _target?.Where ?? "";
        SendRow.Visibility = _notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotePanel.Visibility = _target is null && _notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_notes.Count > 0) _sendCheck.Start();
        else _sendCheck.Stop();
        MarkNotes();
        UpdateSend();
    }

    private void UpdateSend()
    {
        var can = CanSend?.Invoke() == true;
        SendButton.IsEnabled = can && !_sending && _notes.Count > 0;
        NoteInfo.Text = can || _sending ? Loc.F("note.count", _notes.Count) : Loc.T("review.cannotReturn");
    }

    private List<Row> Marked(List<Row> rows, string path)
    {
        var here = _notes.Where(n => n.Path == path).ToList();
        return rows.Select(r => r with { Noted = here.Any(n => n.Covers(r.OldNo, r.NewNo)) }).ToList();
    }

    // 메모가 붙은 줄 표시만 바꿔 다시 그린다. 보던 자리와 고른 줄은 그대로 둔다.
    private void MarkNotes()
    {
        if (_shownPath is null || DiffLines.ItemsSource is not List<Row> shown) return;
        var rows = Marked(shown, _shownPath);
        if (rows.SequenceEqual(shown)) return;
        var y = Scroller()?.VerticalOffset ?? 0;
        DiffLines.ItemsSource = rows;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Scroller()?.ScrollToVerticalOffset(y));
    }
}
