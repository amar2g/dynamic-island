using System;
using System.Windows;
using System.Windows.Controls;

namespace Notch.Animation;

/// <summary>
/// Spring-animated mouse-wheel scrolling for a ScrollViewer: each wheel notch moves the target,
/// and the view glides there (retargeting smoothly if you keep scrolling).
/// </summary>
public static class SmoothScroll
{
    // The offset we animate; changing it scrolls the viewer.
    static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
        "Offset", typeof(double), typeof(SmoothScroll),
        new PropertyMetadata(0.0, (d, e) => ((ScrollViewer)d).ScrollToVerticalOffset((double)e.NewValue)));

    // Where the current glide is heading (so fast repeated notches add up).
    static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(double), typeof(SmoothScroll), new PropertyMetadata(double.NaN));

    public static void Wheel(ScrollViewer viewer, int delta)
    {
        double current = viewer.VerticalOffset;
        double target = (double)viewer.GetValue(TargetProperty);
        bool gliding = !double.IsNaN(target) && Math.Abs((double)viewer.GetValue(OffsetProperty) - target) > 0.5;
        if (!gliding)
        {
            // Not mid-glide: start from where the view really is.
            target = current;
            SpringAnimator.Jump(viewer, OffsetProperty, current);
        }
        target = Math.Clamp(target - delta * 0.45, 0, viewer.ScrollableHeight);
        viewer.SetValue(TargetProperty, target);
        SpringAnimator.To(viewer, OffsetProperty, target, 0.34, 1);
    }

    /// <summary>Back to the top instantly (e.g. when the tab is opened again).</summary>
    public static void Reset(ScrollViewer viewer)
    {
        SpringAnimator.Jump(viewer, OffsetProperty, 0);
        viewer.SetValue(TargetProperty, 0.0);
    }
}
