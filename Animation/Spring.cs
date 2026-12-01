using System;

namespace Notch.Animation;

/// <summary>
/// A damped harmonic spring, the same model SwiftUI / Core Animation use for
/// their "response + dampingFraction" springs. Velocity is preserved when the
/// target changes mid-flight, which is what makes interrupted animations feel
/// physical instead of restarting.
/// </summary>
public sealed class Spring
{
    public double Value;
    public double Velocity;
    public double Target;
    public double Stiffness = 200;
    public double Damping = 20;
    readonly double _epsilon;

    public Spring(double value, double epsilon = 0.01)
    {
        Value = Target = value;
        _epsilon = epsilon;
    }

    /// <param name="response">Approximate period of one oscillation in seconds (lower = snappier).</param>
    /// <param name="dampingRatio">1 = critically damped (no bounce), &lt;1 = bouncy.</param>
    public Spring Configure(double response, double dampingRatio)
    {
        response = Math.Max(0.02, response);
        double omega = 2 * Math.PI / response;
        Stiffness = omega * omega;
        Damping = 2 * dampingRatio * omega;
        return this;
    }

    /// <summary>Sets a new target. Returns true if the target actually changed.</summary>
    public bool SetTarget(double target)
    {
        if (Math.Abs(target - Target) < 1e-9) return false;
        Target = target;
        return true;
    }

    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
    }

    public bool IsSettled => Math.Abs(Value - Target) <= _epsilon && Math.Abs(Velocity) <= _epsilon * 10;

    /// <summary>Advances the simulation. Returns true while the spring is still moving.</summary>
    public bool Step(double dt)
    {
        if (IsSettled)
        {
            Value = Target;
            Velocity = 0;
            return false;
        }

        // Fixed sub-steps keep stiff springs stable at low frame rates.
        const double maxStep = 1.0 / 240.0;
        while (dt > 1e-9)
        {
            double h = Math.Min(dt, maxStep);
            double force = -Stiffness * (Value - Target) - Damping * Velocity;
            Velocity += force * h;
            Value += Velocity * h;
            dt -= h;
        }

        if (IsSettled)
        {
            Value = Target;
            Velocity = 0;
            return false;
        }
        return true;
    }
}
