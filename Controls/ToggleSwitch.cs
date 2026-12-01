using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Notch.Animation;

namespace Notch.Controls;

/// <summary>An iOS-style switch: the knob springs across and the track fades to green.</summary>
public sealed class ToggleSwitch : Grid
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(ToggleSwitch), new PropertyMetadata(false, (d, e) => ((ToggleSwitch)d).Animate()));

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    /// <summary>Raised only when the user flips the switch (not when IsOn is set from code).</summary>
    public event Action<bool>? Toggled;

    const double W = 36, H = 21, Knob = 17;
    readonly Border _onFill;
    readonly TranslateTransform _knobX = new();
    readonly ScaleTransform _knobScale = new(1, 1);

    public ToggleSwitch()
    {
        Width = W;
        Height = H;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;
        VerticalAlignment = VerticalAlignment.Center;

        Children.Add(new Border { CornerRadius = new CornerRadius(H / 2), Background = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)) });
        _onFill = new Border { CornerRadius = new CornerRadius(H / 2), Background = new SolidColorBrush(Color.FromRgb(0x32, 0xD7, 0x4B)), Opacity = 0 };
        Children.Add(_onFill);

        var group = new TransformGroup();
        group.Children.Add(_knobScale);
        group.Children.Add(_knobX);
        Children.Add(new Border
        {
            Width = Knob,
            Height = Knob,
            CornerRadius = new CornerRadius(Knob / 2),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(2, 0, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = group,
        });

        PreviewMouseLeftButtonDown += (_, e) =>
        {
            // Knob squashes wide on press, like iOS.
            SpringAnimator.To(_knobScale, ScaleTransform.ScaleXProperty, 1.25, 0.25, 0.8);
            e.Handled = true;
        };
        MouseLeftButtonUp += (_, e) =>
        {
            SpringAnimator.To(_knobScale, ScaleTransform.ScaleXProperty, 1, 0.35, 0.5);
            IsOn = !IsOn;
            Toggled?.Invoke(IsOn);
            e.Handled = true;
        };
        MouseLeave += (_, _) => SpringAnimator.To(_knobScale, ScaleTransform.ScaleXProperty, 1, 0.35, 0.6);
        Loaded += (_, _) =>
        {
            SpringAnimator.Jump(_knobX, TranslateTransform.XProperty, IsOn ? W - Knob - 4 : 0);
            SpringAnimator.Jump(_onFill, OpacityProperty, IsOn ? 1 : 0);
        };
    }

    void Animate()
    {
        SpringAnimator.To(_knobX, TranslateTransform.XProperty, IsOn ? W - Knob - 4 : 0, 0.38, 0.62);
        SpringAnimator.To(_onFill, OpacityProperty, IsOn ? 1 : 0, 0.25, 1);
    }
}
