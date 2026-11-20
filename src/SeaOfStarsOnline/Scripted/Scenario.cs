using System;
using System.Collections.Generic;

namespace SeaOfStarsOnline.Scripted;

internal enum ScenarioStepKind
{
    Move,
    Hold,
    Tap,
    Wait,
}

internal sealed class ScenarioStep
{
    public ScenarioStepKind Kind { get; init; }

    /// <summary>Stick X for a move step (already clamped to [-1, 1]); 0 otherwise.</summary>
    public float X { get; init; }

    /// <summary>Stick Y for a move step (already clamped to [-1, 1]); 0 otherwise.</summary>
    public float Y { get; init; }

    public double Seconds { get; init; }

    /// <summary>Indices into <see cref="Scenario.Actions"/> held during this step.</summary>
    public IReadOnlyList<int> ActionIndices { get; init; } = Array.Empty<int>();

    /// <summary>1-based position in the scenario file, for log lines.</summary>
    public int SourceIndex { get; init; }
}

/// <summary>
/// A parsed scenario: an ordered list of timed steps for the local player. Pure data; the runtime
/// that turns it into Rewired reads lives in ScriptedInput.cs.
/// </summary>
internal sealed class Scenario
{
    public const double DefaultStartDelay = 8.0;
    public const double DefaultTapSeconds = 0.15;
    public const double MaxSeconds = 86400.0;
    public const int MaxActions = 32;
    public const int MaxSteps = 1024;

    private readonly Dictionary<string, int> _actionIndex;

    internal Scenario(
        string name,
        string description,
        double startDelay,
        IReadOnlyList<ScenarioStep> steps,
        IReadOnlyList<string> actions,
        double totalSeconds)
    {
        Name = name;
        Description = description;
        StartDelay = startDelay;
        Steps = steps;
        Actions = actions;
        TotalSeconds = totalSeconds;
        _actionIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < actions.Count; i++) _actionIndex[actions[i]] = i;
    }

    public string Name { get; }
    public string Description { get; }
    public double StartDelay { get; }
    public IReadOnlyList<ScenarioStep> Steps { get; }

    /// <summary>Distinct action names in first-appearance order. Capped at 32 so the timeline can
    /// carry held/pressed state in a uint bitmask.</summary>
    public IReadOnlyList<string> Actions { get; }

    public double TotalSeconds { get; }

    public int IndexOfAction(string name) =>
        !string.IsNullOrEmpty(name) && _actionIndex.TryGetValue(name, out var index) ? index : -1;
}

internal sealed class ScenarioException : Exception
{
    public ScenarioException(string message) : base(message) { }
}

/// <summary>
/// Turns a scenario JSON document into a <see cref="Scenario"/>. The schema is documented in
/// docs/scripted-input.md. Everything that can be wrong about a file is rejected here, before any
/// game state exists, so a typo cannot turn into a silently different test.
/// </summary>
internal static class ScenarioParser
{
    private static readonly string[] StepKeys = { "move", "hold", "tap", "wait" };
    private static readonly string[] RootKeys = { "name", "description", "startDelay", "steps" };

    public static Scenario Parse(string json)
    {
        JsonValue root;
        try
        {
            root = Json.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ScenarioException("invalid JSON: " + ex.Message);
        }

        return FromJson(root);
    }

