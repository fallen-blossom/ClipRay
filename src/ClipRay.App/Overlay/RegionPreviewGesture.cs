using System.Drawing;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Overlay;

internal readonly record struct RegionHandoff(PixelRect? Locked, PixelRect? Proposed, Point Pointer,
    bool Control, int WheelSteps, bool Confirm, DateTimeOffset? FirstEscape);

/// <summary>Input received before the full editor is ready. All positions are local physical pixels.</summary>
internal sealed class RegionPreviewGesture(Size size)
{
    // Only the picker mutates the gesture. The UI thread takes a consistent
    // snapshot at the instant it can actually bring the editor to the front.
    private readonly object _gate = new();
    private bool _transferred;
    private Point _start;
    private PixelRect? _onPress;
    private bool _drawing;
    private bool _confirmOnRelease;
    private int _wheelDelta;
    internal Point Pointer { get; private set; }
    internal bool Control { get; private set; }
    internal bool Pressed { get; private set; }
    internal PixelRect? Locked { get; private set; }
    internal PixelRect? Proposal { get; private set; }
    internal PixelRect? Visible => Locked ?? Proposal;
    internal int WheelSteps { get; private set; }
    internal bool Confirm { get; private set; }
    internal DateTimeOffset? FirstEscape { get; private set; }

    internal void Hover(Point point, bool control, PixelRect? proposal)
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (Locked.HasValue || Pressed) return;
            Pointer = point;
            if (control != Control || Proposal is { } old && !WindowSnapService.Contains(old, point))
            {
                WheelSteps = 0;
                _wheelDelta = 0;
            }
            Control = control;
            Proposal = proposal;
        }
    }

    internal void Cycle(int delta)
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (Pressed || Locked.HasValue) return;
            _wheelDelta -= delta;
            WheelSteps += _wheelDelta / System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
            _wheelDelta %= System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
        }
    }

    internal void Press(Point point)
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (Pressed || Confirm) return;
            FirstEscape = null;
            _start = Pointer = point;
            _drawing = false;
            _onPress = Visible is { } box && WindowSnapService.Contains(box, point) ? box : null;
            Pressed = true;
        }
    }

    internal void Move(Point point)
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (!Pressed) return;
            Pointer = new(Math.Clamp(point.X, 0, size.Width), Math.Clamp(point.Y, 0, size.Height));
            var start = new PixelPoint(_start.X, _start.Y);
            var end = new PixelPoint(Pointer.X, Pointer.Y);
            _drawing |= WindowSnapService.HasMaterialDrag(start, end, WindowSnapService.MinimumExtent);
            if (_drawing) Locked = SelectionMath.FromPoints(start, end);
        }
    }

    internal void Release(Point point)
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (!Pressed) return;
            Move(point);
            Pressed = false;
            if (!_drawing) Locked = _onPress;
            Proposal = null;
            if (_confirmOnRelease)
            {
                _confirmOnRelease = false;
                Accept();
            }
        }
    }

    internal void Accept()
    {
        lock (_gate)
        {
            if (_transferred) return;
            if (Pressed) { _confirmOnRelease = true; return; }
            if (Visible is not { Width: >= WindowSnapService.MinimumExtent, Height: >= WindowSnapService.MinimumExtent } box)
                return;
            Locked = box;
            Confirm = true;
        }
    }

    internal bool Escape(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_transferred) return false;
            if (FirstEscape is { } prior && now - prior < DoubleEscapePolicy.Window) return true;
            FirstEscape = now;
            return false;
        }
    }

    internal bool Transferred => Volatile.Read(ref _transferred);

    internal RegionHandoff Peek()
    {
        lock (_gate) return Snapshot();
    }

    private RegionHandoff Snapshot() => new(Locked, Proposal, Pointer, Control, WheelSteps, Confirm, FirstEscape);

    internal bool TryTransfer(out RegionHandoff input)
    {
        lock (_gate)
        {
            input = default;
            if (Pressed || _transferred) return false;
            Volatile.Write(ref _transferred, true);
            input = Snapshot();
            return true;
        }
    }
}
