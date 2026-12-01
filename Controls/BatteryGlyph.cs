using System;
using System.Windows;
using System.Windows.Media;

namespace Notch.Controls;

/// <summary>macOS-style battery outline with a fill level.</summary>
public sealed class BatteryGlyph : FrameworkElement
{
    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(
        nameof(Percent), typeof(double), typeof(BatteryGlyph),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(BatteryGlyph),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Percent
    {
        get => (double)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    static readonly Pen Outline;
    static readonly Brush Nub;

    static BatteryGlyph()
    {
        Outline = new Pen(new SolidColorBrush(Color.FromArgb(0x8C, 255, 255, 255)), 1);
        Outline.Freeze();
        Nub = new SolidColorBrush(Color.FromArgb(0x8C, 255, 255, 255));
        Nub.Freeze();
    }

    protected override Size MeasureOverride(Size availableSize) => new(25, 12);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRoundedRectangle(null, Outline, new Rect(0.5, 0.5, 21.5, 11), 3.5, 3.5);
        dc.DrawRoundedRectangle(Nub, null, new Rect(23, 4, 1.8, 4), 0.9, 0.9);
        double fw = 18.5 * Math.Clamp(Percent / 100.0, 0, 1);
        if (fw > 0.3) dc.DrawRoundedRectangle(Fill, null, new Rect(2, 2, fw, 8), 2, 2);
    }
}
