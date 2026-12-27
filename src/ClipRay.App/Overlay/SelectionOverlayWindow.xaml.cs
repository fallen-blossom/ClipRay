using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ClipRay.App.Capture;
using ClipRay.App.Editing;
using ClipRay.App.Scrolling;
using ClipRay.App.Recording;
using ClipRay.App.Settings;
using ClipRay.App.Translation;
using ClipRay.App.LiveTranslation;
using ClipRay.Core.Geometry;
using DrawingRectangle = System.Drawing.Rectangle;
using Forms = System.Windows.Forms;

namespace ClipRay.App.Overlay;

public partial class SelectionOverlayWindow : Window
{
    private const double MinimumSelectionPixels = WindowSnapService.MinimumExtent;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoActivate = 0x0010;
    private bool _behindPreview;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly CapturedFrame _frame;
    private readonly PixelRect _pixelBounds;
    private readonly Ellipse[] _handles;
    private readonly WindowSnapService _windowSnapService;
    internal double SnapPreparationMs { get; }
    internal double FrozenImageMs { get; }
    private readonly DoubleEscapePolicy _doubleEscapePolicy = new();
    private readonly DispatcherTimer _escapeHintTimer;
    private readonly bool _showPreviewHint;
    private readonly IClipboardTextSink _clipboardTextSink;
    private readonly AppSettings _interactionSettings;
    private readonly OverlayLaunchMode _launchMode;
    private readonly object? _confirmCaptureTooltip;
    private InteractionMode _mode;
    private ResizeHandle _activeHandle;
    private PixelPoint _dragStart;
    private PixelRect _selection;
    private PixelRect _selectionAtDragStart;
    private PixelRect _snapSelection;
    private EditLayer? _editLayer;
    private readonly EditPreviewCache _editPreviewCache = new();
    private List<PixelPoint>? _activeEditPoints;
    private EditTool _activeEditTool;
    private IntPtr _windowHandle;
    private bool _isSnapProposal;
    private readonly OverlaySnapInteraction _snapInteraction = new();
    private CancellationTokenSource? _snapRefinementDelay;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly OverlayTranslationSequencer _translationSequencer = new();
    private TranslationDisplayState? _translationDisplayState;
    private TranslationReadingFallback? _translationReadingFallback;
    private OverlayTranslationCheckpoint? _translationCheckpoint;
    private bool _translationPending;
    private bool _translationCanRetry;
    private bool _translationCanUseLocalFallback;
    private bool _readingTranslation;
    private bool _longCaptureActive;
    private bool _moveToolActive;
    private IReadOnlyList<PixelRect> _snapCandidates = [];
    private int _snapCandidateIndex;
    private PixelPoint _lastSnapPoint;
    private System.Drawing.Point? _latestElementPoint;
    private SnapDetectionMode _snapDetectionMode = SnapDetectionMode.WindowFirst;
    private TranslationRouteKind _translationRoute;
    private TranslationRouteKind _translationRetryRoute;
    private bool _captureDeliveryPending;
    private long _captureInputRevision;

    internal Func<ModifierKeys> ReadModifiers { get; set; } = HotkeyCapturePolicy.ReadCurrentModifiers;
    internal UiQueryScheduler SnapQueryScheduler { get; set; } = UiQueryScheduler.Shared;
    // Cold UIA providers may need several hundred milliseconds. A held Ctrl
    // is an explicit request, not a reason to delay drawing the outer window.
    internal TimeSpan? SnapQueryBudget { get; set; }
    internal Func<CancellationToken,Task> SnapQueryDelay { get; set; } = token=>Task.Delay(TimeSpan.FromMilliseconds(45),token);
    internal Func<System.Windows.Input.MouseEventArgs, PixelPoint>? ReadPointerOverride { get; set; }
    internal Func<System.Windows.Input.MouseEventArgs, MouseButtonState> ReadLeftButton { get; set; } = static e => e.LeftButton;

    private PixelPoint ReadPointer(System.Windows.Input.MouseEventArgs e) =>
        ReadPointerOverride?.Invoke(e) ?? ToPixel(e.GetPosition(OverlayCanvas));

    private sealed class NoDesktopWindows : IWindowCandidateSource
    {
        public IEnumerable<WindowSnapCandidate> Enumerate() => [];
    }

    // Prepare WPF resources once, without capturing the desktop, creating a
    // native handle, activating a window, or retaining a frame between uses.
    internal static void PrepareResources(AppSettings settings)
    {
        using var placeholder = new CapturedFrame(
            new Bitmap(1, 1, System.Drawing.Imaging.PixelFormat.Format32bppPArgb), new DrawingRectangle(0, 0, 1, 1));
        var view = new SelectionOverlayWindow(placeholder, interactionSettings: settings,
            windowCandidateSource: new NoDesktopWindows());
        view.Close();
    }

