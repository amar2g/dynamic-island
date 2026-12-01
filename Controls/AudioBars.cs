using System;
using System.Windows;
using System.Windows.Media;
using Notch.Animation;

namespace Notch.Controls;

/// <summary>The bouncing "now playing" equalizer bars, driven by the real audio peak level.</summary>
public sealed class AudioBars : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(AudioBars),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    const int Count = 4;
    readonly Spring[] _bars = new Spring[Count];
    readonly Random _rnd = new();
    double _retarget;

    public AudioBars()
    {
        for (int i = 0; i < Count; i++) _bars[i] = new Spring(0.15, 0.002).Configure(0.3, 0.8);
    }

    /// <returns>True while the bars are still moving.</returns>
    public bool Step(double dt, double level, bool playing)
    {
        _retarget -= dt;
        if (_retarget <= 0)
        {
            _retarget = 0.07 + _rnd.NextDouble() * 0.06;
            for (int i = 0; i < Count; i++)
            {
                double target = playing
                    ? Math.Clamp(0.2 + level * (0.3 + _rnd.NextDouble() * 0.9), 0.18, 1.0)
                    : 0.15;
                _bars[i].Target = target;
                _bars[i].Configure(playing ? 0.15 + _rnd.NextDouble() * 0.08 : 0.4, playing ? 0.5 : 0.9);
            }
        }

        bool moving = false;
        foreach (var b in _bars) moving |= b.Step(dt);
        InvalidateVisual();
        return moving;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double bw = Math.Max(2, w / (Count * 1.75));
        double gap = (w - bw * Count) / (Count - 1);
        for (int i = 0; i < Count; i++)
        {
            double bh = Math.Min(h, Math.Max(bw, _bars[i].Value * h));
            dc.DrawRoundedRectangle(Fill, null, new Rect(i * (bw + gap), (h - bh) / 2, bw, bh), bw / 2, bw / 2);
        }
    }
}
