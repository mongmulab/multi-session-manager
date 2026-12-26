using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>맡긴 리뷰의 결과. 지적을 골라 원래 세션에 돌려보내거나 버린다.</summary>
public partial class ReviewResultDialog : Window
{
    public enum Choice { None, Return, Discard }

    public sealed class Row(Finding finding, bool selected, bool showReviewer = false)
    {
        public Finding Finding { get; } = finding;
        public bool Selected { get; set; } = selected;
        public string SeverityLabel => "[" + DelegatePolicy.SeverityLabel(Finding.Severity, Loc.Language != "en") + "]";
        public Brush SeverityBrush => (Brush)Application.Current.FindResource(Finding.Severity switch
        {
            Severity.High => "FailedBrush",
            Severity.Medium => "NeedsInputBrush",
            _ => "SubtleTextBrush",
        });
        public string Where => (showReviewer && Finding.Reviewer is { Length: > 0 } who ? $" ({who})" : "")
            + (Finding.File.Length == 0 ? " " : Finding.Line > 0 ? $" {Finding.File}:{Finding.Line} " : $" {Finding.File} ");
        public string Title => Finding.Title;
        public string Detail => Finding.Detail;
    }

    private readonly DelegationJob _job;
    private readonly List<Row> _rows;
    private readonly int _maxChars;
    private readonly Func<bool> _canReturn;

    public Choice Chosen { get; private set; }
    public string ReturnText => PreviewBox.Text;
    public IReadOnlyList<Finding> Picked => _rows.Where(r => r.Selected).Select(r => r.Finding).ToList();

    public ReviewResultDialog(string sessionTitle, DelegationJob job, Severity min, int maxChars, Func<bool> canReturn)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        _job = job;
        _maxChars = maxChars;
        _canReturn = canReturn;
        Heading.Text = Loc.F("review.heading", job.RunnerName, sessionTitle);
        var findings = job.Result?.Findings ?? [];
        var several = DelegatePolicy.ManyReviewers(findings);
        _rows = findings.Select(f => new Row(f, f.Severity >= min, several)).ToList();
        FindingList.ItemsSource = _rows;
        if (job.Result is { } r)
            SummaryText.Text = (r.Summary.Length > 0 ? r.Summary + " " : "") + Loc.F("review.count", findings.Count, _rows.Count(x => x.Selected));
        if (job.Error is { } error)
        {
            ErrorText.Text = Loc.F("review.failed", error);
            ErrorText.Visibility = Visibility.Visible;
        }
        FolderButton.IsEnabled = job.OutputFolder is { Length: > 0 } && Directory.Exists(job.OutputFolder);
        Rebuild();
        Activated += (_, _) => UpdateReturn();
    }

    private void Rebuild()
    {
        var picked = Picked;
        PreviewBox.Text = picked.Count == 0 ? "" : DelegatePolicy.BuildReturnText(_job.RunnerName, picked, _maxChars, Loc.Language);
        UpdateReturn();
    }

    private void UpdateReturn()
    {
        var can = _canReturn();
        CannotReturn.Visibility = can || _job.Result is null ? Visibility.Collapsed : Visibility.Visible;
        ReturnButton.IsEnabled = can && _job.Result is not null && PreviewBox.Text.Trim().Length > 0;
    }

    private void OnPick(object sender, RoutedEventArgs e) => Rebuild();

    private void OnReturn(object sender, RoutedEventArgs e)
    {
        UpdateReturn();
        if (!ReturnButton.IsEnabled) return;
        Chosen = Choice.Return;
        DialogResult = true;
    }

    private void OnDiscard(object sender, RoutedEventArgs e)
    {
        Chosen = Choice.Discard;
        DialogResult = true;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (_job.OutputFolder is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
    }
}
