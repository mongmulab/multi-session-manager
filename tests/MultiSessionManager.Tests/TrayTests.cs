using System.Net.Http;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MultiSessionManager.Agents;
using MultiSessionManager.Localization;

namespace MultiSessionManager.Tests;

public sealed class TrayTests
{
    [Theory]
    // 창을 안 보고 있을 때 새로 들어선 상태만 알린다.
    [InlineData(AgentActivity.Working, AgentActivity.NeedsInput, false, true, true, AgentActivity.NeedsInput)]
    [InlineData(AgentActivity.Working, AgentActivity.Failed, false, true, false, AgentActivity.Failed)]
    [InlineData(AgentActivity.Working, AgentActivity.Waiting, false, true, true, AgentActivity.Waiting)]
    // 작업 완료 알림을 껐으면 끝난 것은 알리지 않는다.
    [InlineData(AgentActivity.Working, AgentActivity.Waiting, false, true, false, null)]
    // 창을 보고 있으면 앱 안에서 보인다.
    [InlineData(AgentActivity.Working, AgentActivity.NeedsInput, true, true, true, null)]
    // 알림을 껐다.
    [InlineData(AgentActivity.Working, AgentActivity.NeedsInput, false, false, true, null)]
    // 같은 상태가 거듭 오면(권한 확인 Hook 과 Notification, Stop 뒤 idle_prompt) 한 번만.
    [InlineData(AgentActivity.NeedsInput, AgentActivity.NeedsInput, false, true, true, null)]
    [InlineData(AgentActivity.Waiting, AgentActivity.Waiting, false, true, true, null)]
    // 일하기 시작한 것은 알릴 일이 아니다.
    [InlineData(AgentActivity.Waiting, AgentActivity.Working, false, true, true, null)]
    public void Decide_when_to_notify(AgentActivity before, AgentActivity after, bool windowActive, bool notify, bool notifyDone, AgentActivity? expected) =>
        Assert.Equal(expected, TrayNotice.Decide(before, after, windowActive, notify, notifyDone));

    [Fact]
    public void Body_names_the_tool_waiting_for_permission()
    {
        Assert.Contains("Bash", TrayNotice.Body(AgentActivity.NeedsInput, "Bash"));
        Assert.Equal(Loc.T("tray.notify.needsInput"), TrayNotice.Body(AgentActivity.NeedsInput, null));
        Assert.Equal(Loc.T("tray.notify.done"), TrayNotice.Body(AgentActivity.Waiting, "Bash"));
        Assert.Equal(Loc.T("tray.notify.failed"), TrayNotice.Body(AgentActivity.Failed, null));
    }

    [Fact]
    public async Task Permission_request_reports_the_tool_before_the_state()
    {
        using var server = new HookServer();
        var order = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DetailReported += (id, detail) => { lock (order) order.Add($"detail {id} {detail}"); };
        server.Received += (id, activity) => { lock (order) order.Add($"state {id} {activity}"); done.TrySetResult(); };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.PostAsync(server.UrlFor("s1"),
            new StringContent("""{"hook_event_name":"PermissionRequest","tool_name":"Bash"}""", Encoding.UTF8, "application/json"));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["detail s1 Bash", "state s1 NeedsInput"], order);
    }

    [Fact]
    public async Task Other_hooks_report_no_detail()
    {
        using var server = new HookServer();
        var details = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DetailReported += (_, _) => Interlocked.Increment(ref details);
        server.Received += (_, _) => done.TrySetResult();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.PostAsync(server.UrlFor("s1"),
            new StringContent("""{"hook_event_name":"PostToolUse","tool_name":"Bash"}""", Encoding.UTF8, "application/json"));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, details);
    }

    [Fact]
    public void Icon_renders_with_and_without_the_alert_dot()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var image = new DrawingImage(new GeometryDrawing(Brushes.SteelBlue, null, new System.Windows.Media.RectangleGeometry(new System.Windows.Rect(0, 0, 32, 32))));
                var plain = Decode(TrayIcon.RenderPng(image, 32, alert: false));
                var alert = Decode(TrayIcon.RenderPng(image, 32, alert: true));
                Assert.Equal(32, plain.PixelWidth);
                // 오른쪽 아래 귀퉁이만 주황으로 바뀐다.
                Assert.Equal(Pixel(plain, 4, 4), Pixel(alert, 4, 4));
                Assert.NotEqual(Pixel(plain, 26, 26), Pixel(alert, 26, 26));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw error;

        static BitmapSource Decode(byte[] png) => BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        static uint Pixel(BitmapSource b, int x, int y)
        {
            var px = new byte[4];
            new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), px, 4, 0);
            return BitConverter.ToUInt32(px);
        }
    }

    [Fact]
    public void Settings_default_to_tray_and_notifications_on_but_close_quits()
    {
        var settings = AppSettings.Load(Path.Combine(Path.GetTempPath(), "msm-none-" + Guid.NewGuid().ToString("N"), "settings.json"));
        Assert.True(settings.MinimizeToTray);
        Assert.False(settings.CloseToTray);
        Assert.True(settings.Notify);
        Assert.True(settings.NotifyDone);
    }
}