    public static Scenario FromJson(JsonValue root)
    {
        if (root is not JsonObject obj) throw Fail("the scenario must be a JSON object");
        RejectUnknownKeys(obj, RootKeys, "scenario");

        var name = OptionalString(obj, "name") ?? "scenario";
        var description = OptionalString(obj, "description") ?? "";
        var startDelay = Scenario.DefaultStartDelay;
        if (obj.Get("startDelay") is { } delayValue)
        {
            var delay = RequireNumber(delayValue, "startDelay");
            if (delay < 0 || delay > Scenario.MaxSeconds)
                throw Fail($"startDelay must be between 0 and {Scenario.MaxSeconds:F0} seconds");
            startDelay = delay;
        }

        if (obj.Get("steps") is not JsonArray stepsArray) throw Fail("'steps' must be an array");
        if (stepsArray.Count == 0) throw Fail("'steps' must contain at least one step");
        if (stepsArray.Count > Scenario.MaxSteps)
            throw Fail($"'steps' may contain at most {Scenario.MaxSteps} steps");

        var actions = new List<string>();
        var actionIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<ScenarioStep>(stepsArray.Count);
        double total = 0;

        for (var i = 0; i < stepsArray.Count; i++)
        {
            var step = ParseStep(stepsArray[i], i + 1, actions, actionIndex);
            total += step.Seconds;
            steps.Add(step);
        }

        if (double.IsInfinity(total) || total > Scenario.MaxSeconds * Scenario.MaxSteps)
            throw Fail("the scenario's total duration is too large");

        return new Scenario(name, description, startDelay, steps, actions, total);
    }

    private static ScenarioStep ParseStep(
        JsonValue value,
        int sourceIndex,
        List<string> actions,
        Dictionary<string, int> actionIndex)
    {
        if (value is not JsonObject obj) throw Fail($"step {sourceIndex} must be a JSON object");

        string? kind = null;
        foreach (var key in obj.Keys)
        {
            if (key == "seconds") continue;
            if (Array.IndexOf(StepKeys, key) < 0)
                throw Fail($"step {sourceIndex}: unknown key '{key}' (expected move, hold, tap, wait or seconds)");
            if (kind is not null)
                throw Fail($"step {sourceIndex} has more than one action ('{kind}' and '{key}'); use one action per step");
            kind = key;
        }

        if (kind is null) throw Fail($"step {sourceIndex} has no action (expected move, hold, tap or wait)");

        switch (kind)
        {
            case "move":
            {
                var spec = obj.Get("move");
                if (spec is not JsonObject move) throw Fail($"step {sourceIndex}: 'move' must be an object with x/y");
                RejectUnknownKeys(move, new[] { "x", "y" }, $"step {sourceIndex} move");

                if (move.Get("x") is not { } xValue) throw Fail($"step {sourceIndex}: move needs an 'x' number");
                var x = ClampAxis((float)RequireNumber(xValue, $"step {sourceIndex} move.x"));
                var y = 0f;
                if (move.Get("y") is { } yValue)
                    y = ClampAxis((float)RequireNumber(yValue, $"step {sourceIndex} move.y"));

                return new ScenarioStep
                {
                    Kind = ScenarioStepKind.Move,
                    X = x,
                    Y = y,
                    Seconds = RequireSeconds(obj, sourceIndex, "move"),
                    SourceIndex = sourceIndex,
                };
            }

            case "hold":
            case "tap":
            {
                var indices = ParseActionList(obj.Get(kind), sourceIndex, kind, actions, actionIndex);
                var seconds = kind == "hold"
                    ? RequireSeconds(obj, sourceIndex, "hold")
                    : OptionalSeconds(obj, sourceIndex, Scenario.DefaultTapSeconds);
                return new ScenarioStep
                {
                    Kind = kind == "hold" ? ScenarioStepKind.Hold : ScenarioStepKind.Tap,
                    Seconds = seconds,
                    ActionIndices = indices,
                    SourceIndex = sourceIndex,
                };
            }

            default: // wait
            {
                double seconds;
                var spec = obj.Get("wait");
                if (spec is JsonNumber number)
                {
                    if (obj.Contains("seconds"))
                        throw Fail($"step {sourceIndex}: a bare 'wait' number already is the duration; remove 'seconds'");
                    seconds = number.Value;
                }
                else if (spec is JsonObject waitObject)
                {
                    RejectUnknownKeys(waitObject, new[] { "seconds" }, $"step {sourceIndex} wait");
                    if (waitObject.Get("seconds") is not { } secondsValue)
                        throw Fail($"step {sourceIndex}: 'wait' object needs a 'seconds' number");
                    seconds = RequireNumber(secondsValue, $"step {sourceIndex} wait.seconds");
                }
                else
                {
                    throw Fail($"step {sourceIndex}: 'wait' must be a number of seconds (for example {{ \"wait\": 3 }})");
                }

                ValidateSeconds(seconds, $"step {sourceIndex} wait");
                return new ScenarioStep
                {
                    Kind = ScenarioStepKind.Wait,
                    Seconds = seconds,
                    SourceIndex = sourceIndex,
                };
            }
        }
    }

