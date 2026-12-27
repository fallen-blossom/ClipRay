using System.Drawing;
using ClipRay.App.Capture;
using ClipRay.App.Feedback;
using ClipRay.App.Settings;
using ClipRay.App.Infrastructure;
using Forms = System.Windows.Forms;

namespace ClipRay.App;

public partial class App
{
    private AsyncResourceLifetime? _imageOutputLifetime;
    private Task? _imageOutputRetirement;
    private bool _imageOutputAdmissionClosed;
    private bool CanDeliverImageOutput => !_imageOutputAdmissionClosed;
    private IDisposable? EnterImageOutput()
    {
        if (!CanDeliverImageOutput) return null;
        return (_imageOutputLifetime ??= new()).Enter();
    }
    private void RequestImageOutputRetirement()
    {
        Volatile.Write(ref _imageOutputAdmissionClosed, true);
        if (Volatile.Read(ref _openingRegion) is { } pending) AbortFrozenRegion(pending, false);
        if (_imageOutputRetirement is not null) return;
        _imageOutputRetirement=(_imageOutputLifetime ??= new()).RetireAsync(() => Task.CompletedTask);
        _translationRetirements.Track("image-output",_imageOutputRetirement);
    }
    internal Action<ImageDeliveryOutcome?, AppSettings>? ImageDeliveryObserver { get; set; }
    internal Action<bool, Rectangle[]>? ImageFeedbackOverride { get; set; }
    internal Action<string, Forms.ToolTipIcon>? OutputNotificationOverride { get; set; }

    internal async Task<ImageDeliveryOutcome?> RunQuickCaptureAsync(Func<Task<CapturedFrame>> capture,
        Func<CapturedFrame, IEnumerable<Rectangle>> successBounds, bool honorSystemFeedback = false)
    {
        using var owner=EnterImageOutput();
        if (owner is null) return null;
        var settings = _settings!;
        var output = _outputService!;
        ImageDeliveryOutcome? delivery = null;
        try
        {
            using var frame = await capture();
            if (!CanDeliverImageOutput) return null;
            delivery = await output.SaveWithDeliveryAsync(frame.Bitmap,canPublish:()=>CanDeliverImageOutput);
            if (!CanDeliverImageOutput) return delivery;
            ReportScreenshotCopyFailure(delivery, settings);
            if (settings.ShowBorderFeedback && (!honorSystemFeedback || CaptureFeedbackPolicy.ShouldShowAppSuccess(frame.HasSystemCaptureFeedback)))
            {
                var bounds = successBounds(frame).ToArray();
                if (ImageFeedbackOverride is {} feedback) feedback(true, bounds);
                else _feedbackService.ShowSuccess(bounds);
            }
            return delivery;
        }
        catch (Exception exception)
        {
            if (delivery is not null)
            {
                MediaDeliveryTrace.Record("capture_feedback_unavailable", null, new { Type = exception.GetType().Name, exception.HResult });
                return delivery;
            }
            if (!CanDeliverImageOutput) return null;
            ShowOutputNotification(AppInterfaceLanguage.Text(settings.InterfaceLanguage, "截图未保存，请检查输出目录后重试。", "Capture was not saved; check the output folder and retry."));
            if (settings.ShowBorderFeedback)
            {
                try
                {
                    if (ImageFeedbackOverride is {} feedback) feedback(false, []);
                    else _feedbackService.ShowFailure(Forms.Screen.FromPoint(Forms.Cursor.Position).Bounds);
                }
                catch { }
            }
            return null;
        }
        finally { try { ImageDeliveryObserver?.Invoke(delivery, settings); } catch { } }
    }

    private void ReportScreenshotCopyFailure(ImageDeliveryOutcome delivery, AppSettings settings)
    {
        if (!CanDeliverImageOutput || !delivery.ClipboardRequested) return;
        if (delivery.ClipboardCopied)
        {
            if (!delivery.ClipboardPersistenceConfirmed)
            {
                try
                {
                    SetTrayTooltip(AppInterfaceLanguage.Text(settings.InterfaceLanguage,
                        "ClipRay | 已复制；退出后的保留未确认", "ClipRay | Copied; persistence unconfirmed"));
                }
                catch { }
            }
            return;
        }
        ShowOutputNotification(AppInterfaceLanguage.Text(settings.InterfaceLanguage,
            "截图已保存。未能复制到剪贴板，可从“最近截取”重试。",
            "Screenshot saved. Copying failed; retry from Recent captures."), Forms.ToolTipIcon.Info);
    }

    private string NotifyLongCapturePreviewUnavailable(string language)
    {
        var message = AppInterfaceLanguage.Text(language,
            "长截图已保存。预览未打开，可从“最近截取”找到文件或再次复制。",
            "Scrolling capture saved. Preview unavailable; find the file or copy it from Recent captures.");
        ShowOutputNotification(message, Forms.ToolTipIcon.Info);
        return message;
    }

    private void ShowOutputNotification(string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning)
    {
        if (!CanDeliverImageOutput) return;
        try
        {
            if (OutputNotificationOverride is {} notify) notify(message, icon);
            else
            {
                SetTrayTooltip("ClipRay | " + message);
                _trayIcon?.ShowBalloonTip(4000, "ClipRay", message, icon);
            }
        }
        catch { }
    }
}
