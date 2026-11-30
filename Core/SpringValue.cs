namespace Boombox.Core;

/// <summary>
/// A number that follows its target like a damped spring. Changing the target mid-flight keeps the
/// current velocity, so interrupted motion never stops or jumps.
/// </summary>
public sealed class SpringValue
{
    // Small fixed steps keep the simulation stable at any frame rate.
    private const double MaxStep = 1.0 / 240;
    private const double MaxFrame = 0.1;

    private readonly double _stiffness;
    private readonly double _damping;
    private readonly double _precision;
    private double _pendingTarget;
    private double _delay;

    /// <param name="dampingRatio">1 settles without overshoot; slightly less adds a soft one.</param>
    /// <param name="precision">Distance (and speed) below which the value counts as settled.</param>
    public SpringValue(double stiffness, double dampingRatio, double precision)
    {
        _stiffness = stiffness;
        _damping = 2 * dampingRatio * Math.Sqrt(stiffness);
        _precision = precision;
    }

    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }

    public bool IsSettled => _delay <= 0 && Value == Target && Velocity == 0;

    /// <summary>Jumps to a value without moving.</summary>
    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
        _delay = 0;
    }

    /// <param name="delay">Seconds to keep following the old target first (for staggered motion).</param>
    public void SetTarget(double target, double delay = 0)
    {
        if (delay <= 0)
        {
            Target = target;
            _delay = 0;
            return;
        }

        // A wait that's already running isn't extended, or quick changes could hold the value forever.
        _pendingTarget = target;
        _delay = _delay > 0 ? Math.Min(_delay, delay) : delay;
    }

    public void Step(double seconds)
    {
        var remaining = Math.Clamp(seconds, 0, MaxFrame);
        while (remaining > 0 && !IsSettled)
        {
            var step = Math.Min(remaining, MaxStep);
            remaining -= step;

            if (_delay > 0)
            {
                _delay -= step;
                if (_delay <= 0)
                {
                    _delay = 0;
                    Target = _pendingTarget;
                }
            }

            Velocity += ((_stiffness * (Target - Value)) - (_damping * Velocity)) * step;
            Value += Velocity * step;

            if (Math.Abs(Target - Value) < _precision && Math.Abs(Velocity) < _precision)
            {
                Value = Target;
                Velocity = 0;
            }
        }
    }
}