    private static IReadOnlyList<int> ParseActionList(
        JsonValue? spec,
        int sourceIndex,
        string kind,
        List<string> actions,
        Dictionary<string, int> actionIndex)
    {
        var names = new List<string>();
        switch (spec)
        {
            case JsonString single:
                names.Add(single.Value);
                break;
            case JsonArray array when array.Count > 0:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is not JsonString item)
                        throw Fail($"step {sourceIndex}: '{kind}' entries must be action-name strings");
                    names.Add(item.Value);
                }

                break;
            case JsonArray:
                throw Fail($"step {sourceIndex}: '{kind}' must list at least one action name");
            default:
                throw Fail($"step {sourceIndex}: '{kind}' must be an array of action names (for example [\"Interact\"])");
        }

        var indices = new List<int>(names.Count);
        foreach (var raw in names)
        {
            var name = raw.Trim();
            if (name.Length == 0) throw Fail($"step {sourceIndex}: '{kind}' contains an empty action name");
            if (actionIndex.TryGetValue(name, out var existing))
            {
                if (!indices.Contains(existing)) indices.Add(existing);
                continue;
            }

            if (actions.Count >= Scenario.MaxActions)
                throw Fail($"the scenario uses more than {Scenario.MaxActions} distinct action names");

            var index = actions.Count;
            actions.Add(name);
            actionIndex[name] = index;
            indices.Add(index);
        }

        return indices;
    }

    private static double RequireSeconds(JsonObject obj, int sourceIndex, string kind)
    {
        if (obj.Get("seconds") is not { } value)
            throw Fail($"step {sourceIndex}: '{kind}' needs a 'seconds' duration");

        var seconds = RequireNumber(value, $"step {sourceIndex} seconds");
        ValidateSeconds(seconds, $"step {sourceIndex}");
        return seconds;
    }

    private static double OptionalSeconds(JsonObject obj, int sourceIndex, double fallback)
    {
        if (obj.Get("seconds") is not { } value) return fallback;
        var seconds = RequireNumber(value, $"step {sourceIndex} seconds");
        ValidateSeconds(seconds, $"step {sourceIndex}");
        return seconds;
    }

    private static void ValidateSeconds(double seconds, string where)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            throw Fail($"{where}: seconds must be a finite number");
        if (seconds <= 0) throw Fail($"{where}: seconds must be greater than zero");
        if (seconds > Scenario.MaxSeconds)
            throw Fail($"{where}: seconds may not exceed {Scenario.MaxSeconds:F0}");
    }

    private static double RequireNumber(JsonValue value, string where) =>
        value is JsonNumber number ? number.Value : throw Fail($"{where} must be a number");

    private static string? OptionalString(JsonObject obj, string key) => obj.Get(key) switch
    {
        null => null,
        JsonString s => s.Value,
        _ => throw Fail($"'{key}' must be a string"),
    };

    private static void RejectUnknownKeys(JsonObject obj, string[] allowed, string where)
    {
        foreach (var key in obj.Keys)
        {
            if (Array.IndexOf(allowed, key) < 0)
                throw Fail($"{where}: unknown key '{key}'");
        }
    }

    private static float ClampAxis(float value) => Math.Clamp(value, -1f, 1f);

    private static ScenarioException Fail(string message) => new(message);
}
