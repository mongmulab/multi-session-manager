using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MultiSessionManager;

/// <summary>
/// 알림 영역(트레이) 아이콘과 Windows 알림. Windows Forms 를 끌어오지 않으려고 Shell_NotifyIcon 을 직접 부른다
/// (자체 포함 배포에 Windows Forms 가 들어가면 파일이 그만큼 커진다).
/// 메시지는 주 창의 핸들로 받는다. 창을 숨겨도 핸들은 살아 있다.
/// 알림(풍선)은 Windows 10 부터 알림 센터의 알림으로 뜨고, 방해 금지 시간에는 Windows 가 알아서 미룬다.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 0x31; // WM_APP + 0x31
    private const int IconId = 1;

    private readonly Window _owner;
    private readonly IntPtr _hwnd;
    private readonly HwndSource _source;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly IntPtr _normalIcon;
    private readonly IntPtr _alertIcon;
    // 알림 안의 큰 아이콘. NIIF_LARGE_ICON 은 SM_CXICON 크기가 아니면 "크기가 틀렸다"(1462)로 거절한다.
    private readonly IntPtr _largeIcon;
    private bool _alert;
    private string _tip = "";
    private bool _disposed;

    /// <summary>아이콘을 눌렀다(창을 연다).</summary>
    public event Action? OpenRequested;

    /// <summary>알림을 눌렀다. 인자는 <see cref="Notify"/> 에 준 꼬리표.</summary>
    public event Action<object?>? NotificationClicked;

    /// <summary>오른쪽 클릭 메뉴를 열기 직전에 항목을 받는다. 꼬리표가 null 이면 구분선.</summary>
    public Func<IReadOnlyList<TrayMenuItem>>? MenuItems { get; set; }

    private object? _lastTag;

    public TrayIcon(Window owner, ImageSource image)
    {
        _owner = owner;
        _hwnd = new WindowInteropHelper(owner).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source.AddHook(WndProc);
        var size = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        _normalIcon = MakeIcon(image, size, alert: false);
        _alertIcon = MakeIcon(image, size, alert: true);
        var large = Math.Max(32, GetSystemMetrics(SM_CXICON));
        _largeIcon = MakeIcon(image, large, alert: false);
        Add();
    }

    public sealed record TrayMenuItem(string Text, object? Tag, bool Bold = false);

    /// <summary>답을 기다리는 세션이 있으면 아이콘 귀퉁이에 주황 점을 찍고, 툴팁을 바꾼다.</summary>
    public void SetState(bool alert, string tip)
    {
        if (_alert == alert && _tip == tip) return;
        _alert = alert;
        _tip = tip;
        var data = Data(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>Windows 알림을 띄운다. 누르면 <see cref="NotificationClicked"/> 가 꼬리표를 들고 온다.</summary>
    public void Notify(string title, string text, object? tag)
    {
        _lastTag = tag;
        var data = Data(NIF_INFO);
        data.szInfoTitle = Clip(title, 63);
        data.szInfo = Clip(text, 255);
        data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON | NIIF_RESPECT_QUIET_TIME;
        data.hBalloonIcon = _largeIcon;
        // 본문(세션 이름·도구 이름)은 기록에 남기지 않는다.
        if (!Shell_NotifyIcon(NIM_MODIFY, ref data)) AppLog.Info($"Windows 알림을 띄우지 못했습니다 · 오류 {Marshal.GetLastWin32Error()} · 크기 {data.cbSize}");
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private void Add()
    {
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        var added = Shell_NotifyIcon(NIM_ADD, ref data);
        data.uVersion = NOTIFYICON_VERSION_4;
        var versioned = Shell_NotifyIcon(NIM_SETVERSION, ref data);
        AppLog.Info($"트레이 아이콘 {(added ? "넣음" : "못 넣음")} · 버전4 {(versioned ? "예" : "아니오")}");
    }

    private NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _alert ? _alertIcon : _normalIcon,
        szTip = Clip(_tip, 127),
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated)
        {
            // 탐색기가 다시 뜨면 아이콘이 사라진다. 다시 넣는다.
            Add();
            return IntPtr.Zero;
        }
        if (msg != CallbackMessage) return IntPtr.Zero;
        handled = true;
        switch ((int)(lParam.ToInt64() & 0xFFFF))
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
                OpenRequested?.Invoke();
                break;
            case NIN_BALLOONUSERCLICK:
                var tag = _lastTag;
                _lastTag = null;
                NotificationClicked?.Invoke(tag);
                break;
            case WM_CONTEXTMENU:
                ShowMenu((short)(wParam.ToInt64() & 0xFFFF), (short)((wParam.ToInt64() >> 16) & 0xFFFF));
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>오른쪽 클릭 메뉴에서 고른 항목의 꼬리표. 메뉴 자체는 Windows 기본 메뉴다.</summary>
    public event Action<object>? MenuChosen;

    private void ShowMenu(int x, int y)
    {
        var items = MenuItems?.Invoke() ?? [];
        if (items.Count == 0) return;
        var menu = CreatePopupMenu();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Tag is null)
                    AppendMenu(menu, MF_SEPARATOR, 0, null);
                else
                    AppendMenu(menu, MF_STRING, i + 1, item.Text.Replace("&", "&&"));
                if (item.Bold && item.Tag is not null) SetMenuDefaultItem(menu, (uint)(i + 1), 0);
            }
            // 메뉴 밖을 누르면 닫히게 하려면 메뉴를 띄우기 전에 앞으로 와 있어야 한다(Windows 의 오래된 규칙).
            SetForegroundWindow(_hwnd);
            var chosen = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, x, y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            if (chosen > 0 && chosen <= items.Count && items[chosen - 1].Tag is { } tag)
                MenuChosen?.Invoke(tag);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>창 아이콘 그림을 작은 아이콘으로 굽는다. alert 면 오른쪽 아래에 주황 점을 찍는다.</summary>
    internal static byte[] RenderPng(ImageSource image, int size, bool alert)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(image, new Rect(0, 0, size, size));
            if (alert)
            {
                var r = size * 0.24;
                var center = new Point(size - r - 0.5, size - r - 0.5);
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)), null, center, r + size * 0.06, r + size * 0.06);
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xF0, 0x88, 0x3E)), null, center, r, r);
            }
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static IntPtr MakeIcon(ImageSource image, int size, bool alert)
    {
        var png = RenderPng(image, size, alert);
        // Vista 부터 아이콘 자원에 PNG 를 그대로 넣을 수 있다.
        return CreateIconFromResourceEx(png, png.Length, true, 0x00030000, size, size, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = Data(0);
        Shell_NotifyIcon(NIM_DELETE, ref data);
        _source.RemoveHook(WndProc);
        if (_normalIcon != IntPtr.Zero) DestroyIcon(_normalIcon);
        if (_alertIcon != IntPtr.Zero) DestroyIcon(_alertIcon);
        if (_largeIcon != IntPtr.Zero) DestroyIcon(_largeIcon);
    }

    // ── Win32 ────────────────────────────────────────────

    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const int NIIF_USER = 0x4, NIIF_LARGE_ICON = 0x20, NIIF_RESPECT_QUIET_TIME = 0x80;
    private const int NOTIFYICON_VERSION_4 = 4;
    private const int NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, NIN_BALLOONUSERCLICK = 0x405;
    private const int WM_CONTEXTMENU = 0x7B;
    private const int SM_CXICON = 11, SM_CXSMICON = 49;
    private const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800;
    private const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 0x2, TPM_BOTTOMALIGN = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(byte[] bits, int size, bool icon, int version, int cx, int cy, int flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, int id, string? text);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}

