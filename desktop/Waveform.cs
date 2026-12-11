using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace LyricsStudio;

internal sealed record TimelineCue(string Id, int Start, int End, bool Display, bool Confirmed);

internal sealed class Waveform : Grid
{
    private readonly Canvas plot = new();
    private readonly Canvas timeline = new() { IsHitTestVisible = false };
    private readonly Canvas candidateLayer = new() { IsHitTestVisible = false };
    private readonly Canvas repeatLayer = new() { IsHitTestVisible = false };
    private readonly Canvas overlay = new();
    private readonly SolidColorBrush ink = new();
    private readonly SolidColorBrush mark = new();
    private readonly SolidColorBrush ticks = new();
    private readonly SolidColorBrush trackFill = new();
    private readonly SolidColorBrush subtitle = new();
    private readonly SolidColorBrush conflict = new();
    private readonly SolidColorBrush candidateInk = new();
    private const double RulerHeight = 21;
    private const double LaneHeight = 12;
    private const double AudioTop = RulerHeight + 2 * LaneHeight + 3;
    private Peaks? peaks;
    private int duration;
    private double left;
    private double width;
    private double? pointer;
    private (int Start, int End)? range;
    private (int Start, int End)? candidate;
    private AudioSpan? repeatRange;
    private int? firstAnchor, lastAnchor;
    private bool pickingAnchor;
    private AudioSpan[] exclusions = [];
    private TimelineCue[] cues = [];
    private TimelineCue? edit;
    private string? activeId;
    private int position;
    public event Action<int>? Seek;
    public event Action<int, int>? SelectRange;
    public event Action<string>? SelectCue;
    public event Action? ViewChanged;
    public int VisibleStart => (int)left;
    public int VisibleEnd => Math.Min(duration, (int)(left + width));

