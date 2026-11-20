using System;

namespace SeaOfStarsOnline.Scripted;

/// <summary>What the timeline says at one instant. Held is a bitmask over
/// <see cref="Scenario.Actions"/>; X/Y are the stick values the Rewired axis patches should return.</summary>
internal readonly struct TimelineSample
{
    public TimelineSample(float x, float y, uint held, int stepIndex, bool finished)
    {
        X = x;
        Y = y;
        Held = held;
        StepIndex = stepIndex;
        Finished = finished;
    }

    public float X { get; }
    public float Y { get; }
    public uint Held { get; }

    /// <summary>0-based index of the current step, or -1 before the program starts and after it ends.</summary>
    public int StepIndex { get; }

    public bool Finished { get; }
}

/// <summary>
/// Evaluates a parsed scenario at an arbitrary elapsed time. Deterministic and allocation-free:
/// the runtime can ask it on any frame, and the tests can jump to any instant without a game.
/// Intervals are half-open, so a step starting at t belongs to the new step, and exactly
/// <see cref="TotalSeconds"/> is "finished".
/// </summary>
internal sealed class ScenarioTimeline
{
    private readonly double[] _starts;
    private readonly uint[] _held;
    private readonly float[] _x;
    private readonly float[] _y;

    public ScenarioTimeline(Scenario scenario)
    {
        if (scenario is null) throw new ArgumentNullException(nameof(scenario));
        var count = scenario.Steps.Count;
        _starts = new double[count];
        _held = new uint[count];
        _x = new float[count];
        _y = new float[count];

        double elapsed = 0;
        for (var i = 0; i < count; i++)
        {
            var step = scenario.Steps[i];
            _starts[i] = elapsed;
            _x[i] = step.Kind == ScenarioStepKind.Move ? step.X : 0f;
            _y[i] = step.Kind == ScenarioStepKind.Move ? step.Y : 0f;
            foreach (var actionIndex in step.ActionIndices)
            {
                if (actionIndex < 0 || actionIndex >= Scenario.MaxActions)
                    throw new ArgumentOutOfRangeException(nameof(scenario), "action index outside the 32-action mask");
                _held[i] |= 1u << actionIndex;
            }

            elapsed += step.Seconds;
        }

        TotalSeconds = elapsed;
    }

    public double TotalSeconds { get; }

    public TimelineSample Sample(double elapsed)
    {
        if (double.IsNaN(elapsed) || elapsed < 0) return Neutral(-1, false);
        if (elapsed >= TotalSeconds) return Neutral(-1, true);
        var index = IndexAt(elapsed);
        return new TimelineSample(_x[index], _y[index], _held[index], index, false);
    }

    /// <summary>0-based index of the step containing <paramref name="elapsed"/>, or -1 outside the program.</summary>
    public int StepAt(double elapsed)
    {
        if (double.IsNaN(elapsed) || elapsed < 0 || elapsed >= TotalSeconds) return -1;
        return IndexAt(elapsed);
    }

    /// <summary>
    /// Rising and falling edges at step boundaries in (fromExclusive, toInclusive]. Computed
    /// analytically instead of by comparing two instantaneous samples, so a tap that starts and
    /// ends between two frames still produces both edges. This is what keeps a button press from
    /// being swallowed by a slow frame.
    /// </summary>
    public void EdgesBetween(double fromExclusive, double toInclusive, out uint pressed, out uint released)
    {
        pressed = 0;
        released = 0;
        if (double.IsNaN(fromExclusive) || double.IsNaN(toInclusive) || toInclusive <= fromExclusive) return;

        uint previous = 0;
        for (var i = 0; i < _starts.Length; i++)
        {
            var start = _starts[i];
            if (start > fromExclusive && start <= toInclusive)
            {
                pressed |= _held[i] & ~previous;
                released |= previous & ~_held[i];
            }

            previous = _held[i];
        }

        if (TotalSeconds > fromExclusive && TotalSeconds <= toInclusive) released |= previous;
    }

    private int IndexAt(double elapsed)
    {
        var low = 0;
        var high = _starts.Length - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_starts[mid] <= elapsed) low = mid;
            else high = mid - 1;
        }

        return low;
    }

    private static TimelineSample Neutral(int stepIndex, bool finished) =>
        new(0f, 0f, 0u, stepIndex, finished);
}
