using System;
using System.Windows;
using System.Windows.Media;

namespace Notch.Animation;

public static class NotchGeometry
{
    /// <summary>
    /// The floating island: a rounded rectangle whose corner radius is capped at half its height,
    /// so small states are a perfect pill and large states become a soft rounded card.
    /// </summary>
    public static Geometry Pill(Rect rect, double cornerRadius)
    {
        if (rect.Width < 1 || rect.Height < 0.5) return Geometry.Empty;
        double r = Math.Max(0, Math.Min(cornerRadius, Math.Min(rect.Width, rect.Height) / 2));
        var g = new RectangleGeometry(rect, r, r);
        g.Freeze();
        return g;
    }
}
