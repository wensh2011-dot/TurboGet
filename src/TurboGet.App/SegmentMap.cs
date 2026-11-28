using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using TurboGet.Core.Models;

namespace TurboGet.App;

/// <summary>
/// The whole file as one bar: where each connection starts (a tick) and how much of its part it has received.
/// Drawn left to right; WPF mirrors it in a right-to-left window, matching the progress bar.
/// </summary>
public sealed class SegmentMap : FrameworkElement
{
    private static readonly Brush Track = Frozen(Color.FromRgb(0x3A, 0x3A, 0x3A));
    private static readonly Brush Done = Frozen(Color.FromRgb(0x4C, 0xC2, 0xFF));
    private static readonly Brush Tick = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF2));

    private IReadOnlyList<Segment> _segments = Array.Empty<Segment>();
    private bool _complete;

    public void Update(IReadOnlyList<Segment> segments, bool complete)
    {
        _segments = segments;
        _complete = complete;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Track, null, new Rect(0, 0, w, h));

        if (_complete)
        {
            dc.DrawRectangle(Done, null, new Rect(0, 0, w, h));
            return;
        }

        var segs = _segments.Where(s => s.End >= 0).ToList();
        if (segs.Count == 0) return;
        var total = (double)(segs.Max(s => s.End) + 1);
        if (total <= 0) return;

        foreach (var s in segs)
        {
            var x = s.Start / total * w;
            var len = Math.Min(s.Downloaded, s.TotalLength) / total * w;
            if (len > 0) dc.DrawRectangle(Done, null, new Rect(x, 0, Math.Max(1, len), h));
        }
        // Start points on top, so neighbouring parts stay distinguishable.
        foreach (var s in segs)
        {
            var x = Math.Min(w - 1.5, s.Start / total * w);
            dc.DrawRectangle(Tick, null, new Rect(x, 0, 1.5, h));
        }
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
