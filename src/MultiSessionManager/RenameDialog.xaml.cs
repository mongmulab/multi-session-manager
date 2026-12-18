using System.Windows;

namespace MultiSessionManager;

/// <summary>이름 하나를 받는 작은 창. 세션 이름 바꾸기가 기본이고, 제목 · 설명 · 검사를 바꿔 다른 이름에도 쓴다.</summary>
public partial class RenameDialog : Window
{
    public string Value => NameBox.Text.Trim();

    /// <summary>입력을 검사한다. 틀리면 보여 줄 글, 맞으면 null.</summary>
    public Func<string, string?>? Validate { get; init; }

    public RenameDialog(string current, string title, string label, string hint, string ok) : this(current)
    {
        Title = title;
        LabelText.Text = label;
        HintText.Text = hint;
        OkButton.Content = ok;
    }

    public RenameDialog(string current)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this, 0x00262525);
        NameBox.Text = current;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (Value.Length == 0) return;
        if (Validate?.Invoke(Value) is { } error)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            NameBox.Focus();
            return;
        }
        DialogResult = true;
    }
}