    public SelectionOverlayWindow(
        CapturedFrame frame,
        PixelRect? initialSelection = null,
        bool showPreviewHint = false,
        IClipboardTextSink? clipboardTextSink = null,
        AppSettings? interactionSettings = null,
        OverlayLaunchMode launchMode = OverlayLaunchMode.Capture,
        IWindowCandidateSource? windowCandidateSource = null,
        IUiElementCandidateSource? uiElementCandidateSource = null)
    {
        _frame = frame;
        _pixelBounds = new PixelRect(0, 0, frame.Bitmap.Width, frame.Bitmap.Height);
        _selection = initialSelection is { } selection ? ClampSelection(selection) : default;
        _showPreviewHint = showPreviewHint;
        _clipboardTextSink = clipboardTextSink ?? new WpfClipboardTextSink();
        _interactionSettings = interactionSettings ?? new AppSettings();
        _launchMode = launchMode;
        _translationRoute = ResolveConfiguredRoute(_interactionSettings);
        _translationRetryRoute = _translationRoute;
        var phase = System.Diagnostics.Stopwatch.GetTimestamp();
        _windowSnapService = new WindowSnapService(new PixelRect(
            frame.ScreenBounds.X,
            frame.ScreenBounds.Y,
            frame.ScreenBounds.Width,
            frame.ScreenBounds.Height), windowCandidateSource, uiElementCandidateSource);
        SnapPreparationMs = System.Diagnostics.Stopwatch.GetElapsedTime(phase).TotalMilliseconds;
        _escapeHintTimer = new DispatcherTimer { Interval = DoubleEscapePolicy.Window };
        _escapeHintTimer.Tick += OnEscapeHintTimerTick;
        InitializeComponent();
        CaptureLocalization.ApplyStatic(this, _interactionSettings.InterfaceLanguage);
        _confirmCaptureTooltip = ConfirmToolButton.ToolTip;
        ToolTipService.SetShowOnDisabled(ConfirmToolButton, true);
        foreach (var entry in new[] { (PenWidthInput, "画笔粗细", "Pen width"), (TextSizeInput, "文字字号", "Text font size"), (MosaicBrushInput, "马赛克笔刷大小", "Mosaic brush size"),
            (MosaicBlockInput, "马赛克像素大小", "Mosaic pixel size") })
            System.Windows.Automation.AutomationProperties.SetName(entry.Item1, AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, entry.Item2, entry.Item3));
        System.Windows.Automation.AutomationProperties.SetName(SelectionWidthInput, AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, "选区宽度", "Selection width"));
        System.Windows.Automation.AutomationProperties.SetName(SelectionHeightInput, AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, "选区高度", "Selection height"));
        System.Windows.Automation.AutomationProperties.SetName(ExtractedTextBox, T("文字提取"));
        System.Windows.Automation.AutomationProperties.SetName(TranslateToolButton, TranslationUi("翻译截图", "Translate capture"));
        TranslationRouteButton.ToolTip = TranslationUi("临时选择翻译模型", "Choose a translation model for this capture");
        System.Windows.Automation.AutomationProperties.SetName(TranslationRouteButton, (string)TranslationRouteButton.ToolTip);
        TranslationCancelButton.Content = TranslationUi("停止翻译", "Stop translation");
        TranslationRetryButton.Content = TranslationUi("重试翻译", "Retry translation");
        TranslationLocalFallbackButton.Content = TranslationUi("改用本地 LMT", "Use Local LMT");
        SelectTranslationRoute(_translationRoute);
        if (_launchMode == OverlayLaunchMode.Recording)
        {
            CaptureEditingTools.Visibility = Visibility.Collapsed;
        }

        _handles =
        [
            TopLeftHandle,
            TopHandle,
            TopRightHandle,
            RightHandle,
            BottomRightHandle,
            BottomHandle,
            BottomLeftHandle,
            LeftHandle,
        ];

        phase = System.Diagnostics.Stopwatch.GetTimestamp();
        var frozenFrame = BitmapSourceFactory.CreateFrozenFrame(frame.Bitmap);
        FrozenImage.Source = frozenFrame;
        _visualSnap = new FrozenRectangleSnap(frozenFrame, frame.ScreenBounds.X, frame.ScreenBounds.Y);
        FrozenImageMs = System.Diagnostics.Stopwatch.GetElapsedTime(phase).TotalMilliseconds;
        SourceInitialized += PositionOverCapturedScreen;
        Loaded += (_, _) =>
        {
            if (!_behindPreview) Focus();
            UpdateVisuals();
            if (!_behindPreview && IsVisible && _selection.IsEmpty && _snapInteraction.IsTracking)
                UpdateSnapProposal(Clamp(ToPixel(Mouse.GetPosition(this))));
            if (_showPreviewHint)
            {
                EscapeHint.Visibility = Visibility.Visible;
            }
            if (_launchMode == OverlayLaunchMode.Recording)
            {
                ToolStatusText.Text = T("请框选录屏区域，按 Enter 或点击确认开始录屏");
                ToolStatus.Visibility = Visibility.Visible;
            }
        };
        Closed += (_, _) =>
        {
            if (AnnotationToolButton.ContextMenu is { } annotationMenu) annotationMenu.IsOpen = false;
            AnnotationToolButton.ContextMenu = null;
            if (TranslateToolButton.ContextMenu is { } routeMenu)
            {
                routeMenu.IsOpen = false;
                TranslateToolButton.ContextMenu = null;
            }
            CancelSnapRefinement();
            _lifetime.Cancel();
            _lifetime.Dispose();
            _translationSequencer.Close();
            _escapeHintTimer.Stop();
            _editPreviewCache.Dispose();
            _frame.Dispose();
        };
        AddHandler(
            Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnMouseLeftButtonDown),
            handledEventsToo: true);
        ToolFeedbackPanel.SizeChanged += (_, _) => PositionToolFeedbackForCurrentToolbar();
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        LostMouseCapture += (_, _) =>
        {
            if (_mode != InteractionMode.Edit) return;
            _mode = InteractionMode.None;
            _activeEditPoints = null;
            UpdateEditPreview();
        };
        MouseWheel += OnMouseWheel;
    }

    public event EventHandler<Bitmap>? CaptureConfirmed;

    private string T(string source) => CaptureLocalization.Text(_interactionSettings.InterfaceLanguage, source);
    private string TranslationUi(string chinese, string english) =>
        AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, chinese, english);
    public Func<Bitmap, bool>? CaptureDelivery { get; set; }
    public Func<Bitmap, Task<bool>>? CaptureDeliveryAsync { get; set; }

    public event EventHandler<RoutedUICommand>? ToolRequested;

    public event EventHandler<LongCaptureRequest>? LongCaptureRequested;

    public event EventHandler? LongCaptureStopRequested;

    public event EventHandler<RegionRecordingRequest>? RecordingRequested;

    /// <summary>The subscriber owns and must dispose each delivered capture.</summary>
    public event EventHandler<TranslationCapture>? TranslationRequested;
    public event EventHandler<LiveTranslationStartRequest>? LiveTranslationRequested;

    public event EventHandler<TranslationCapture>? TextExtractionRequested;

    public CancellationToken LifetimeToken => _lifetime.Token;

    private void PositionOverCapturedScreen(object? sender, EventArgs e)
    {
        _windowHandle = new WindowInteropHelper(this).Handle;
        var bounds = _frame.ScreenBounds;
        SetWindowPos(_windowHandle, _behindPreview ? IntPtr.Zero : HwndTopmost, bounds.X, bounds.Y,
            bounds.Width, bounds.Height, _behindPreview ? SwpNoActivate : SwpShowWindow);
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_behindPreview || e.ChangedButton != MouseButton.Left) return;

        var point = ReadPointer(e);
        // Pressing uses the same physical pixel convention as the hover query.
        var pressedSnapProposal = _isSnapProposal && SelectionDrawableBounds.Contains(_selection, point);
        StopSnapTracking();

        if (IsControlSource(e.OriginalSource as DependencyObject))
        {
            return;
        }
        CommitTextEditor();

        var isResizeHandle = TryGetHandle(e.OriginalSource as DependencyObject, out var resizeHandle);
        if (_activeEditTool == EditTool.Picker && OverlayPickerInputRouter.TryRoutePicker(
                _activeEditTool,
                _selection,
                point,
                isResizeHandle,
                _frame.Bitmap,
                EnsureEditLayer(),
                _clipboardTextSink,
                out var pickerResult))
        {
            ApplyPickerResult(pickerResult);
            e.Handled = true;
            return;
        }

        if (OverlayMovePolicy.ShouldBeginLockedMove(_moveToolActive, _selection, point, 7 * PixelScaleX))
        {
            _dragStart = point;
            _selectionAtDragStart = _selection;
            _mode = InteractionMode.Move;
            Cursor = System.Windows.Input.Cursors.SizeAll;
            CaptureMouse();
            ResetDoubleEscape();
            e.Handled = true;
            return;
        }

        if (_moveToolActive)
        {
            e.Handled = true;
            return;
        }

        if (OverlayInputPolicy.ShouldBeginEdit(
                _activeEditTool,
                isResizeHandle,
                !_selection.IsEmpty && SelectionDrawableBounds.Contains(_selection, point)))
        {
            InvalidateInputResults();
            _activeEditPoints = [];
            StrokePointCollection.AppendClampedDistinct(_activeEditPoints, point, _selection);
            _mode = InteractionMode.Edit;
            CaptureMouse();
            UpdateActiveAnnotationPreview();
            e.Handled = true;
            return;
        }

        _dragStart = point;
        _selectionAtDragStart = _selection;
        ResetDoubleEscape();

        if (pressedSnapProposal)
        {
            _mode = InteractionMode.PendingSnapDecision;
            _snapSelection = _selection;
            _isSnapProposal = false;
        }
        else if (isResizeHandle)
        {
            _mode = InteractionMode.Resize;
            _activeHandle = resizeHandle;
        }
        else if (!_selection.IsEmpty && Contains(_selection, point))
        {
            _mode = InteractionMode.PendingRedraw;
        }
        else
        {
            _mode = InteractionMode.Draw;
            SetSelection(new PixelRect(point.X, point.Y, 0, 0));
            _isSnapProposal = false;
        }

        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_behindPreview) return;
        var point = Clamp(ReadPointer(e));
        if (_mode == InteractionMode.None)
        {
            UpdateMosaicBrushCursor(point);
            UpdatePickerHud(point);
            if (ReadLeftButton(e) != MouseButtonState.Pressed)
            {
                if (_moveToolActive)
                {
                    Cursor = OverlayMovePolicy.ShouldBeginLockedMove(true, _selection, point, 7 * PixelScaleX)
                        ? System.Windows.Input.Cursors.SizeAll
                        : System.Windows.Input.Cursors.Arrow;
                }
                else
                {
                    UpdateSnapProposal(point);
                }
            }

            return;
        }

        if (ReadLeftButton(e) != MouseButtonState.Pressed)
        {
            return;
        }

        if (_mode == InteractionMode.Edit)
        {
            if (SelectionDrawableBounds.Contains(_selection, point)
                || _activeEditTool is EditTool.Arrow or EditTool.Line or EditTool.Rectangle or EditTool.Ellipse or EditTool.Circle or EditTool.Text)
            {
                if (_activeEditTool is EditTool.Arrow or EditTool.Line or EditTool.Rectangle or EditTool.Ellipse or EditTool.Circle or EditTool.Text)
                {
                    if (_activeEditPoints!.Count > 1) _activeEditPoints.RemoveRange(1, _activeEditPoints.Count - 1);
                    StrokePointCollection.AppendClampedDistinct(_activeEditPoints, point, _selection);
                }
                else StrokePointCollection.AppendClampedDistinct(_activeEditPoints!, point, _selection);
                if (_activeEditTool == EditTool.Mosaic) UpdateEditPreview();
                else UpdateActiveAnnotationPreview();
            }

            UpdateMosaicBrushCursor(point);

            e.Handled = true;
            return;
        }

        if (_mode == InteractionMode.PendingRedraw)
        {
            if (!HasMaterialDrag(point))
            {
                e.Handled = true;
                return;
            }

            _mode = InteractionMode.Draw;
            SetSelection(SelectionMath.FromPoints(_dragStart, point));
            _isSnapProposal = false;
        }

        if (_mode == InteractionMode.PendingSnapDecision)
        {
            var outcome = OverlaySnapInteraction.ResolveProposalPress(
                _dragStart,
                point,
                released: false,
                MinimumSelectionPixels);
            if (outcome == OverlaySnapPressOutcome.Pending)
            {
                e.Handled = true;
                return;
            }

            _mode = InteractionMode.Draw;
            SetSelection(SelectionMath.FromPoints(_dragStart, point));
        }

        SetSelection(_mode switch
        {
            InteractionMode.Draw => SelectionMath.FromPoints(_dragStart, point),
            InteractionMode.Move => SelectionMath.Move(
                _selectionAtDragStart,
                point.X - _dragStart.X,
                point.Y - _dragStart.Y,
                _pixelBounds),
            InteractionMode.Resize => SelectionMath.Resize(
                _selectionAtDragStart,
                _activeHandle,
                point,
                _pixelBounds,
                MinimumSelectionPixels),
            _ => _selection,
        });

        UpdateVisuals();
        e.Handled = true;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode == InteractionMode.None)
        {
            return;
        }

        if (_mode == InteractionMode.Edit)
        {
            StrokePointCollection.AppendClampedDistinct(
                _activeEditPoints!,
                Clamp(ReadPointer(e)),
                _selection);
            CommitActiveEdit();
        }

        // A busy UI or remote input can deliver the release without a final move.
        if (_mode is InteractionMode.PendingSnapDecision or InteractionMode.PendingRedraw or InteractionMode.Draw)
        {
            var end = Clamp(ReadPointer(e));
            if (_mode == InteractionMode.Draw || HasMaterialDrag(end))
                SetSelection(SelectionMath.FromPoints(_dragStart, end));
            else if (_mode == InteractionMode.PendingSnapDecision)
                SetSelection(_snapSelection);
        }

        _mode = InteractionMode.None;
        _activeHandle = ResizeHandle.None;
        Cursor = _moveToolActive ? System.Windows.Input.Cursors.SizeAll : System.Windows.Input.Cursors.Cross;
        ReleaseMouseCapture();
        ResetDoubleEscape();
        UpdateVisuals();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // IME owns these processed keys, including Escape used to cancel a candidate.
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        var key = HotkeyCapturePolicy.ResolveEventKey(
            e.Key,
            e.SystemKey,
            e.ImeProcessedKey,
            e.DeadCharProcessedKey);
        var modifiers = ReadModifiers();
        if (key == Key.Enter && modifiers == ModifierKeys.None
            && (TranslationRouteButton.IsKeyboardFocusWithin || TranslationCancelButton.IsKeyboardFocusWithin
                || TranslationRetryButton.IsKeyboardFocusWithin || TranslationLocalFallbackButton.IsKeyboardFocusWithin
                || TranslationToggle.IsKeyboardFocusWithin || TranslationReadingButton.IsKeyboardFocusWithin))
        {
            return;
        }
        if (key == Key.Escape && _readingTranslation && TextExtractionPanel.Visibility == Visibility.Visible)
        {
            CloseReadingPanel();
            e.Handled = true;
            return;
        }
        if (HandleAnnotationKey(key, modifiers)) { e.Handled = true; return; }
        var textBox = FindInputTextBox(e.OriginalSource as DependencyObject)
            ?? FindInputTextBox(Keyboard.FocusedElement as DependencyObject);
        if (textBox is not null && key != Key.Escape)
        {
            if (!textBox.IsReadOnly && key == Key.Enter && modifiers == ModifierKeys.None
                && (ReferenceEquals(textBox, SelectionWidthInput) || ReferenceEquals(textBox, SelectionHeightInput)))
            {
                OnApplySelectionSize(textBox, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }
        UpdateSnapDetectionMode(modifiers);
        if (key is Key.LeftCtrl or Key.RightCtrl)
        {
            e.Handled = true;
            return;
        }
        if (!_longCaptureActive && OverlayLaunchInputPolicy.IsImmediateCancel(_launchMode, key, modifiers))
        {
            Close();
            e.Handled = true;
            return;
        }

        if (!_longCaptureActive && OverlayLaunchInputPolicy.IsConfirm(
                _launchMode,
                _interactionSettings.ConfirmCaptureHotkey,
                _interactionSettings.ConfirmCaptureSecondaryHotkey,
                key,
                modifiers))
        {
            OverlayTool.Confirm.Execute(null, this);
            e.Handled = true;
            return;
        }

        if (_longCaptureActive && HotkeyCapturePolicy.MatchesAny(
                _interactionSettings.StopLongCaptureHotkey,
                _interactionSettings.StopLongCaptureSecondaryHotkey,
                key,
                modifiers))
        {
            LongCaptureStopRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (!_longCaptureActive
            && key == Key.Z
            && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            RedoLastEdit();
            e.Handled = true;
            return;
        }

        if (!_longCaptureActive
            && key == Key.Z
            && modifiers == ModifierKeys.Control)
        {
            UndoLastEdit();
            e.Handled = true;
            return;
        }

        if (!HotkeyCapturePolicy.MatchesAny(
                _interactionSettings.CancelCaptureHotkey,
                _interactionSettings.CancelCaptureSecondaryHotkey,
                key,
                modifiers)) return;

        if (_doubleEscapePolicy.Press(DateTimeOffset.UtcNow) is DoubleEscapeResult.Close)
        {
            Close();
        }
        else
        {
            ShowEscapeHint();
        }

        e.Handled = true;
    }

    private void UndoLastEdit()
    {
        CommitTextEditor();
        if (_editLayer?.UndoLast() != true) return;
        InvalidateInputResults();
        ToolStatusText.Text = T("已撤回上一步");
        ToolStatus.Visibility = Visibility.Visible;
        UpdateEditPreview();
    }

    private void RedoLastEdit()
    {
        CommitTextEditor();
        if (_editLayer?.RedoLast() != true) return;
        InvalidateInputResults();
        ToolStatusText.Text = T("已重做上一步");
        ToolStatus.Visibility = Visibility.Visible;
        UpdateEditPreview();
    }

    private void OnOverlayToolExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (_isSnapProposal && e.Command != OverlayTool.Cancel && e.Command != OverlayTool.Undo)
            LockCurrentProposal();
        if (e.Command == OverlayTool.Cancel)
        {
            Close();
        }
        else if (e.Command == OverlayTool.Confirm)
        {
            ConfirmSelection();
        }
        else if (e.Command == OverlayTool.Move)
        {
            SelectMoveTool();
        }
        else if (e.Command == OverlayTool.Pen)
        {
            SelectEditingTool(EditTool.Pen);
        }
        else if (e.Command == OverlayTool.Mosaic)
        {
            SelectEditingTool(EditTool.Mosaic);
        }
        else if (e.Command == OverlayTool.Picker)
        {
            SelectEditingTool(EditTool.Picker);
        }
        else if (e.Command == OverlayTool.ExtractText)
        {
            RequestTextExtraction();
        }
        else if (e.Command == OverlayTool.LongCapture)
        {
            StartLongCapture(ScrollCaptureMode.Manual);
        }
        else if (e.Command == OverlayTool.Translate)
        {
            RequestTranslation();
        }
        else if (e.Command == OverlayTool.LiveTranslate)
        {
            if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
            var request = new LiveTranslationStartRequest(new PixelRect(
                _selection.X + _frame.ScreenBounds.X, _selection.Y + _frame.ScreenBounds.Y,
                _selection.Width, _selection.Height), ResolveConfiguredLiveRoute(_interactionSettings),
                _interactionSettings.TranslationTargetLanguage);
            Close();
            LiveTranslationRequested?.Invoke(this, request);
        }
        else if (e.Command == OverlayTool.Record)
        {
            RequestRecording();
        }
        else if (e.Command == OverlayTool.Undo)
        {
            UndoLastEdit();
        }
        else if (e.Command is RoutedUICommand command)
        {
            ToolRequested?.Invoke(this, command);
            ToolStatusText.Text = $"{command.Text}将在后续任务提供";
            ToolStatus.Visibility = Visibility.Visible;
        }

        e.Handled = true;
    }

    public void ShowLongCaptureChoicesForPreview() => ShowLongCaptureChoice();

    public void ShowLongCaptureProgress(int frameCount, string status)
    {
        _longCaptureActive = true;
        ToolStatusText.Text = $"{status}：{frameCount} 帧";
        ToolStatus.Visibility = Visibility.Visible;
        StopLongCaptureButton.Visibility = Visibility.Visible;
    }

    public void RestoreAfterLongCapture(string status)
    {
        _longCaptureActive = false;
        IsHitTestVisible = true;
        StopLongCaptureButton.Visibility = Visibility.Collapsed;
        ToolStatusText.Text = status;
        ToolStatus.Visibility = Visibility.Visible;
        Show();
        Activate();
    }

    private void ShowLongCaptureChoice()
    {
        if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        PenProperties.Visibility = Visibility.Collapsed;
        MosaicProperties.Visibility = Visibility.Collapsed;
        LongCaptureProperties.Visibility = Visibility.Visible;
        ToolProperties.Visibility = Visibility.Visible;
        ToolStatusText.Text = T("选择滚动方式");
        ToolStatus.Visibility = Visibility.Visible;
        UpdateVisuals();
    }

    private void OnManualLongCapture(object sender, RoutedEventArgs e) => StartLongCapture(ScrollCaptureMode.Manual);

    private void OnAutomaticLongCapture(object sender, RoutedEventArgs e) => StartLongCapture(ScrollCaptureMode.Automatic);

    private void OnStopLongCapture(object sender, RoutedEventArgs e) => LongCaptureStopRequested?.Invoke(this, EventArgs.Empty);

    private void StartLongCapture(ScrollCaptureMode mode)
    {
        if (_longCaptureActive || _selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        var region = ToCropRectangle(_selection, _frame.Bitmap.Width, _frame.Bitmap.Height);
        region.Offset(_frame.ScreenBounds.Location);
        LongCaptureRequested?.Invoke(this, new LongCaptureRequest(region, mode));
    }

    public bool ShowTranslation(long version, PixelRect selectionSnapshot, IReadOnlyList<InPlaceLayoutItem> items)
    {
        if (!IsLoaded || !_translationSequencer.IsLatest(version)) return false;
        var displayMode = _translationDisplayState?.Mode ?? TranslationDisplayMode.Translated;
        if (items.Count > 0 || _translationDisplayState is not null) _captureInputRevision++;
        TranslationLayer.Children.Clear();
        if (items.Count == 0)
        {
            _translationDisplayState = null;
            TranslationLayer.Visibility = Visibility.Collapsed;
            TranslationToggle.Visibility = Visibility.Collapsed;
            return true;
        }
        var mappedItems = items
            .Select(item => item with
            {
                Bounds = OverlayTranslationSequencer.MapToScreen(selectionSnapshot, item.Bounds),
                ErasureBounds = OverlayTranslationSequencer.MapToScreen(selectionSnapshot, item.PatchBounds),
            })
            .ToArray();
        TranslationLayer.Children.Add(TranslationOverlayElementFactory.CreateLayer(
            mappedItems, PixelScaleX, PixelScaleY));
        _translationDisplayState = new TranslationDisplayState(displayMode, mappedItems);
        ApplyTranslationDisplayState();
        TranslationToggle.Visibility = Visibility.Visible;
        return true;
    }

    public void ShowTranslationStatus(string status, string? privacyNotice = null)
    {
        ToolStatusText.Text = status;
        ToolStatusText.ToolTip = privacyNotice;
        ToolStatus.Visibility = Visibility.Visible;
    }

    public void HideTranslationStatus()
    {
        ToolStatusText.ToolTip = null;
        ToolStatus.Visibility = Visibility.Collapsed;
    }

    public bool TryShowTranslationStatus(long version, string status, string? privacyNotice = null)
    {
        if (!IsLoaded || !_translationPending || !_translationSequencer.IsLatest(version)) return false;
        ShowTranslationStatus(status, privacyNotice);
        return true;
    }

    public bool TryCompleteTranslationAttempt(
        long version,
        string status,
        string? tooltip = null,
        OverlayTranslationCheckpoint? checkpoint = null,
        bool? canRetry = null,
        bool allowLocalFallback = false)
    {
        if (!IsLoaded || !_translationPending || !_translationSequencer.IsLatest(version)) return false;
        _translationCheckpoint = checkpoint ?? _translationCheckpoint;
        _translationCanRetry = canRetry ?? (checkpoint is null || !checkpoint.Outcome.IsSuccess);
        _translationCanUseLocalFallback = allowLocalFallback;
        SetTranslationPending(false);
        ShowTranslationStatus(status, tooltip);
        return true;
    }

    private void SetTranslationPending(bool pending)
    {
        var returnFocus = TranslationCancelButton.IsKeyboardFocusWithin || TranslationRetryButton.IsKeyboardFocusWithin
            || TranslationLocalFallbackButton.IsKeyboardFocusWithin || (pending && TranslateToolButton.IsKeyboardFocusWithin);
        _translationPending = pending;
        TranslateToolButton.IsEnabled = !pending;
        ConfirmToolButton.IsEnabled = !pending && !_captureDeliveryPending;
        if (!_captureDeliveryPending)
        {
            ConfirmToolButton.ToolTip = pending
                ? TranslationUi("请等待翻译完成，或停止翻译后保存当前画面。", "Wait for translation to finish or stop it to save the current image.")
                : _confirmCaptureTooltip;
        }
        TranslationCancelButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        TranslationRetryButton.Visibility = !pending && _translationCanRetry ? Visibility.Visible : Visibility.Collapsed;
        TranslationLocalFallbackButton.Visibility = !pending && _translationCanRetry && _translationCanUseLocalFallback
            && _translationRetryRoute != TranslationRouteKind.LocalLmt
            ? Visibility.Visible : Visibility.Collapsed;
        if (returnFocus)
        {
            if (pending) TranslationCancelButton.Focus();
            else if (_translationCanRetry) TranslationRetryButton.Focus();
            else TranslateToolButton.Focus();
        }
    }

    private void OnCancelTranslation(object sender, RoutedEventArgs e)
    {
        if (!_translationPending) return;
        _translationSequencer.CancelPending();
        _translationCanRetry = true;
        SetTranslationPending(false);
        ShowTranslationStatus(TranslationUi("已停止翻译；可以重试这张图。", "Translation stopped. You can retry this capture."));
    }

    private void OnRetryTranslation(object sender, RoutedEventArgs e) => RequestTranslation();

    private void OnRetryTranslationLocally(object sender, RoutedEventArgs e) =>
        StartTranslationAttempt(TranslationRouteKind.LocalLmt);

    private void OnTranslationToggle(object sender, RoutedEventArgs e)
    {
        if (_translationDisplayState is null)
        {
            var showTranslation = TranslationLayer.Visibility != Visibility.Visible;
            TranslationLayer.Visibility = showTranslation ? Visibility.Visible : Visibility.Collapsed;
            TranslationToggle.Content = showTranslation ? T("显示原文") : T("显示译文");
            return;
        }
        _translationDisplayState = _translationDisplayState.Toggle();
        _captureInputRevision++;
        ApplyTranslationDisplayState();
    }

    private void ApplyTranslationDisplayState()
    {
        if (_translationDisplayState is null) return;
        TranslationLayer.Visibility = _translationDisplayState.Mode == TranslationDisplayMode.Translated
            ? Visibility.Visible
            : Visibility.Collapsed;
        TranslationToggle.Content = T(_translationDisplayState.ToggleLabel);
    }

    private void RequestTranslation() => StartTranslationAttempt(null);

    private void StartTranslationAttempt(TranslationRouteKind? requestedRoute)
    {
        if (_translationPending || _captureDeliveryPending
            || _selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        CommitTextEditor();
        if (TranslationRequested is not { } translate) return;
        var route = requestedRoute ?? (_translationCanRetry ? _translationRetryRoute : _translationRoute);
        if (!_translationCanRetry) _translationCheckpoint = null;
        _translationRetryRoute = route;
        if (!_readingTranslation && TextExtractionPanel.Visibility == Visibility.Visible)
        {
            TextExtractionPanel.Visibility = Visibility.Collapsed;
            ExtractedTextBox.Clear();
        }
        var captureBounds = SelectionCapturePolicy.CreateOcrCaptureBounds(_selection, _pixelBounds);
        var request = _translationSequencer.Begin(_selection, LifetimeToken);
        SetTranslationPending(true);
        ShowTranslationStatus(TranslationUi("正在准备翻译…", "Preparing translation…"));
        try
        {
            var bitmap = CreateRecognitionCapture(captureBounds);
            TranslationCaptureDispatcher.Dispatch(translate, this,
                new TranslationCapture(request.Version, bitmap, request.Selection, captureBounds,
                    route, request.Token, _translationCheckpoint));
        }
        catch
        {
            TryCompleteTranslationAttempt(request.Version,
                TranslationUi("未能开始翻译。请重试这张图。", "Translation could not start. Retry this capture."),
                canRetry: true, allowLocalFallback: _translationCanUseLocalFallback);
        }
    }

    private void OnTranslationRouteButtonClick(object sender, RoutedEventArgs e) => ShowTranslationRouteMenuVisualPreview();

    private void OnTranslateToolRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowTranslationRouteMenuVisualPreview();
    }

    public void ShowTranslationRouteMenuVisualPreview()
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = TranslationRouteButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
            Style = (Style)FindResource("DarkContextMenuStyle"),
        };
        foreach (var option in TranslationRouteCatalog.Options)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = T(option.DisplayName),
                IsCheckable = true,
                IsChecked = option.Kind == _translationRoute,
                Tag = option.Kind,
                Style = (Style)FindResource("DarkMenuItemStyle"),
            };
            item.Click += (_, _) =>
            {
                SelectTranslationRoute((TranslationRouteKind)item.Tag);
            };
            menu.Items.Add(item);
        }
        TranslateToolButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    public void CloseTranslationRouteMenuVisualPreview()
    {
        if (TranslateToolButton.ContextMenu is not { } menu) return;
        menu.IsOpen = false;
        TranslateToolButton.ContextMenu = null;
    }

    private static TranslationRouteKind ResolveConfiguredRoute(AppSettings settings) =>
        settings.Provider == "Local LMT"
            ? TranslationRouteKind.LocalLmt
            : settings.Provider == "Machine"
                ? TranslationRouteKind.Machine
                : TranslationRouteKind.DeepSeekFlash;

    private static TranslationRouteKind ResolveConfiguredLiveRoute(AppSettings settings) =>
        settings.LiveTranslationProvider == "Machine"
            ? TranslationRouteKind.Machine
            : TranslationRouteKind.DeepSeekFlash;

    private void SelectTranslationRoute(TranslationRouteKind route)
    {
        var supersedesAttempt = _translationPending && _translationRetryRoute != route;
        _translationRoute = route;
        _translationRetryRoute = route;
        if (supersedesAttempt)
        {
            _translationSequencer.CancelPending();
            _translationCanRetry = true;
            SetTranslationPending(false);
            ShowTranslationStatus(TranslationUi("已切换模型，可以用新模型重试这张图。", "Model changed. You can retry this capture with the new model."));
        }
        else SetTranslationPending(_translationPending);
        var routeName = T(TranslationRouteCatalog.Get(route).ShortName);
        TranslateToolButton.ToolTip = AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage,
            $"翻译：{routeName}（右键切换）", $"Translate: {routeName} (right-click to change)");
    }

    private void RequestTextExtraction()
    {
        CommitTextEditor();
        if (TextExtractionPanel.Visibility == Visibility.Visible)
        {
            if (_readingTranslation)
            {
                CloseReadingPanel();
                return;
            }
            _translationSequencer.CancelPending();
            TextExtractionPanel.Visibility = Visibility.Collapsed;
            return;
        }
        if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        InvalidateInputResults();
        var request = _translationSequencer.Begin(_selection, LifetimeToken);
        var captureBounds = SelectionCapturePolicy.CreateOcrCaptureBounds(request.Selection, _pixelBounds);
        var bitmap = CreateRecognitionCapture(captureBounds);
        ExtractedTextBox.Text = string.Empty;
        ConfigureReadingPanel(false);
        ExtractionStatusText.Text = T("正在运行本地 OCR 快速路径…");
        TextExtractionPanel.Visibility = Visibility.Visible;
        PositionTextExtractionPanel();
        UpdateVisuals();
        TranslationCaptureDispatcher.Dispatch(
            TextExtractionRequested,
            this,
            new TranslationCapture(request.Version, bitmap, request.Selection, captureBounds, token: request.Token));
    }

    public bool ShowExtractedText(long version, string text, string status)
    {
        if (!IsLoaded || !_translationSequencer.IsLatest(version)) return false;
        ConfigureReadingPanel(false);
        ExtractedTextBox.Text = text;
        ExtractionStatusText.Text = status;
        TextExtractionPanel.Visibility = Visibility.Visible;
        PositionTextExtractionPanel();
        UpdateVisuals();
        return true;
    }

    public bool ShowTranslationFallback(long version, ApplicationTranslationOutcome outcome)
    {
        if (!IsLoaded || !_translationSequencer.IsLatest(version)) return false;
        _translationReadingFallback = TranslationReadingFallback.Create(outcome);
        TranslationReadingButton.Visibility = _translationReadingFallback.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        TranslationReadingButton.Content = _interactionSettings.InterfaceLanguage == "en"
            ? $"Read text ({_translationReadingFallback.Count})"
            : $"阅读译文（{_translationReadingFallback.Count}）";
        TranslationReadingButton.ToolTip = T("未原位显示的译文");
        if (_readingTranslation && TextExtractionPanel.Visibility == Visibility.Visible)
        {
            if (_translationReadingFallback.Count > 0)
                ExtractedTextBox.Text = _translationReadingFallback.Text;
            else
            {
                TextExtractionPanel.Visibility = Visibility.Collapsed;
                _readingTranslation = false;
                if (_translationPending) TranslationCancelButton.Focus();
                else TranslateToolButton.Focus();
            }
        }
        UpdateVisuals();
        return true;
    }

    private void ConfigureReadingPanel(bool translation)
    {
        _readingTranslation = translation;
        ExtractionTitle.Text = translation ? T("未原位显示的译文") : T("文字提取");
        ExtractionHint.Text = translation ? T("仅显示已成功翻译的内容") : T("按视觉行保留换行");
        System.Windows.Automation.AutomationProperties.SetName(ExtractedTextBox, ExtractionTitle.Text);
    }

    private void OnReadTranslation(object sender, RoutedEventArgs e)
    {
        if (_translationReadingFallback is not { Count: > 0 } fallback) return;
        if (_readingTranslation && TextExtractionPanel.Visibility == Visibility.Visible)
        {
            CloseReadingPanel();
            return;
        }
        ConfigureReadingPanel(true);
        ExtractedTextBox.Text = fallback.Text;
        ExtractionStatusText.Text = T("为保留原画面，这些译文未覆盖到截图");
        TextExtractionPanel.Visibility = Visibility.Visible;
        PositionTextExtractionPanel();
        UpdateVisuals();
        ExtractedTextBox.Focus();
    }

    private void CloseReadingPanel()
    {
        TextExtractionPanel.Visibility = Visibility.Collapsed;
        TranslationReadingButton.Focus();
        UpdateVisuals();
    }

    public void ShowModernVisualPreview()
    {
        SelectEditingTool(EditTool.Mosaic);
        ExtractedTextBox.Text = "我要深色背景，现代、简约风格。\r\n线条图案装饰可以有，但不要显得陈旧。\r\n移动工具锁定尺寸后可拖动边框。\r\n文字提取必须按视觉行保留换行。";
        ExtractionStatusText.Text = "已识别 4 行 · PP-OCR 主路径";
        TextExtractionPanel.Visibility = Visibility.Visible;
        PositionTextExtractionPanel();
        UpdateMosaicBrushCursor(new PixelPoint(_selection.X + _selection.Width / 2, _selection.Y + _selection.Height / 2));
    }

    public void ShowColorVisualPreview() => SelectEditingTool(EditTool.Pen);

    public void ShowPickerVisualPreview()
    {
        SelectEditingTool(EditTool.Picker);
        UpdatePickerHud(new PixelPoint(_selection.X + _selection.Width / 2, _selection.Y + _selection.Height / 2));
    }

    public void ShowTranslationFocusVisualPreview()
    {
        var request = _translationSequencer.Begin(_selection);
        var firstBounds = new PixelRect(12, 10, Math.Max(40, _selection.Width - 24), 20);
        var secondBounds = new PixelRect(12, 38, Math.Max(40, _selection.Width - 24), 20);
        ShowTranslation(request.Version, request.Selection, [
            new InPlaceLayoutItem(
                new ClipRay.App.Ocr.OcrTextBlock("preview", firstBounds, []),
                "Translation stays in the frozen overlay",
                firstBounds,
                InPlaceBackgroundMode.ComplexBacking,
                System.Drawing.Color.FromArgb(210, 13, 18, 28),
                System.Drawing.Color.White),
            new InPlaceLayoutItem(
                new ClipRay.App.Ocr.OcrTextBlock("预览", secondBounds, []),
                "原位翻译 · 按整张截图坐标覆盖",
                secondBounds,
                InPlaceBackgroundMode.ComplexBacking,
                System.Drawing.Color.FromArgb(210, 13, 18, 28),
                System.Drawing.Color.White),
        ]);
    }

    private void OnCopyExtractedText(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ExtractedTextBox.Text)) return;
        var copied = TextClipboardPublisher.TryCopy(ExtractedTextBox.Text, _clipboardTextSink.SetText);
        ExtractionStatusText.Text = copied switch
        {
            TextCopyResult.Copied => T("已按行复制到剪贴板"),
            TextCopyResult.Busy => T("剪贴板暂忙，请稍后重试"),
            _ => T("剪贴板暂不可用，请重试"),
        };
    }

    private void OnCloseTextExtraction(object sender, RoutedEventArgs e)
    {
        if (_readingTranslation) { CloseReadingPanel(); return; }
        _translationSequencer.CancelPending();
        TextExtractionPanel.Visibility = Visibility.Collapsed;
    }

    private void RequestRecording()
    {
        if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        var region = new DrawingRectangle(
            _frame.ScreenBounds.X + (int)_selection.X,
            _frame.ScreenBounds.Y + (int)_selection.Y,
            (int)_selection.Width,
            (int)_selection.Height);
        IsHitTestVisible = false;
        Hide();
        RecordingRequested?.Invoke(this, new RegionRecordingRequest(region));
    }

    public void RestoreAfterRecordingFailure(string status)
    {
        IsHitTestVisible = true;
        ShowTranslationStatus(status);
        Show();
        Activate();
    }

    private async void ConfirmSelection() => await ConfirmSelectionCoreAsync();

    private void SelectEditingTool(EditTool tool)
    {
        if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels)
        {
            return;
        }

        CommitTextEditor();
        _moveToolActive = false;
        MoveToolButton.Background = System.Windows.Media.Brushes.Transparent;
        var layer = EnsureEditLayer();
        if (_activeEditTool == tool)
        {
            layer.SwitchTool(EditTool.None);
            _activeEditTool = EditTool.None;
            PenProperties.Visibility = Visibility.Collapsed;
            MosaicProperties.Visibility = Visibility.Collapsed;
            SizeProperties.Visibility = Visibility.Collapsed;
            ToolProperties.Visibility = Visibility.Collapsed;
            PickerHud.Visibility = Visibility.Collapsed;
            ToolStatusText.Text = T("编辑模式已关闭：可拖动选区或调整手柄");
            ToolStatus.Visibility = Visibility.Visible;
            UpdateVisuals();
            return;
        }

        layer.SwitchTool(tool);
        _activeEditTool = tool;
        PenProperties.Visibility = tool != EditTool.Mosaic ? Visibility.Visible : Visibility.Collapsed;
        PenWidthLabel.Visibility = PenWidthInput.Visibility = tool == EditTool.Text ? Visibility.Collapsed : Visibility.Visible;
        TextSizeLabel.Visibility = TextSizeInput.Visibility = tool == EditTool.Text ? Visibility.Visible : Visibility.Collapsed;
        MosaicProperties.Visibility = tool == EditTool.Mosaic ? Visibility.Visible : Visibility.Collapsed;
        SizeProperties.Visibility = Visibility.Collapsed;
        ToolProperties.Visibility = tool == EditTool.Picker ? Visibility.Collapsed : Visibility.Visible;
        PenColorInput.Text = $"#{layer.PenColor.R:X2}{layer.PenColor.G:X2}{layer.PenColor.B:X2}";
        UpdateSelectedPenColor(layer.PenColor);
        if (tool != EditTool.Picker) PickerHud.Visibility = Visibility.Collapsed;
        ToolStatusText.Text = tool switch
        {
            EditTool.Pen => T("画笔：在选区内拖动绘制"),
            EditTool.Mosaic => T("马赛克：在选区内拖动涂抹"),
            EditTool.Arrow => T("箭头：拖动绘制由细到粗的箭头"),
            EditTool.Line => T("直线：拖动绘制"),
            EditTool.Rectangle => T("矩形：拖动绘制，Shift 绘制正方形"),
            EditTool.Ellipse => T("椭圆：拖动绘制，Shift 绘制圆形"),
            EditTool.Circle => T("圆形：拖动绘制"),
            EditTool.Text => T("文字框：点击或拖动输入，Ctrl+Enter 完成"),
            _ => T("取色：点击冻结截图中的像素"),
        };
        ToolStatus.Visibility = Visibility.Visible;
        UpdateVisuals();
    }

    private void SelectMoveTool()
    {
        if (_selection.Width < MinimumSelectionPixels || _selection.Height < MinimumSelectionPixels) return;
        CommitTextEditor();
        _moveToolActive = !_moveToolActive;
        _activeEditTool = EditTool.None;
        _editLayer?.SwitchTool(EditTool.None);
        PenProperties.Visibility = Visibility.Collapsed;
        MosaicProperties.Visibility = Visibility.Collapsed;
        SizeProperties.Visibility = Visibility.Collapsed;
        ToolProperties.Visibility = Visibility.Collapsed;
        MosaicBrushCursor.Visibility = Visibility.Collapsed;
        PickerHud.Visibility = Visibility.Collapsed;
        MoveToolButton.Background = _moveToolActive
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 75, 116))
            : System.Windows.Media.Brushes.Transparent;
        Cursor = _moveToolActive ? System.Windows.Input.Cursors.SizeAll : System.Windows.Input.Cursors.Cross;
        ToolStatusText.Text = _moveToolActive ? T("移动：尺寸已锁定，拖动框内或边框") : T("移动模式已关闭");
        ToolStatus.Visibility = Visibility.Visible;
        UpdateVisuals();
    }

    private EditLayer EnsureEditLayer()
    {
        if (_editLayer is null)
        {
            _editLayer = new EditLayer(_selection);
        }
        else
        {
            _editLayer.UpdateSelection(_selection);
        }

        return _editLayer;
    }

    private void CommitActiveEdit()
    {
        if (_activeEditPoints is not { Count: > 0 } points)
        {
            return;
        }

        var layer = EnsureEditLayer();
        if (_activeEditTool == EditTool.Pen)
        {
            layer.AddPenStroke(new PenStroke(points, layer.PenColor, layer.PenWidth));
        }
        else if (_activeEditTool == EditTool.Mosaic)
        {
            layer.AddMosaicStroke(new MosaicStroke(points, layer.MosaicBrushSize, layer.MosaicBlockSize));
        }
        else if (_activeEditTool == EditTool.Text)
        {
            StartTextEditor(points[0], points[^1]);
        }
        else if (ActiveShapeAnnotation() is { } annotation
            && (annotation.Kind is AnnotationKind.Arrow or AnnotationKind.Line ? annotation.Bounds.Width + annotation.Bounds.Height >= 2
                : annotation.Bounds.Width > 0 && annotation.Bounds.Height > 0))
        {
            layer.AddAnnotation(annotation);
        }

        _activeEditPoints = null;
        InvalidateInputResults();
        UpdateEditPreview();
    }

    private void ApplyPickerResult(SourceColorPickResult result)
    {
        PenColorInput.Text = result.Text;
        UpdateSelectedPenColor(EnsureEditLayer().PenColor);
        UpdateAnnotationTextColor();
        ToolStatusText.Text = result.Copied
            ? AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, $"已复制 {result.Text}", $"Copied {result.Text}")
            : AppInterfaceLanguage.Text(_interactionSettings.InterfaceLanguage, $"已取色 {result.Text}，剪贴板暂不可用", $"Picked {result.Text}; clipboard unavailable");
        ToolStatus.Visibility = Visibility.Visible;
    }

    private void OnPenColorChanged(object sender, TextChangedEventArgs e)
    {
        if (_editLayer is null)
        {
            return;
        }

        try
        {
            _editLayer.SetPenColor(System.Drawing.ColorTranslator.FromHtml(PenColorInput.Text));
            UpdateSelectedPenColor(_editLayer.PenColor);
            UpdateAnnotationTextColor();
        }
        catch (ArgumentException)
        {
        }
    }

    private void OnPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (FindInputTextBox(e.OriginalSource as DependencyObject) is not null
            || FindInputTextBox(Keyboard.FocusedElement as DependencyObject) is not null) return;
        UpdateSnapDetectionMode(ReadModifiers());
        var key = HotkeyCapturePolicy.ResolveEventKey(
            e.Key,
            e.SystemKey,
            e.ImeProcessedKey,
            e.DeadCharProcessedKey);
        if (key is Key.LeftCtrl or Key.RightCtrl) e.Handled = true;
    }

    private void UpdateSnapDetectionMode(ModifierKeys modifiers)
    {
        var mode = SnapDetectionModePolicy.Resolve(modifiers);
        if (mode == _snapDetectionMode) return;
        if (_snapInteraction.IsTracking && _isSnapProposal)
            ProposeAt(_lastSnapPoint, mode);
        else if (_snapInteraction.IsTracking && _selection.IsEmpty && IsVisible && _windowHandle != IntPtr.Zero)
            ProposeAt(Clamp(ToPixel(Mouse.GetPosition(this))), mode);
        else
            _snapDetectionMode = mode;
    }

    private void OnPresetColor(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string value }) SetPenColor(System.Drawing.ColorTranslator.FromHtml(value));
    }

    private void OnOpenColorPalette(object sender, RoutedEventArgs e)
    {
        var current = EnsureEditLayer().PenColor;
        using var dialog = new Forms.ColorDialog
        {
            AllowFullOpen = true,
            FullOpen = true,
            Color = current,
        };
        if (dialog.ShowDialog() == Forms.DialogResult.OK) SetPenColor(dialog.Color);
    }

    private void SetPenColor(System.Drawing.Color color)
    {
        EnsureEditLayer().SetPenColor(color);
        PenColorInput.Text = ColorDisplay.Format(color).Hex;
        UpdateSelectedPenColor(color);
    }

    private void UpdateSelectedPenColor(System.Drawing.Color color) =>
        SelectedPenColor.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(color.R, color.G, color.B));

    private void UpdatePickerHud(PixelPoint point)
    {
        if (_activeEditTool != EditTool.Picker || _selection.IsEmpty || !Contains(_selection, point))
        {
            PickerHud.Visibility = Visibility.Collapsed;
            return;
        }

        var x = Math.Clamp((int)Math.Floor(point.X), 0, _frame.Bitmap.Width - 1);
        var y = Math.Clamp((int)Math.Floor(point.Y), 0, _frame.Bitmap.Height - 1);
        var color = _frame.Bitmap.GetPixel(x, y);
        var display = ColorDisplay.Format(color);
        PickerHudHex.Text = display.Hex;
        PickerHudRgb.Text = display.Rgb;
        PickerHudSwatch.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(color.R, color.G, color.B));
        var dip = ToDip(point);
        Canvas.SetLeft(PickerHud, Math.Min(Math.Max(8, dip.X + 18), Math.Max(8, ActualWidth - 166)));
        Canvas.SetTop(PickerHud, Math.Min(Math.Max(8, dip.Y + 18), Math.Max(8, ActualHeight - 66)));
        PickerHud.Visibility = Visibility.Visible;
    }

    private void OnToggleSizeEditor(object sender, RoutedEventArgs e)
    {
        CommitTextEditor();
        PenProperties.Visibility = Visibility.Collapsed;
        MosaicProperties.Visibility = Visibility.Collapsed;
        LongCaptureProperties.Visibility = Visibility.Collapsed;
        SizeProperties.Visibility = SizeProperties.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ToolProperties.Visibility = SizeProperties.Visibility;
        SelectionWidthInput.Text = Math.Round(_selection.Width).ToString(System.Globalization.CultureInfo.InvariantCulture);
        SelectionHeightInput.Text = Math.Round(_selection.Height).ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateVisuals();
    }

    private void OnApplySelectionSize(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(SelectionWidthInput.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var width)
            || !double.TryParse(SelectionHeightInput.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var height)
            || width < MinimumSelectionPixels || height < MinimumSelectionPixels)
        {
            ToolStatusText.Text = T("请输入不小于 8 的宽和高");
            ToolStatus.Visibility = Visibility.Visible;
            return;
        }

        SetSelection(SelectionSizePolicy.ResizeAroundCenter(_selection, width, height, _pixelBounds));
        _isSnapProposal = false;
        UpdateVisuals();
    }

    private void OnPenWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_editLayer is not null)
        {
            _editLayer.PenWidth = (float)e.NewValue;
        }
    }

    private void OnMosaicBrushChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_editLayer is not null)
        {
            _editLayer.MosaicBrushSize = Math.Max(1, (int)Math.Round(e.NewValue));
        }
        if (MosaicBrushValue is not null) MosaicBrushValue.Text = Math.Round(e.NewValue).ToString();
    }

    private void OnMosaicBlockChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_editLayer is not null)
        {
            _editLayer.MosaicBlockSize = Math.Max(1, (int)Math.Round(e.NewValue));
        }
        if (MosaicBlockValue is not null) MosaicBlockValue.Text = Math.Round(e.NewValue).ToString();
    }

    private bool HasMaterialDrag(PixelPoint point) =>
        WindowSnapService.HasMaterialDrag(_dragStart, point, MinimumSelectionPixels);

    private void ShowEscapeHint()
    {
        EscapeHint.Visibility = Visibility.Visible;
        _escapeHintTimer.Stop();
        _escapeHintTimer.Start();
    }

    private void OnEscapeHintTimerTick(object? sender, EventArgs e) => ResetDoubleEscape();

    private void ResetDoubleEscape()
    {
        _doubleEscapePolicy.Reset();
        _escapeHintTimer.Stop();
        EscapeHint.Visibility = Visibility.Collapsed;
    }

    private void UpdateVisuals()
    {
        RefreshEditPreviewForCurrentSelection();
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        if (TextExtractionPanel.Visibility == Visibility.Visible)
        {
            PositionTextExtractionPanel();
        }

        SnapHint.Visibility = Visibility.Collapsed;
        if (_selection.IsEmpty)
        {
            SetElement(DimLeft, 0, 0, ActualWidth, ActualHeight);
            SelectionBorder.Visibility = Visibility.Collapsed;
            Toolbar.Visibility = Visibility.Collapsed;
            EditPreview.Visibility = Visibility.Collapsed;
            ToolProperties.Visibility = Visibility.Collapsed;
            ToolStatus.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        var rect = ToDip(_selection);
        SetElement(DimLeft, 0, 0, rect.X, ActualHeight);
        SetElement(DimTop, rect.X, 0, rect.Width, rect.Y);
        SetElement(DimRight, rect.Right, 0, Math.Max(0, ActualWidth - rect.Right), ActualHeight);
        SetElement(DimBottom, rect.X, rect.Bottom, rect.Width, Math.Max(0, ActualHeight - rect.Bottom));
        SetElement(SelectionBorder, rect.X, rect.Y, rect.Width, rect.Height);
        SelectionBorder.Visibility = Visibility.Visible;
        if (_editLayer is not null)
        {
            SetElement(EditPreview, rect.X, rect.Y, rect.Width, rect.Height);
        }

        if (_isSnapProposal && _snapInteraction.IsTracking && _snapDetectionMode == SnapDetectionMode.ElementFirst)
        {
            Toolbar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            ShowSnapHint(rect);
            return;
        }
        PositionHandles(rect);
        SetHandlesVisibility(_moveToolActive ? Visibility.Collapsed : Visibility.Visible);

        if (_selection.Width >= MinimumSelectionPixels && _selection.Height >= MinimumSelectionPixels)
        {
            SizeLabel.Text = $"{Math.Round(_selection.Width)} × {Math.Round(_selection.Height)} px";
            Toolbar.Visibility = Visibility.Visible;
            Toolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            var toolbarSize = Toolbar.DesiredSize;
            var toolbarPoint = SelectionMath.PlaceToolbar(
                _selection,
                toolbarSize.Width * PixelScaleX,
                toolbarSize.Height * PixelScaleY,
                _pixelBounds,
                8 * PixelScaleY,
                GetToolbarObstacles());
            var toolbarDip = ToDip(toolbarPoint);
            Canvas.SetLeft(Toolbar, toolbarDip.X);
            Canvas.SetTop(Toolbar, toolbarDip.Y);
            PositionToolProperties(toolbarDip, toolbarSize);
            PositionToolFeedback(toolbarDip, toolbarSize);
        }
        else
        {
            Toolbar.Visibility = Visibility.Collapsed;
        }
    }

    private void PositionHandles(Rect rect)
    {
        var points = new[]
        {
            new System.Windows.Point(rect.Left, rect.Top),
            new System.Windows.Point(rect.Left + rect.Width / 2, rect.Top),
            new System.Windows.Point(rect.Right, rect.Top),
            new System.Windows.Point(rect.Right, rect.Top + rect.Height / 2),
            new System.Windows.Point(rect.Right, rect.Bottom),
            new System.Windows.Point(rect.Left + rect.Width / 2, rect.Bottom),
            new System.Windows.Point(rect.Left, rect.Bottom),
            new System.Windows.Point(rect.Left, rect.Top + rect.Height / 2),
        };

        for (var index = 0; index < _handles.Length; index++)
        {
            Canvas.SetLeft(_handles[index], points[index].X - _handles[index].Width / 2);
            Canvas.SetTop(_handles[index], points[index].Y - _handles[index].Height / 2);
        }
    }

    private void PositionToolProperties(System.Windows.Point toolbarPoint, System.Windows.Size toolbarSize)
    {
        if (ToolProperties.Visibility != Visibility.Visible)
        {
            return;
        }

        ToolProperties.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var top = Math.Min(ActualHeight - ToolProperties.DesiredSize.Height, toolbarPoint.Y + toolbarSize.Height + 6);
        Canvas.SetLeft(ToolProperties, toolbarPoint.X);
        Canvas.SetTop(ToolProperties, Math.Max(0, top));
    }

    private void PositionToolFeedbackForCurrentToolbar()
    {
        if (Toolbar.Visibility != Visibility.Visible) return;
        var left = Canvas.GetLeft(Toolbar);
        var top = Canvas.GetTop(Toolbar);
        if (double.IsNaN(left) || double.IsNaN(top)) return;
        Toolbar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        PositionToolFeedback(new System.Windows.Point(left, top), Toolbar.DesiredSize);
    }

    private void PositionToolFeedback(System.Windows.Point toolbarPoint, System.Windows.Size toolbarSize)
    {
        ToolFeedbackPanel.MaxWidth = Math.Max(1, ActualWidth - 36);
        ToolStatusText.MaxWidth = Math.Max(1, Math.Min(520, ToolFeedbackPanel.MaxWidth - 26));
        ToolFeedbackPanel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (ToolFeedbackPanel.DesiredSize.Width <= 0 || ToolFeedbackPanel.DesiredSize.Height <= 0) return;
        var anchor = CreateToolFeedbackAnchor(toolbarPoint, toolbarSize);
        var placement = FloatingOverlayLayout.PlaceAdjacent(
            anchor,
            ToolFeedbackPanel.DesiredSize.Width,
            ToolFeedbackPanel.DesiredSize.Height,
            ActualWidth,
            ActualHeight,
            6,
            _translationDisplayState?.Mode == TranslationDisplayMode.Translated
                ? new[] { new PixelRect(
                    _selection.X / PixelScaleX,
                    _selection.Y / PixelScaleY,
                    _selection.Width / PixelScaleX,
                    _selection.Height / PixelScaleY) }
                : null);
        Canvas.SetLeft(ToolFeedbackPanel, placement.Left);
        Canvas.SetTop(ToolFeedbackPanel, placement.Top);
    }

    private PixelRect CreateToolFeedbackAnchor(System.Windows.Point toolbarPoint, System.Windows.Size toolbarSize)
    {
        var left = toolbarPoint.X;
        var top = toolbarPoint.Y;
        var right = toolbarPoint.X + toolbarSize.Width;
        var bottom = toolbarPoint.Y + toolbarSize.Height;
        if (ToolProperties.Visibility == Visibility.Visible)
        {
            ToolProperties.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            var propertiesLeft = Canvas.GetLeft(ToolProperties);
            var propertiesTop = Canvas.GetTop(ToolProperties);
            if (!double.IsNaN(propertiesLeft) && !double.IsNaN(propertiesTop))
            {
                left = Math.Min(left, propertiesLeft);
                top = Math.Min(top, propertiesTop);
                right = Math.Max(right, propertiesLeft + ToolProperties.DesiredSize.Width);
                bottom = Math.Max(bottom, propertiesTop + ToolProperties.DesiredSize.Height);
            }
        }
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private IReadOnlyList<PixelRect> GetToolbarObstacles()
    {
        var obstacles = new List<PixelRect>();
        if (TextExtractionPanel.Visibility == Visibility.Visible)
        {
            var margin = TextExtractionPanel.Margin;
            var width = Math.Max(TextExtractionPanel.ActualWidth, TextExtractionPanel.Width);
            var height = Math.Max(TextExtractionPanel.ActualHeight, TextExtractionPanel.Height);
            obstacles.Add(new PixelRect(
                margin.Left * PixelScaleX,
                margin.Top * PixelScaleY,
                width * PixelScaleX,
                height * PixelScaleY));
        }

        if (ToolProperties.Visibility == Visibility.Visible)
        {
            var left = Canvas.GetLeft(ToolProperties);
            var top = Canvas.GetTop(ToolProperties);
            if (!double.IsNaN(left) && !double.IsNaN(top))
            {
                obstacles.Add(new PixelRect(
                    left * PixelScaleX,
                    top * PixelScaleY,
                    ToolProperties.ActualWidth * PixelScaleX,
                    ToolProperties.ActualHeight * PixelScaleY));
            }
        }

        return obstacles;
    }

    private void PositionTextExtractionPanel()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var selectionDip = ToDip(_selection);
        var contentDesiredWidth = MeasureUnwrappedExtractionTextWidth();
        var initial = ExtractionPanelLayoutPolicy.Calculate(
            ActualWidth,
            ActualHeight,
            new PixelRect(selectionDip.X, selectionDip.Y, selectionDip.Width, selectionDip.Height),
            ExtractionPanelLayoutPolicy.MinimumTextHeight,
            contentDesiredWidth);
        TextExtractionPanel.Width = initial.Width;
        var textWidth = Math.Max(
            1,
            initial.Width
            - ExtractionPanelLayoutPolicy.TextBoxHorizontalMargin
            - ExtractedTextBox.Padding.Left
            - ExtractedTextBox.Padding.Right
            - ExtractedTextBox.BorderThickness.Left
            - ExtractedTextBox.BorderThickness.Right);
        var measured = ExtractionTextMeasurement.Measure(
            ExtractedTextBox.Text,
            ExtractedTextBox.FontSize,
            textWidth,
            VisualTreeHelper.GetDpi(this).PixelsPerDip,
            ExtractedTextBox.FontFamily.Source);
        var contentDesiredHeight = Math.Max(
            ExtractionPanelLayoutPolicy.MinimumTextHeight,
            measured.Height
            + ExtractedTextBox.Padding.Top
            + ExtractedTextBox.Padding.Bottom
            + ExtractedTextBox.BorderThickness.Top
            + ExtractedTextBox.BorderThickness.Bottom);
        var layout = ExtractionPanelLayoutPolicy.Calculate(
            ActualWidth,
            ActualHeight,
            new PixelRect(selectionDip.X, selectionDip.Y, selectionDip.Width, selectionDip.Height),
            contentDesiredHeight,
            contentDesiredWidth);
        TextExtractionPanel.Width = layout.Width;
        TextExtractionPanel.Height = layout.Height;
        TextExtractionPanel.Margin = new Thickness(layout.X, layout.Y, 0, 0);
    }

    private double MeasureUnwrappedExtractionTextWidth()
    {
        var measured = ExtractionTextMeasurement.Measure(
            ExtractedTextBox.Text,
            ExtractedTextBox.FontSize,
            100_000,
            VisualTreeHelper.GetDpi(this).PixelsPerDip,
            ExtractedTextBox.FontFamily.Source);
        return Math.Max(
            1,
            measured.Width
            + ExtractedTextBox.Padding.Left
            + ExtractedTextBox.Padding.Right
            + ExtractedTextBox.BorderThickness.Left
            + ExtractedTextBox.BorderThickness.Right);
    }

    private void UpdateEditPreview()
    {
        UpdateActiveAnnotationPreview();
        var activeMosaic = _activeEditTool == EditTool.Mosaic && _activeEditPoints is { Count: > 0 }
            ? new MosaicStroke(_activeEditPoints, EnsureEditLayer().MosaicBrushSize, EnsureEditLayer().MosaicBlockSize)
            : null;
        if (_editLayer is null || (!_editLayer.HasEdits && activeMosaic is null))
        {
            EditPreview.Visibility = Visibility.Collapsed;
            return;
        }

        var composited = _editPreviewCache.GetOverlay(_frame.Bitmap, _editLayer, activeMosaic);
        EditPreview.Source = BitmapSourceFactory.Create(composited);
        EditPreview.Visibility = Visibility.Visible;
    }

    private void UpdateMosaicBrushCursor(PixelPoint point)
    {
        if (_activeEditTool != EditTool.Mosaic || _selection.IsEmpty || !Contains(_selection, point))
        {
            MosaicBrushCursor.Visibility = Visibility.Collapsed;
            return;
        }
        var diameter = EnsureEditLayer().MosaicBrushSize;
        MosaicBrushCursor.Width = diameter / PixelScaleX;
        MosaicBrushCursor.Height = diameter / PixelScaleY;
        var dip = ToDip(point);
        Canvas.SetLeft(MosaicBrushCursor, dip.X - MosaicBrushCursor.Width / 2);
        Canvas.SetTop(MosaicBrushCursor, dip.Y - MosaicBrushCursor.Height / 2);
        MosaicBrushCursor.Visibility = Visibility.Visible;
    }

    private void RefreshEditPreviewForCurrentSelection()
    {
        if (_editLayer is null || _selection.IsEmpty)
        {
            return;
        }

        if (_editLayer.Selection != _selection)
        {
            _editLayer.UpdateSelection(_selection);
            UpdateEditPreview();
        }
    }

    private void SetHandlesVisibility(Visibility visibility)
    {
        foreach (var handle in _handles)
        {
            handle.Visibility = visibility;
        }
    }

    private PixelPoint ToPixel(System.Windows.Point point) => new(
        Math.Clamp(point.X * PixelScaleX, 0, _frame.Bitmap.Width),
        Math.Clamp(point.Y * PixelScaleY, 0, _frame.Bitmap.Height));

    private void SetSelection(PixelRect selection)
    {
        if (_selection == selection) return;
        InvalidateInputResults();
        _selection = selection;
    }

    private void InvalidateInputResults()
    {
        _captureInputRevision++;
        _translationSequencer.CancelPending();
        _translationCheckpoint = null;
        _translationCanRetry = false;
        _translationCanUseLocalFallback = false;
        SetTranslationPending(false);
        _translationDisplayState = null;
        TranslationLayer.Children.Clear();
        TranslationLayer.Visibility = Visibility.Collapsed;
        TranslationToggle.Visibility = Visibility.Collapsed;
        TranslationReadingButton.Visibility = Visibility.Collapsed;
        _translationReadingFallback = null;
        _readingTranslation = false;
        TextExtractionPanel.Visibility = Visibility.Collapsed;
        ExtractedTextBox.Clear();
        HideTranslationStatus();
    }

    private Bitmap CreateRecognitionCapture(PixelRect captureBounds) => _editLayer is { } layer
        ? EditRenderer.CompositeCapture(_frame.Bitmap, layer, captureBounds)
        : _frame.Bitmap.Clone(ToCropRectangle(captureBounds, _frame.Bitmap.Width, _frame.Bitmap.Height),
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);

    private static System.Windows.Controls.TextBox? FindInputTextBox(DependencyObject? source)
    {
        for (var current = source; current is not null;)
        {
            if (current is System.Windows.Controls.TextBox textBox) return textBox;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private Rect ToDip(PixelRect rect) => new(
        rect.X / PixelScaleX,
        rect.Y / PixelScaleY,
        rect.Width / PixelScaleX,
        rect.Height / PixelScaleY);

    private System.Windows.Point ToDip(PixelPoint point) => new(point.X / PixelScaleX, point.Y / PixelScaleY);

    private double PixelScaleX => _frame.Bitmap.Width / Math.Max(1, ActualWidth);

    private double PixelScaleY => _frame.Bitmap.Height / Math.Max(1, ActualHeight);

    private PixelPoint Clamp(PixelPoint point) => new(
        Math.Clamp(point.X, _pixelBounds.Left, _pixelBounds.Right),
        Math.Clamp(point.Y, _pixelBounds.Top, _pixelBounds.Bottom));

    private PixelRect ClampSelection(PixelRect selection)
    {
        var left = Math.Clamp(selection.Left, _pixelBounds.Left, _pixelBounds.Right);
        var top = Math.Clamp(selection.Top, _pixelBounds.Top, _pixelBounds.Bottom);
        var right = Math.Clamp(selection.Right, left, _pixelBounds.Right);
        var bottom = Math.Clamp(selection.Bottom, top, _pixelBounds.Bottom);
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private static bool Contains(PixelRect rect, PixelPoint point) =>
        point.X >= rect.Left && point.X <= rect.Right && point.Y >= rect.Top && point.Y <= rect.Bottom;

    private static bool TryGetHandle(DependencyObject? source, out ResizeHandle handle)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Tag: string tag }
                && Enum.TryParse(tag, out handle))
            {
                return true;
            }
        }

        handle = ResizeHandle.None;
        return false;
    }

    private bool IsControlSource(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, Toolbar)
                || ReferenceEquals(current, ToolProperties)
                || ReferenceEquals(current, TextExtractionPanel)
                || ReferenceEquals(current, ToolFeedbackPanel))
            {
                return true;
            }
            if (ReferenceEquals(current, AnnotationTextEditor)) return true;
        }

        return false;
    }

    private static void SetElement(FrameworkElement element, double x, double y, double width, double height)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        element.Width = Math.Max(0, width);
        element.Height = Math.Max(0, height);
    }

    private static DrawingRectangle ToCropRectangle(PixelRect rect, int imageWidth, int imageHeight)
    {
        var left = Math.Clamp((int)Math.Floor(rect.Left), 0, imageWidth - 1);
        var top = Math.Clamp((int)Math.Floor(rect.Top), 0, imageHeight - 1);
        var right = Math.Clamp((int)Math.Ceiling(rect.Right), left + 1, imageWidth);
        var bottom = Math.Clamp((int)Math.Ceiling(rect.Bottom), top + 1, imageHeight);
        return DrawingRectangle.FromLTRB(left, top, right, bottom);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    private enum InteractionMode
    {
        None,
        Draw,
        Move,
        Resize,
        Edit,
        PendingRedraw,
        PendingSnapDecision,
    }

    private sealed class WpfClipboardTextSink : IColorClipboardTextSink
    {
        public void SetText(string text) => System.Windows.Clipboard.SetText(text);

        public void SetColorText(string text)
        {
            var data = new System.Windows.DataObject();
            data.SetData(System.Windows.DataFormats.UnicodeText, text);
            data.SetData("ClipRay.ColorPicker.v1", "1");
            System.Windows.Clipboard.SetDataObject(data, copy: true);
        }
    }
}

