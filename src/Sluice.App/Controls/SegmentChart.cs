using System.Windows;
using System.Windows.Media;
using Engine = Sluice.Engine;

namespace Sluice.App.Controls;

/// <summary>
/// One bar per connection, drawn at its true position in the file.
///
/// This is the control that makes an invisible engine visible: it is the difference between
/// claiming the download is parallel and showing it. Worth getting right rather than
/// treating as decoration.
/// </summary>
public sealed class SegmentChart : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty =
        DependencyProperty.Register(
            nameof(Segments), typeof(IReadOnlyList<Engine.Segment>), typeof(SegmentChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TotalBytesProperty =
        DependencyProperty.Register(
            nameof(TotalBytes), typeof(long), typeof(SegmentChart),
            new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<Engine.Segment>? Segments
    {
        get => (IReadOnlyList<Engine.Segment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public long TotalBytes
    {
        get => (long)GetValue(TotalBytesProperty);
        set => SetValue(TotalBytesProperty, value);
    }

    private Brush Res(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        var track = Res("SegmentTrack", Color.FromRgb(0x2A, 0x34, 0x3A));
        var done = Res("SegmentDone", Color.FromRgb(0x13, 0x98, 0xBE));
        var active = Res("SegmentActive", Color.FromRgb(0x48, 0xC8, 0xE8));
        var edge = Res("SegmentEdge", Color.FromRgb(0x14, 0x18, 0x1B));

        dc.DrawRectangle(track, null, new Rect(0, 0, w, h));

        var segments = Segments;
        long total = TotalBytes;
        if (segments is null || segments.Count == 0 || total <= 0) return;

        var edgePen = new Pen(edge, 1);
        edgePen.Freeze();

        foreach (var s in segments)
        {
            // Where this segment sits in the file, and how much of it is filled.
            double x = s.Start / (double)total * w;
            double span = s.Length / (double)total * w;
            double filled = s.Received / (double)total * w;

            if (span > 1.5)
            {
                // A hairline at each boundary, so eight segments read as eight, not one bar.
                dc.DrawLine(edgePen, new Point(x, 0), new Point(x, h));
            }

            if (filled <= 0) continue;
            var brush = s.IsComplete ? done : active;
            dc.DrawRectangle(brush, null, new Rect(x, 0, Math.Min(filled, w - x), h));
        }
    }
}
