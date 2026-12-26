using System.Windows;
using System.Windows.Controls;
using MultiSessionManager.Delegation;
using MultiSessionManager.Localization;
using MultiSessionManager.Sessions;

namespace MultiSessionManager;

/// <summary>작업 사슬을 짜고, 저장하고, 시작한다.</summary>
public partial class ChainDialog : Window
{
    private static readonly int[] TimeoutChoices = [10, 20, 30, 60, 120, 240];

    private readonly List<ChainPreset> _saved;
    private readonly IReadOnlyList<Session> _sessions;
    private readonly bool _running;
    private readonly List<(ComboBox Session, TextBox Instruction)> _rows = [];

    /// <summary>시작을 눌렀으면 그 사슬.</summary>
    public ChainPreset? ToStart { get; private set; }

    /// <summary>저장 목록을 바꿨다(호출한 쪽이 설정을 저장한다).</summary>
    public bool SavedChanged { get; private set; }

    public ChainDialog(List<ChainPreset> saved, IReadOnlyList<Session> sessions, bool running)
    {
        InitializeComponent();
        _saved = saved;
        _sessions = sessions;
        _running = running;
        foreach (var n in TimeoutChoices) TimeoutBox.Items.Add(n.ToString());
        FillSaved(saved.Count > 0 ? 1 : 0);
        StartButton.IsEnabled = !running;
        if (running) ShowError(Loc.T("chain.alreadyRunning"));
    }

    private void FillSaved(int select)
    {
        SavedBox.Items.Clear();
        SavedBox.Items.Add(Loc.T("chain.newChain"));
        foreach (var c in _saved) SavedBox.Items.Add(c.Name);
        SavedBox.SelectedIndex = Math.Clamp(select, 0, _saved.Count);
    }

    private void OnSavedChanged(object sender, SelectionChangedEventArgs e)
    {
        var preset = SavedBox.SelectedIndex > 0 ? _saved[SavedBox.SelectedIndex - 1] : null;
        DeleteButton.IsEnabled = preset is not null;
        Load(preset ?? new ChainPreset { Steps = [new ChainStep(), new ChainStep()] });
    }

