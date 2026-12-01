using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Notch.Animation;

/// <summary>
/// Drives any double dependency property with a spring, on the WPF render clock.
/// Calling To() again while an animation is running retargets it and keeps its velocity.
/// </summary>
public static class SpringAnimator
{
    sealed class Entry
    {
        public Entry(DependencyObject obj, DependencyProperty prop, Spring spring)
        {
            Obj = obj; Prop = prop; Spring = spring;
        }
        public readonly DependencyObject Obj;
        public readonly DependencyProperty Prop;
        public readonly Spring Spring;
        public Action? Done;
    }

    static readonly Dictionary<(DependencyObject, DependencyProperty), Entry> Entries = new();
    static bool _running;
    static TimeSpan _last;

    public static void To(DependencyObject obj, DependencyProperty prop, double target,
                          double response = 0.4, double damping = 0.8, Action? done = null)
    {
        var key = (obj, prop);
        if (!Entries.TryGetValue(key, out var e))
        {
            double current = obj.GetValue(prop) is double d && !double.IsNaN(d) ? d : 0;
            e = new Entry(obj, prop, new Spring(current, 0.0015));
            Entries[key] = e;
        }
        e.Spring.Configure(response, damping);
        e.Spring.Target = target;
        e.Done = done;
        Start();
    }

    /// <summary>Stops any running animation on the property and sets the value immediately.</summary>
    public static void Jump(DependencyObject obj, DependencyProperty prop, double value)
    {
        Entries.Remove((obj, prop));
        obj.SetValue(prop, value);
    }

    static void Start()
    {
        if (_running) return;
        _running = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    static void OnFrame(object? sender, EventArgs args)
    {
        var now = ((RenderingEventArgs)args).RenderingTime;
        if (now == _last) return;
        double dt = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - _last).TotalSeconds, 1 / 30.0);
        _last = now;

        List<Entry>? finished = null;
        foreach (var e in Entries.Values)
        {
            bool moving = e.Spring.Step(dt);
            double v = e.Spring.Value;
            if (e.Prop == FrameworkElement.WidthProperty || e.Prop == FrameworkElement.HeightProperty)
                v = Math.Max(0, v);
            e.Obj.SetValue(e.Prop, v);
            if (!moving) (finished ??= new()).Add(e);
        }

        if (finished != null)
        {
            foreach (var e in finished)
            {
                if (Entries.TryGetValue((e.Obj, e.Prop), out var cur) && ReferenceEquals(cur, e))
                    Entries.Remove((e.Obj, e.Prop));
                e.Done?.Invoke();
            }
        }

        if (Entries.Count == 0)
        {
            CompositionTarget.Rendering -= OnFrame;
            _running = false;
        }
    }
}