public sealed record OverlayTranslationRequest(long Version, PixelRect Selection, CancellationToken Token = default);

public sealed class OverlayTranslationSequencer
{
    private readonly UiOperationOwner _operations = new();

    public OverlayTranslationRequest Begin(PixelRect selection, CancellationToken cancellationToken = default)
    {
        var operation = _operations.Begin(cancellationToken);
        return new OverlayTranslationRequest(operation.Version, selection, operation.Token);
    }

    public bool IsLatest(long version) => _operations.IsCurrent(version);

    public void CancelPending()
    {
        _operations.CancelPending();
    }

    public void Close()
    {
        _operations.Close();
    }

    public static PixelRect MapToScreen(PixelRect selection, PixelRect relative) =>
        new(selection.X + relative.X, selection.Y + relative.Y, relative.Width, relative.Height);
}

public sealed class TranslationCapture : EventArgs, IDisposable
{
    public TranslationCapture(
        long version,
        Bitmap bitmap,
        PixelRect selection,
        PixelRect? captureBounds = null,
        TranslationRouteKind route = TranslationRouteKind.LocalLmt,
        CancellationToken token = default,
        OverlayTranslationCheckpoint? checkpoint = null)
    {
        Version = version;
        Bitmap = bitmap;
        Selection = selection;
        CaptureBounds = captureBounds ?? selection;
        Route = route;
        Token = token;
        Checkpoint = checkpoint;
    }

    public long Version { get; }
    public Bitmap Bitmap { get; }
    public PixelRect Selection { get; }
    public PixelRect CaptureBounds { get; }
    public TranslationRouteKind Route { get; }
    public CancellationToken Token { get; }
    public OverlayTranslationCheckpoint? Checkpoint { get; }
    public void Dispose() => Bitmap.Dispose();
}

public static class TranslationCaptureDispatcher
{
    public static void Dispatch(EventHandler<TranslationCapture>? handler, object sender, TranslationCapture capture)
    {
        if (handler is null)
        {
            capture.Dispose();
            return;
        }

        try
        {
            handler(sender, capture);
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }
}
