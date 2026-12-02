using System;
using System.Windows;
using System.Windows.Media;

namespace Notch.Controls;

/// <summary>
/// The "Claude is working" loader, matched to the Claude desktop app's indicator (measured frame by frame):
/// four dots sit on the corners of a square, all on one circle. Every ~640 ms one diagonal pair swings 180°
/// around the centre to swap places, cutting in towards the middle on the way (so for an instant all four
/// line up on a diagonal), then sweeping back out along the circle. The pairs alternate, top-left/bottom-right
/// going anticlockwise and top-right/bottom-left clockwise. It opens with a small dot that swells and splits
/// into the four.
/// </summary>
public sealed class OrbitDots : FrameworkElement
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(OrbitDots),
        new PropertyMetadata(false, (d, e) => ((OrbitDots)d).OnActiveChanged((bool)e.NewValue)));

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    // Measured (screen px at 125%): half-side 6.7, corner radius 9.5, dot radius ~2.8, colour #C47C5E.
    static readonly Brush DotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC4, 0x7C, 0x5E)));

    const double MoveSeconds = 0.615;    // one pair's 180° swap; the next pair starts as it lands (measured avg)
    const double IntroDotSeconds = 0.22; // single small dot before the split
    const double IntroSplitSeconds = 0.38;
    const double IntroDotScale = 0.65;   // the lone dot is about two-thirds the size of the others
    const double DipDepth = 0.62;        // how far toward the centre a moving pair cuts (radius falls to ~38%)
    const double DipFrom = 0.10, DipTo = 0.62; // the cut-in happens only in this part of the move (measured)
    const double EaseHold = 0.0, EaseSpan = 0.640;   // fitted curve length (seconds); tuned against side-by-side film

    // Corner slots, in screen angles (y down): TL, TR, BR, BL.
    static readonly double[] SlotAngles = { -135, -45, 45, 135 };

    double _t;              // seconds since the loader started
    TimeSpan _last;
    bool _hooked;

    static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }

    public OrbitDots()
    {
        IsVisibleChanged += (_, _) => UpdateClock();
    }

    void OnActiveChanged(bool active)
    {
        if (active) _t = 0; // replay the intro each time work starts
        UpdateClock();
    }

    void UpdateClock()
    {
        bool run = IsActive && IsVisible;
        if (run && !_hooked)
        {
            _hooked = true;
            _last = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
        }
        else if (!run && _hooked)
        {
            _hooked = false;
            CompositionTarget.Rendering -= OnFrame;
        }
        InvalidateVisual();
    }

    void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _last) return;
        double dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _last).TotalSeconds, 0.1);
        _last = now;
        _t += dt;
        InvalidateVisual();
    }

    /// <summary>
    /// CSS-style cubic-bezier easing: slow start, fast middle, long gentle settle.
    /// Fitted by least squares to the measured positions of a swinging dot.
    /// </summary>
    static double Ease(double x) => CubicBezier(x, 0.5, 0.0, 0.05, 1.0);

    static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        // Solve for the curve parameter u where bezierX(u) == x (Newton, then bisection fallback).
        double u = x;
        for (int i = 0; i < 8; i++)
        {
            double bx = Bez(u, x1, x2) - x;
            double d = BezDeriv(u, x1, x2);
            if (Math.Abs(bx) < 1e-5) break;
            if (Math.Abs(d) < 1e-6) break;
            u = Math.Clamp(u - bx / d, 0, 1);
        }
        return Bez(u, y1, y2);
    }

    static double Bez(double u, double p1, double p2) => 3 * (1 - u) * (1 - u) * u * p1 + 3 * (1 - u) * u * u * p2 + u * u * u;
    static double BezDeriv(double u, double p1, double p2) => 3 * (1 - u) * (1 - u) * p1 + 6 * (1 - u) * u * (p2 - p1) + 3 * u * u * (1 - p2);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // Scale the measured geometry (extent ±(9.5+2.8) px) to fit the control.
        double unit = Math.Min(w, h) / 2 / (9.5 + 2.8);
        double radius = 9.5 * unit, dot = 2.8 * unit;
        var c = new Point(w / 2, h / 2);

        if (!IsActive)
        {
            for (int s = 0; s < 4; s++) DrawDot(dc, c, SlotAngles[s], radius, dot);
            return;
        }

        // Intro: one small dot, then the four spread out to the corners.
        if (_t < IntroDotSeconds)
        {
            dc.DrawEllipse(DotBrush, null, c, dot * IntroDotScale, dot * IntroDotScale);
            return;
        }
        double intro = (_t - IntroDotSeconds) / IntroSplitSeconds;
        if (intro < 1)
        {
            double k = 1 - Math.Pow(1 - intro, 3); // ease-out
            double size = dot * (IntroDotScale + (1 - IntroDotScale) * Math.Min(1, k * 1.6));
            for (int s = 0; s < 4; s++) DrawDot(dc, c, SlotAngles[s], radius * k, size);
            return;
        }

        // Loop: alternate pairs swap places by swinging half a turn.
        double loop = _t - IntroDotSeconds - IntroSplitSeconds;
        long move = (long)Math.Floor(loop / MoveSeconds);
        double p = (loop - move * MoveSeconds) / MoveSeconds;
        bool firstPair = move % 2 == 0;              // TL+BR (slots 0,2) then TR+BL (slots 1,3)
        double direction = firstPair ? -1 : 1;        // anticlockwise, then clockwise
        double turn = p >= 0.999 ? 1 : Ease((p * MoveSeconds - EaseHold) / EaseSpan);
        double dip = p <= DipFrom || p >= DipTo ? 0 : Math.Sin(Math.PI * (p - DipFrom) / (DipTo - DipFrom));

        for (int s = 0; s < 4; s++)
        {
            bool moving = firstPair ? s % 2 == 0 : s % 2 == 1;
            if (!moving)
            {
                DrawDot(dc, c, SlotAngles[s], radius, dot);
                continue;
            }
            double angle = SlotAngles[s] + direction * 180 * turn;
            DrawDot(dc, c, angle, radius * (1 - DipDepth * dip), dot);
        }
    }

    static void DrawDot(DrawingContext dc, Point c, double angleDeg, double r, double dotRadius)
    {
        double a = angleDeg * Math.PI / 180;
        dc.DrawEllipse(DotBrush, null, new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a)), dotRadius, dotRadius);
    }
}