/// <summary>세션 상태가 바뀌었을 때 Windows 알림을 띄울지, 뭐라고 띄울지. 창 · 트레이와 떼어 시험한다.</summary>
internal static class TrayNotice
{
    /// <summary>알릴 상태면 그 상태를, 아니면 null.</summary>
    public static Agents.AgentActivity? Decide(Agents.AgentActivity before, Agents.AgentActivity after, bool windowActive, bool notify, bool notifyDone)
    {
        if (!notify || windowActive || before == after) return null;
        return after switch
        {
            Agents.AgentActivity.NeedsInput or Agents.AgentActivity.Failed => after,
            Agents.AgentActivity.Waiting when notifyDone => after,
            _ => null,
        };
    }

    /// <summary>알림 본문. detail 은 Claude 가 알려 온 권한 확인 도구 이름 같은 것.</summary>
    public static string Body(Agents.AgentActivity activity, string? detail) => activity switch
    {
        Agents.AgentActivity.NeedsInput when !string.IsNullOrWhiteSpace(detail) => Localization.Loc.F("tray.notify.permission", detail),
        Agents.AgentActivity.NeedsInput => Localization.Loc.T("tray.notify.needsInput"),
        Agents.AgentActivity.Failed => Localization.Loc.T("tray.notify.failed"),
        _ => Localization.Loc.T("tray.notify.done"),
    };
}