    public Waveform()
    {
        Background = trackFill;
        Height = 110;
        Children.Add(plot);
        Children.Add(timeline);
        Children.Add(candidateLayer);
        Children.Add(repeatLayer);
        Children.Add(overlay);
        SizeChanged += (_, _) => Draw();
        PointerPressed += (_, e) =>
        {
            if (duration == 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            pointer = e.GetCurrentPoint(this).Position.X;
            CapturePointer(e.Pointer);
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (pointer is not double x) return;
            DrawOverlay((At(x), At(e.GetCurrentPoint(this).Position.X)));
        };
        PointerReleased += (_, e) =>
        {
            if (pointer is not double x) return;
            pointer = null;
            ReleasePointerCapture(e.Pointer);
            var point = e.GetCurrentPoint(this).Position;
            var end = point.X;
            if (Math.Abs(x - end) >= 5) SelectRange?.Invoke(At(Math.Min(x, end)), At(Math.Max(x, end)));
            else if (!pickingAnchor && point.Y >= RulerHeight && point.Y < RulerHeight + LaneHeight &&
                     VisibleCues().Where(c => !c.Display &&
                         c.Start <= At(end) && At(end) < c.End).OrderByDescending(c => c.Id == activeId).FirstOrDefault() is { } cue)
                SelectCue?.Invoke(cue.Id);
            else Seek?.Invoke(At(end));
            DrawOverlay();
            e.Handled = true;
        };
        PointerCaptureLost += (_, _) => { pointer = null; DrawOverlay(); };
        PointerWheelChanged += (_, e) =>
        {
            var point = e.GetCurrentPoint(this);
            if (e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
                Pan(-Math.Sign(point.Properties.MouseWheelDelta));
            else
                Zoom(point.Properties.MouseWheelDelta > 0 ? .75 : 1.34, At(point.Position.X));
            e.Handled = true;
        };
    }

    public void SetPalette(Windows.UI.Color background, Windows.UI.Color peaks,
        Windows.UI.Color labels, Windows.UI.Color playhead, Windows.UI.Color display, Windows.UI.Color overlap, Windows.UI.Color preview)
    {
        trackFill.Color = background;
        ink.Color = peaks;
        ticks.Color = labels;
        mark.Color = playhead;
        subtitle.Color = display;
        conflict.Color = overlap;
        candidateInk.Color = preview;
    }

    public void SetAudio(int durationMs, Peaks? data)
    {
        var changed = duration != durationMs;
        if (changed)
        {
            duration = durationMs;
            width = duration;
            left = 0;
        }
        peaks = data;
        Draw();
        if (changed) ViewChanged?.Invoke();
    }

    public void ShowAll() => SetView(0, duration);
    public void Pan(int direction) => SetView(left + width * direction * .55, width);
    public void Zoom(double factor, int at)
    {
        if (duration <= 0) return;
        var newWidth = Math.Clamp(width * factor, Math.Min(duration, 350), duration);
        SetView(at - (at - left) * newWidth / width, newWidth);
    }

    public void Reveal(int start, int end)
    {
        if (duration <= 0) return;
        var padding = Math.Max(600, (end - start) * .4);
        SetView(start - padding, end - start + 2 * padding);
    }

    public void EnsureVisible(int start, int end)
    {
        if (start >= left && end <= left + width) return;
        if (end - start > width) Reveal(start, end);
        else SetView((start + (double)end - width) / 2, width);
    }

    private void SetView(double start, double span)
    {
        if (duration <= 0) return;
        width = Math.Clamp(span, Math.Min(duration, 350), duration);
        left = Math.Clamp(start, 0, duration - width);
        Draw();
        ViewChanged?.Invoke();
    }

    public void Position(int ms)
    {
        if (position == ms) return;
        position = ms;
        if (pointer is null) DrawOverlay();
    }

    public void Range((int, int)? value)
    {
        range = value;
        DrawOverlay();
    }

    public void PreviewCandidate((int Start, int End)? value, bool focus = false)
    {
        candidate = value;
        if (focus && value is { } span)
        {
            if (width > Math.Max(3000, (span.End - span.Start) * 5)) Reveal(span.Start, span.End);
            else EnsureVisible(span.Start, span.End);
        }
        DrawCandidate();
    }

    public void RepeatMarkers(AudioSpan? range, int? first, int? last, bool picking)
    {
        repeatRange = range;
        firstAnchor = first;
        lastAnchor = last;
        pickingAnchor = picking;
        DrawRepeatMarkers();
    }

    private double X(double ms) => (ms - left) / Math.Max(1, width) * ActualWidth;
    private int At(double x) => (int)Math.Clamp(left + Math.Clamp(x / Math.Max(1, ActualWidth), 0, 1) * width, 0, duration);

    private void Draw()
    {
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, ActualWidth, ActualHeight) };
        DrawCandidate();
        DrawRepeatMarkers();
        plot.Children.Clear();
        var pixels = (int)ActualWidth;
        if (duration <= 0 || pixels <= 0) { DrawTimeline(); DrawOverlay(); return; }
        var unit = new[] { 100, 250, 500, 1000, 2000, 5000, 10000, 30000, 60000, 120000, 300000, 900000 }
            .FirstOrDefault(ms => ms >= width / Math.Max(1, pixels / 85), 1800000);
        for (double ms = Math.Ceiling(left / unit) * unit; ms < left + width; ms += unit)
        {
            var label = new TextBlock { Text = TimeSpan.FromMilliseconds(ms).ToString(unit < 1000 ? @"mm\:ss\.f" : @"mm\:ss"),
                Foreground = ticks, FontSize = 11 };
            Canvas.SetLeft(label, X(ms) + 3);
            Canvas.SetTop(label, 3);
            plot.Children.Add(label);
        }
        if (peaks is { Mins.Length: > 0 } data)
        {
            var count = Math.Min(data.Mins.Length, data.Maxs.Length);
            if (count > 0)
            {
                var geometry = new PathGeometry();
                var center = (ActualHeight + AudioTop) / 2;
                var scale = Math.Max(0, center - AudioTop - 1);
                for (int x = 0; x < pixels; x += 2)
                {
                    int first = Math.Clamp((int)((left + width * x / pixels) * count / duration), 0, count - 1);
                    int last = Math.Clamp((int)((left + width * (x + 2) / pixels) * count / duration), first, count - 1);
                    float min = 0, max = 0;
                    for (int i = first; i <= last; i++) { min = Math.Min(min, data.Mins[i]); max = Math.Max(max, data.Maxs[i]); }
                    var figure = new PathFigure { StartPoint = new Point(x, center - max * scale), IsFilled = false };
                    figure.Segments.Add(new LineSegment { Point = new Point(x, center - min * scale + 1) });
                    geometry.Figures.Add(figure);
                }
                plot.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Stroke = ink, StrokeThickness = 1.2, Opacity = .75 });
            }
        }
        DrawTimeline();
        DrawOverlay();
    }

    public void SetTimeline(AudioSpan[] ranges, TimelineCue[] intervals)
    {
        exclusions = ranges;
        cues = intervals;
        DrawTimeline();
    }

    public void Highlight(string? id, TimelineCue? draft = null)
    {
        activeId = id;
        edit = draft;
        DrawTimeline();
    }

    private IEnumerable<TimelineCue> VisibleCues() =>
        cues.Where(c => edit is null || c.Id != edit.Id || c.Display != edit.Display)
            .Concat(edit is null ? [] : new[] { edit })
            .Where(c => c.Start < left + width && c.End > left);

    private void DrawTimeline()
    {
        timeline.Children.Clear();
        if (duration <= 0 || ActualHeight <= AudioTop) return;
        foreach (var excluded in exclusions)
        {
            Shade(timeline, excluded.StartMs, excluded.EndMs, RulerHeight, ActualHeight - RulerHeight, mark, .22);
        }
        foreach (var display in new[] { false, true })
        {
            var y = RulerHeight + (display ? LaneHeight : 0);
            var color = display ? subtitle : ink;
            int end = 0;
            var overlaps = new List<(int Start, int End)>();
            foreach (var cue in VisibleCues().Where(c => c.Display == display).OrderBy(c => c.Start))
            {
                var selected = cue.Id == activeId;
                Shade(timeline, cue.Start, cue.End, y + (selected ? 0 : 2), selected ? LaneHeight - 1 : LaneHeight - 4,
                    color, selected ? 1 : cue.Confirmed ? .76 : .38, gap: 1);
                if (cue.Start < end) overlaps.Add((cue.Start, Math.Min(end, cue.End)));
                end = Math.Max(end, cue.End);
            }
            foreach (var overlap in overlaps) Shade(timeline, overlap.Start, overlap.End, y, LaneHeight - 1, conflict, .95);
        }
    }

    private void Shade(Canvas layer, int start, int end, double y, double height, Brush color, double opacity, double gap = 0)
    {
        var x1 = Math.Clamp(X(start), 0, ActualWidth);
        var span = Math.Clamp(X(end), 0, ActualWidth) - x1;
        if (span <= 0) return;
        var rect = new Rectangle { Width = span - Math.Min(gap, span / 3), Height = height, Fill = color, Opacity = opacity };
        Canvas.SetLeft(rect, x1);
        Canvas.SetTop(rect, y);
        layer.Children.Add(rect);
    }

    private void DrawOverlay((int Start, int End)? drag = null)
    {
        overlay.Children.Clear();
        if (duration <= 0 || ActualHeight <= AudioTop) return;
        if ((drag ?? range) is { } span)
            Shade(overlay, Math.Min(span.Start, span.End), Math.Max(span.Start, span.End), AudioTop, ActualHeight - AudioTop, ink, .24);
        var cursor = X(position);
        if (cursor >= 0 && cursor <= ActualWidth)
        {
            var bar = new Rectangle { Width = 1.5, Height = ActualHeight, Fill = mark };
            Canvas.SetLeft(bar, cursor);
            overlay.Children.Add(bar);
        }
    }

    private void DrawCandidate()
    {
        candidateLayer.Children.Clear();
        if (candidate is not { } span || duration <= 0 || ActualHeight <= AudioTop) return;
        var height = ActualHeight - AudioTop;
        Shade(candidateLayer, span.Start, span.End, AudioTop, height, candidateInk, .14);
        foreach (int ms in new[] { span.Start, span.End })
        {
            double x = X(ms);
            if (x < 0 || x > ActualWidth) continue;
            var edge = new Line { X1 = x, X2 = x, Y1 = AudioTop, Y2 = ActualHeight,
                Stroke = candidateInk, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 3, 2 } };
            candidateLayer.Children.Add(edge);
        }
    }

    private void DrawRepeatMarkers()
    {
        repeatLayer.Children.Clear();
        if (repeatRange is not { } span || duration <= 0 || ActualHeight <= AudioTop) return;
        Shade(repeatLayer, span.StartMs, span.EndMs, AudioTop, ActualHeight - AudioTop, subtitle, .12);
        Marker(firstAnchor, "首句", AudioTop);
        Marker(lastAnchor, "末句", AudioTop + 18);

        void Marker(int? ms, string label, double y)
        {
            if (ms is not int value) return;
            double x = X(value);
            if (x < 0 || x > ActualWidth) return;
            repeatLayer.Children.Add(new Line { X1 = x, X2 = x, Y1 = AudioTop, Y2 = ActualHeight,
                Stroke = subtitle, StrokeThickness = 2 });
            var tag = new TextBlock { Text = label, Foreground = subtitle, FontSize = 12 };
            Canvas.SetLeft(tag, Math.Clamp(x + 4, 0, Math.Max(0, ActualWidth - 28)));
            Canvas.SetTop(tag, y);
            repeatLayer.Children.Add(tag);
        }
    }
}
