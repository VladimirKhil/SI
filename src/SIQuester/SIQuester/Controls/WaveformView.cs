using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SIQuester;

/// <summary>
/// Draws a sound waveform with the selected fragment and the play position.
/// Drag with the mouse to select a fragment, drag its edge to move it, double-click to select everything.
/// </summary>
public sealed class WaveformView : FrameworkElement
{
    private const double EdgeGrip = 6;

    private float[] _peaks = Array.Empty<float>();
    private double _duration;
    private double _selectionStart;
    private double _selectionEnd;
    private double _playhead = double.NaN;

    private enum DragMode { None, Start, End }

    private DragMode _drag = DragMode.None;
    private double _anchor;

    /// <summary>
    /// Raised when the user changes the selection with the mouse.
    /// </summary>
    public event Action? SelectionChanged;

    public double SelectionStart => _selectionStart;

    public double SelectionEnd => _selectionEnd;

    public WaveformView()
    {
        Cursor = Cursors.IBeam;
        Focusable = false;
    }

    public void SetWaveform(float[] peaks, double durationSeconds)
    {
        _peaks = peaks;
        _duration = durationSeconds;
        _selectionStart = 0;
        _selectionEnd = durationSeconds;
        InvalidateVisual();
    }

    public void SetSelection(double start, double end)
    {
        _selectionStart = Math.Clamp(Math.Min(start, end), 0, _duration);
        _selectionEnd = Math.Clamp(Math.Max(start, end), 0, _duration);
        InvalidateVisual();
    }

    /// <summary>
    /// Play position in seconds (NaN — hidden).
    /// </summary>
    public double Playhead
    {
        get => _playhead;
        set
        {
            _playhead = value;
            InvalidateVisual();
        }
    }

    private double ToX(double seconds) => _duration <= 0 ? 0 : seconds / _duration * ActualWidth;

    private double ToSeconds(double x) => ActualWidth <= 0 ? 0 : Math.Clamp(x / ActualWidth, 0, 1) * _duration;

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;

        var background = Brushes.WhiteSmoke;
        var wave = Brushes.SteelBlue;
        var muted = Brushes.Gray;
        var soft = Brushes.LightSteelBlue;

        dc.DrawRectangle(background, null, new Rect(0, 0, width, height));

        if (_duration <= 0 || _peaks.Length == 0 || width <= 0)
        {
            return;
        }

        var x1 = ToX(_selectionStart);
        var x2 = ToX(_selectionEnd);
        dc.DrawRectangle(soft, null, new Rect(x1, 0, Math.Max(1, x2 - x1), height));

        var middle = height / 2;
        var columns = (int)Math.Max(1, width);

        var selected = new StreamGeometry();
        var outside = new StreamGeometry();

        using (var selectedContext = selected.Open())
        using (var outsideContext = outside.Open())
        {
            for (var x = 0; x < columns; x++)
            {
                var from = (int)((long)_peaks.Length * x / columns);
                var to = Math.Max(from + 1, (int)((long)_peaks.Length * (x + 1) / columns));
                var peak = 0f;

                for (var i = from; i < Math.Min(to, _peaks.Length); i++)
                {
                    peak = Math.Max(peak, _peaks[i]);
                }

                var h = Math.Max(0.5, Math.Min(1.0, peak) * (middle - 2));
                var context = x + 0.5 >= x1 && x + 0.5 <= x2 ? selectedContext : outsideContext;

                context.BeginFigure(new Point(x + 0.5, middle - h), false, false);
                context.LineTo(new Point(x + 0.5, middle + h), true, false);
            }
        }

        selected.Freeze();
        outside.Freeze();

        dc.DrawGeometry(null, new Pen(muted, 1), outside);
        dc.DrawGeometry(null, new Pen(wave, 1), selected);

        var edgePen = new Pen(wave, 2);
        dc.DrawLine(edgePen, new Point(x1, 0), new Point(x1, height));
        dc.DrawLine(edgePen, new Point(x2, 0), new Point(x2, height));

        if (!double.IsNaN(_playhead))
        {
            var px = ToX(_playhead);
            dc.DrawLine(new Pen(Brushes.OrangeRed, 1.5), new Point(px, 0), new Point(px, height));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (_duration <= 0)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            SetSelection(0, _duration);
            SelectionChanged?.Invoke();
            e.Handled = true;
            return;
        }

        var x = e.GetPosition(this).X;

        if (Math.Abs(x - ToX(_selectionStart)) <= EdgeGrip)
        {
            _drag = DragMode.Start;
        }
        else if (Math.Abs(x - ToX(_selectionEnd)) <= EdgeGrip)
        {
            _drag = DragMode.End;
        }
        else
        {
            // A new selection from the click point
            _anchor = ToSeconds(x);
            _drag = DragMode.End;
            _selectionStart = _selectionEnd = _anchor;
        }

        if (_drag == DragMode.Start)
        {
            _anchor = _selectionEnd;
        }
        else if (_drag == DragMode.End && _anchor != _selectionStart)
        {
            _anchor = _selectionStart;
        }

        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        var x = e.GetPosition(this).X;

        if (_drag == DragMode.None)
        {
            var nearEdge = Math.Abs(x - ToX(_selectionStart)) <= EdgeGrip || Math.Abs(x - ToX(_selectionEnd)) <= EdgeGrip;
            Cursor = nearEdge ? Cursors.SizeWE : Cursors.IBeam;
            return;
        }

        var t = ToSeconds(x);
        SetSelection(_anchor, t);
        SelectionChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_drag == DragMode.None)
        {
            return;
        }

        _drag = DragMode.None;
        ReleaseMouseCapture();

        // A plain click without dragging selects from the click point to the end
        if (_selectionEnd - _selectionStart < _duration / 1000)
        {
            SetSelection(_selectionStart, _duration);
        }

        SelectionChanged?.Invoke();
    }
}