    private void Load(ChainPreset preset)
    {
        NameBox.Text = preset.Name;
        CarryBox.IsChecked = preset.CarryAnswer;
        TimeoutBox.SelectedIndex = Array.IndexOf(TimeoutChoices, TimeoutChoices.LastOrDefault(n => n <= preset.StepTimeoutMinutes, TimeoutChoices[0]));
        StepRows.Children.Clear();
        _rows.Clear();
        foreach (var step in preset.Steps) AddRow(step);
        if (_rows.Count == 0) AddRow(new ChainStep());
        ErrorText.Visibility = _running ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddRow(ChainStep step)
    {
        var session = new ComboBox { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var s in _sessions) session.Items.Add(new ComboBoxItem { Content = $"{s.Title} · {s.AgentLabel}", Tag = s.Id });
        var index = _sessions.ToList().FindIndex(s => s.Id == step.SessionId);
        if (index < 0 && step.SessionId.Length > 0)
        {
            // 저장해 둔 세션이 지금 없으면 그 자리를 남겨 다시 고르게 한다.
            session.Items.Add(new ComboBoxItem { Content = Loc.T("chain.missingSession"), Tag = "" });
            index = session.Items.Count - 1;
        }
        session.SelectedIndex = index;
        var instruction = new TextBox
        {
            Text = step.Instruction,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 54,
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var label = new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var up = SmallButton("\uE74A", Loc.T("chain.moveUp"));
        var down = SmallButton("\uE74B", Loc.T("chain.moveDown"));
        var remove = SmallButton("\uE711", Loc.T("chain.removeStep"));
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        buttons.Children.Add(remove);
        DockPanel.SetDock(buttons, Dock.Right);
        head.Children.Add(buttons);
        head.Children.Add(label);
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(head);
        panel.Children.Add(session);
        panel.Children.Add(instruction);
        AutomationName(session, Loc.T("chain.session"));
        AutomationName(instruction, Loc.T("chain.instruction"));
        StepRows.Children.Add(panel);
        var row = (session, instruction);
        _rows.Add(row);
        up.Click += (_, _) => Move(row, -1);
        down.Click += (_, _) => Move(row, 1);
        remove.Click += (_, _) => Remove(row);
        Renumber();
    }

    private static void AutomationName(FrameworkElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);

    private Button SmallButton(string glyph, string name)
    {
        var b = new Button { Content = glyph, Style = (Style)FindResource("IconButton"), Width = 24, Height = 22, FontSize = 11, Margin = new Thickness(2, 0, 0, 0), ToolTip = name };
        AutomationName(b, name);
        return b;
    }

    private void Renumber()
    {
        for (var i = 0; i < StepRows.Children.Count; i++)
            if (StepRows.Children[i] is StackPanel { Children: [DockPanel head, ..] } && head.Children.OfType<TextBlock>().FirstOrDefault() is { } label)
                label.Text = Loc.F("chain.stepLabel", i + 1);
    }

    private void Move((ComboBox, TextBox) row, int by)
    {
        var i = _rows.IndexOf(row);
        var j = i + by;
        if (i < 0 || j < 0 || j >= _rows.Count) return;
        var panel = StepRows.Children[i];
        StepRows.Children.RemoveAt(i);
        StepRows.Children.Insert(j, panel);
        _rows.RemoveAt(i);
        _rows.Insert(j, row);
        Renumber();
    }

    private void Remove((ComboBox, TextBox) row)
    {
        var i = _rows.IndexOf(row);
        if (i < 0 || _rows.Count == 1) return;
        StepRows.Children.RemoveAt(i);
        _rows.RemoveAt(i);
        Renumber();
    }

    private void OnAddStep(object sender, RoutedEventArgs e)
    {
        if (_rows.Count >= ChainPreset.MaxSteps) return;
        AddRow(new ChainStep());
    }

    /// <summary>화면의 값으로 사슬을 만든다. 빈 단계는 뺀다. 틀렸으면 null 과 이유를 보인다.</summary>
    private ChainPreset? Build(bool needName)
    {
        var preset = new ChainPreset
        {
            Name = NameBox.Text.Trim(),
            CarryAnswer = CarryBox.IsChecked == true,
            StepTimeoutMinutes = TimeoutChoices[Math.Max(0, TimeoutBox.SelectedIndex)],
        };
        for (var i = 0; i < _rows.Count; i++)
        {
            var (session, instruction) = _rows[i];
            var id = (session.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var text = instruction.Text.Trim();
            if (text.Length == 0 && id.Length == 0) continue;
            if (id.Length == 0 && text.Length > 0)
            {
                ShowError(Loc.F("chain.needSession", i + 1));
                return null;
            }
            if (text.Length == 0) continue;
            preset.Steps.Add(new ChainStep { SessionId = id, Instruction = text });
        }
        if (preset.Steps.Count == 0)
        {
            ShowError(Loc.T("chain.needSteps"));
            return null;
        }
        if (needName && preset.Name.Length == 0)
        {
            ShowError(Loc.T("chain.needName"));
            return null;
        }
        if (preset.Name.Length == 0) preset.Name = Loc.T("chain.title");
        return preset;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (Build(needName: true) is not { } preset) return;
        var at = _saved.FindIndex(c => string.Equals(c.Name, preset.Name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) _saved[at] = preset;
        else _saved.Add(preset);
        SavedChanged = true;
        FillSaved((at >= 0 ? at : _saved.Count - 1) + 1);
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (SavedBox.SelectedIndex <= 0) return;
        _saved.RemoveAt(SavedBox.SelectedIndex - 1);
        SavedChanged = true;
        FillSaved(0);
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (_running || Build(needName: false) is not { } preset) return;
        ToStart = preset;
        DialogResult = true;
    }
}
