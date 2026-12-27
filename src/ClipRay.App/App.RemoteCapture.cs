using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using ClipRay.App.Capture;
using ClipRay.App.Recording;
using ClipRay.App.Scrolling;
using ClipRay.App.Settings;
using Forms = System.Windows.Forms;

namespace ClipRay.App;

public partial class App
{
    private bool _hideRemoteRecordingControls;
    private bool _remoteCaptureControls;
    private readonly Dictionary<Window, CaptureControlVisibility> _controlWindows = [];

    private bool WantsRemoteControls(Window window) => window switch
    {
        RecordingControlWindow => !_hideRemoteRecordingControls,
        ScrollCaptureControlWindow => _remoteCaptureControls,
        _ => false,
    };

    private void RefreshRemoteControls()
    {
        // Silent recordings have a region even when they have no control strip.
        // Recording controls can remain exposed during concurrent captures only
        // when their entire native window is outside every registered region.
        var regions = _controlWindows.Values.Select(strip => strip.Region).ToArray();
        foreach (var (window, strip) in _controlWindows)
            strip.SetRemote(WantsRemoteControls(window) && (window is RecordingControlWindow || regions.Length == 1), regions);
    }

    internal void WatchCaptureControls(Window window, Rectangle region, bool protectedInitially)
    {
        var source = window is RecordingControlWindow or ScrollCaptureControlWindow
            ? HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) : null;
        var visibility = new CaptureControlVisibility(region, source, protectedInitially);
        _controlWindows.Add(window, visibility);
        window.Closed += (_, _) =>
        {
            _controlWindows.Remove(window);
            visibility.Dispose();
            RefreshRemoteControls();
        };
        RefreshRemoteControls();
    }

    private void AddRemoteCaptureActions(Forms.ContextMenuStrip menu, Forms.ToolStripMenuItem stop)
    {
        var finish = new Forms.ToolStripMenuItem("完成长截图") { Available = false };
        finish.Click += (_, _) => _longCaptureControls?.RequestCompletion();
        menu.Items.Insert(0, finish);
        var recordingRemote = new Forms.ToolStripMenuItem("远程显示选区外录屏控件（本次运行）")
        {
            CheckOnClick = true, Checked = !_hideRemoteRecordingControls,
        };
        recordingRemote.CheckedChanged += (_, _) =>
        {
            _hideRemoteRecordingControls = !recordingRemote.Checked;
            RefreshRemoteControls();
        };
        menu.Items.Add(recordingRemote);
        var scrollRemote = new Forms.ToolStripMenuItem("远程显示选区外长截图控件（本次运行）")
        {
            CheckOnClick = true, Checked = _remoteCaptureControls,
        };
        scrollRemote.CheckedChanged += (_, _) =>
        {
            _remoteCaptureControls = scrollRemote.Checked;
            RefreshRemoteControls();
        };
        menu.Items.Add(scrollRemote);
        var hint = new Forms.ToolStripMenuItem { Enabled = false, Available = false };
        menu.Items.Add(hint);
        menu.Opening += (_, _) =>
        {
            finish.Available = _longCaptureControls is { CanFinish: true };
            recordingRemote.ShortcutKeyDisplayString = recordingRemote.Checked ? AppUi("已开启", "On") : "";
            scrollRemote.ShortcutKeyDisplayString = scrollRemote.Checked ? AppUi("已开启", "On") : "";
            stop.Enabled = _recordingController?.State is "starting" or "recording";
            stop.ShortcutKeyDisplayString = string.Join(" / ",
                _hotkeyRegistration?.ActiveFor("record-stop").Select(HotkeyDisplayFormatter.Format) ?? []);
            if (stop.Enabled != (menu.Items.IndexOf(stop) == 0))
            {
                menu.Items.Remove(stop);
                menu.Items.Insert(stop.Enabled ? 0 : menu.Items.IndexOf(recordingRemote), stop);
            }
            hint.Available = _controlWindows.Any(entry => entry.Value.Suppressed
                || WantsRemoteControls(entry.Key) && !entry.Value.Exposed);
            hint.Text = AppUi("控件未远程显示，请用本菜单停止或完成", "Controls hidden remotely. Stop or finish from this menu.");
            recordingRemote.ToolTipText = AppUi("录屏控件完整位于所有正在采集的区域外时允许远程显示。否则可用托盘菜单停止。",
                "Show recording controls remotely only when fully outside all active capture regions. Otherwise, stop from this menu.");
            scrollRemote.ToolTipText = AppUi("仅在长截图单独采集且控件完整位于选区外时允许远程显示。否则可用托盘菜单完成。",
                "Show scrolling controls remotely only during a single scrolling capture and fully outside the capture region. Otherwise, finish from this menu.");
        };
    }
}
