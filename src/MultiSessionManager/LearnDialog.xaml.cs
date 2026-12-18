using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using MultiSessionManager.Learn;
using MultiSessionManager.Localization;

namespace MultiSessionManager;

/// <summary>배우기: 바로 쓰는 요령, 단축키, 문서와 만든 사람 링크. 링크는 기본 브라우저로 연다.</summary>
public partial class LearnDialog : Window
{
    public LearnDialog()
    {
        InitializeComponent();
        Tips.ItemsSource = new[]
        {
            Loc.T("learn.tip.palette"),
            Loc.T("learn.tip.search"),
            Loc.T("learn.tip.preset"),
            Loc.T("learn.tip.vault"),
            Loc.T("learn.tip.attention"),
        };
        Keys.ItemsSource = new Shortcut[]
        {
            new Shortcut("Ctrl+Shift+P", Loc.T("palette.title")),
            new Shortcut("Ctrl+F", Loc.T("search.name")),
            new Shortcut("Ctrl+Alt+1 · 2 · 4", Loc.T("learn.key.layout")),
            new Shortcut("Ctrl+,", Loc.T("appmenu.settings").TrimEnd('…')),
            new Shortcut("F2", Loc.T("learn.key.rename")),
        };
        foreach (var link in LearnLinks.Docs) DocLinks.Children.Add(LinkBlock(link));
        foreach (var link in LearnLinks.Author) AuthorLinks.Children.Add(LinkBlock(link));
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
    }

    /// <summary>단축키 한 줄. 화면 읽기 프로그램은 ToString 을 읽는다.</summary>
    private sealed record Shortcut(string Key, string Value)
    {
        public override string ToString() => $"{Key}: {Value}";
    }

    private static TextBlock LinkBlock(LearnLinks.Link link)
    {
        var url = LearnLinks.Resolve(link);
        var hyperlink = new Hyperlink(new Run(Loc.T(link.TitleKey))) { NavigateUri = new Uri(url), ToolTip = link.Url };
        hyperlink.Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("AccentBrush");
        hyperlink.RequestNavigate += (_, e) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                AppLog.Error("링크 열기 실패", ex);
            }
            e.Handled = true;
        };
        return new TextBlock(hyperlink) { Margin = new Thickness(0, 3, 0, 3) };
    }
}
