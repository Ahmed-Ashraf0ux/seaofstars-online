using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline.Scripted;

namespace SeaOfStarsOnline.Tests;

/// <summary>
/// Deterministic unit tests for the pure half of the scripted input program: the JSON reader, the
/// scenario parser/validator, the timeline evaluator and the action-name resolver. No game, no
/// Unity, no BepInEx, no timing. Exit code 0 means every test passed.
/// </summary>
internal static class Program
{
    private const string DemoJson = @"{
      ""name"": ""demo"", ""description"": ""demo scenario"", ""startDelay"": 2,
      ""steps"": [
        { ""move"": { ""x"": -1, ""y"": 0 }, ""seconds"": 10 },
        { ""wait"": 1 },
        { ""hold"": [""Interact""], ""seconds"": 0.5 },
        { ""tap"": [""Confirm""] },
        { ""tap"": [""Confirm"", ""Cancel""], ""seconds"": 0.2 },
        { ""move"": { ""x"": 0, ""y"": 1 }, ""seconds"": 2 }
      ]
    }";

    private static int _passed;
    private static readonly List<string> Failures = new();

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--validate") return ValidateFiles(args);

        // JSON reader
        Run("json: parses objects, arrays, strings, numbers and literals", JsonBasics);
        Run("json: reports trailing commas", () => Throws<JsonException>(() => Json.Parse("{\"a\":1,}"), "trailing comma"));
        Run("json: reports trailing commas in arrays", () => Throws<JsonException>(() => Json.Parse("[1,]"), "trailing comma"));
        Run("json: rejects leading zeros", () => Throws<JsonException>(() => Json.Parse("{\"a\":01}"), "leading zero"));
        Run("json: rejects unknown escapes", () => Throws<JsonException>(() => Json.Parse("{\"a\":\"\\q\"}"), "bad escape"));
        Run("json: rejects unquoted keys", () => Throws<JsonException>(() => Json.Parse("{a:1}"), "unquoted key"));
        Run("json: rejects content after the root value", () => Throws<JsonException>(() => Json.Parse("{\"a\":1} x"), "trailing content"));
        Run("json: rejects unterminated arrays", () => Throws<JsonException>(() => Json.Parse("[1,2"), "unterminated array"));
        Run("json: rejects a lone minus", () => Throws<JsonException>(() => Json.Parse("[-]"), "lone minus"));

        // Scenario parsing
        Run("scenario: parses the documented shape", ScenarioShape);
        Run("scenario: clamps move axes into [-1, 1]", ScenarioClamping);
        Run("scenario: accepts a single action string", ScenarioSingleActionString);
        Run("scenario: accepts a wait object", ScenarioWaitObject);
        Run("scenario: dedupes action names case-insensitively", ScenarioActionDedupe);
        Run("scenario: reports an unknown root key", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"extra\":1,\"steps\":[{\"wait\":1}]}"), "unknown root key"));
        Run("scenario: requires steps", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{}"), "missing steps"));
        Run("scenario: requires at least one step", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[]}"), "empty steps"));
        Run("scenario: rejects two actions in one step", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"move\":{\"x\":0},\"seconds\":1,\"hold\":[\"A\"]}]}"), "two actions"));
        Run("scenario: rejects an unknown step key", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"jump\":1}]}"), "unknown step key"));
        Run("scenario: requires a duration for move", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"move\":{\"x\":0}}]}"), "missing seconds"));
        Run("scenario: rejects a zero duration", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"move\":{\"x\":0},\"seconds\":0}]}"), "zero seconds"));
        Run("scenario: rejects a negative startDelay", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"startDelay\":-1,\"steps\":[{\"wait\":1}]}"), "negative startDelay"));
        Run("scenario: rejects duplicate wait durations", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"wait\":1,\"seconds\":2}]}"), "wait plus seconds"));
        Run("scenario: rejects non-string action names", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"tap\":[1]}]}"), "non-string action"));
        Run("scenario: rejects an empty action list", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"hold\":[],\"seconds\":1}]}"), "empty action list"));
        Run("scenario: rejects an empty action name", () => Throws<ScenarioException>(() => ScenarioParser.Parse("{\"steps\":[{\"tap\":[\"  \"]}]}"), "empty action name"));
        Run("scenario: caps distinct action names at 32", ScenarioActionCap);

        // Timeline
        Run("timeline: neutral before the program starts", TimelineBeforeStart);
        Run("timeline: holds a move for 120 s (no 4 s cap)", TimelineLongMove);
        Run("timeline: half-open step boundaries", TimelineBoundaries);
        Run("timeline: tap is a short hold", TimelineTap);
        Run("timeline: finished is neutral", TimelineFinished);
        Run("timeline: reports the step at an instant", TimelineStepAt);

        // Edges
        Run("edges: first step presses when crossed from before the start", EdgesFirstPress);
        Run("edges: added action presses, existing action does not", EdgesAddsAction);
        Run("edges: releases when a held action stops", EdgesRelease);
        Run("edges: a tap inside a long gap still presses and releases", EdgesTapInsideGap);
        Run("edges: back-to-back holds of one action do not re-press", EdgesNoRepeatPress);
        Run("edges: the program end releases what it held", EdgesEndRelease);
        Run("edges: an empty window produces no edges", EdgesEmptyWindow);

        // Action-name resolution
        Run("actions: resolves case-insensitively and reports unknown names", ActionResolution);
        Run("actions: ignores actions the scenario never mentions", ActionResolutionIgnoresOthers);

        Console.WriteLine();
        if (Failures.Count == 0)
        {
            Console.WriteLine($"RESULT: PASS ({_passed}/{_passed})");
            return 0;
        }

        Console.WriteLine($"RESULT: FAIL ({Failures.Count} failed, {_passed} passed)");
        foreach (var failure in Failures) Console.WriteLine("  - " + failure);
        return 1;
    }

    // ---------------------------------------------------------------- JSON

    private static void JsonBasics()
    {
        var root = Json.Parse("{\"a\": [1, -2.5e2, true, false, null, \"x\\u0041\\n\"], \"b\": {}}");
        True(root is JsonObject, "root should be an object");
        var obj = (JsonObject)root;
        Eq(2, obj.Count, "root member count");

        var array = obj.Get("a") as JsonArray;
        True(array is not null, "a should be an array");
        Eq(6, array!.Count, "array length");
        Near(1, ((JsonNumber)array[0]).Value, 0, "1");
        Near(-250, ((JsonNumber)array[1]).Value, 0, "-2.5e2");
        Eq(true, ((JsonBool)array[2]).Value, "true");
        Eq(false, ((JsonBool)array[3]).Value, "false");
        True(array[4] is JsonNull, "null");
        Eq("xA\n", ((JsonString)array[5]).Value, "escaped string");
    }

    // ------------------------------------------------------------ scenarios

    private static void ScenarioShape()
    {
        var scenario = ScenarioParser.Parse(DemoJson);
        Eq("demo", scenario.Name, "name");
        Eq("demo scenario", scenario.Description, "description");
        Near(2, scenario.StartDelay, 0, "startDelay");
        Eq(6, scenario.Steps.Count, "step count");
        Eq(3, scenario.Actions.Count, "action count");
        Eq("Interact", scenario.Actions[0], "action 0");
        Eq("Confirm", scenario.Actions[1], "action 1");
        Eq("Cancel", scenario.Actions[2], "action 2");
        Near(13.85, scenario.TotalSeconds, 1e-9, "total seconds");
        Eq(ScenarioStepKind.Move, scenario.Steps[0].Kind, "step 0 kind");
        Eq(ScenarioStepKind.Wait, scenario.Steps[1].Kind, "step 1 kind");
        Eq(ScenarioStepKind.Hold, scenario.Steps[2].Kind, "step 2 kind");
        Eq(ScenarioStepKind.Tap, scenario.Steps[3].Kind, "step 3 kind");
        Near(Scenario.DefaultTapSeconds, scenario.Steps[3].Seconds, 1e-9, "default tap duration");
        Eq(1, scenario.IndexOfAction("confirm"), "case-insensitive action lookup");
        Eq(-1, scenario.IndexOfAction("nope"), "unknown action lookup");
    }

    private static void ScenarioClamping()
    {
        var scenario = ScenarioParser.Parse("{\"steps\":[{\"move\":{\"x\":-5,\"y\":9},\"seconds\":1}]}");
        Near(-1, scenario.Steps[0].X, 0, "x clamps to -1");
        Near(1, scenario.Steps[0].Y, 0, "y clamps to +1");

        var fractional = ScenarioParser.Parse("{\"steps\":[{\"move\":{\"x\":0.25,\"y\":-0.5},\"seconds\":1}]}");
        Near(0.25, fractional.Steps[0].X, 1e-6, "fractional x survives");
        Near(-0.5, fractional.Steps[0].Y, 1e-6, "fractional y survives");
    }

    private static void ScenarioSingleActionString()
    {
        var scenario = ScenarioParser.Parse("{\"steps\":[{\"hold\":\"Interact\",\"seconds\":1}]}");
        Eq(1, scenario.Actions.Count, "one action");
        Eq(1, scenario.Steps[0].ActionIndices.Count, "step holds one action");
    }

    private static void ScenarioWaitObject()
    {
        var scenario = ScenarioParser.Parse("{\"steps\":[{\"wait\":{\"seconds\":2.5}}]}");
        Eq(ScenarioStepKind.Wait, scenario.Steps[0].Kind, "wait kind");
        Near(2.5, scenario.Steps[0].Seconds, 1e-9, "wait seconds");
    }

    private static void ScenarioActionDedupe()
    {
        var scenario = ScenarioParser.Parse(
            "{\"steps\":[{\"hold\":[\"Interact\",\"interact\"],\"seconds\":1}," +
            "{\"tap\":[\"INTERACT\"]}]}");
        Eq(1, scenario.Actions.Count, "one distinct action");
        Eq(1, scenario.Steps[0].ActionIndices.Count, "duplicate collapsed in step 0");
        Eq(1, scenario.Steps[1].ActionIndices.Count, "same action reused in step 1");
    }

    private static void ScenarioActionCap()
    {
        var names = new List<string>();
        for (var i = 0; i < Scenario.MaxActions + 1; i++) names.Add("\"A" + i + "\"");
        var json = "{\"steps\":[{\"hold\":[" + string.Join(",", names) + "],\"seconds\":1}]}";
        Throws<ScenarioException>(() => ScenarioParser.Parse(json), "more than 32 actions");
    }

    // ------------------------------------------------------------- timeline

    private static void TimelineBeforeStart()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(DemoJson));
        var sample = timeline.Sample(-0.001);
        Near(0, sample.X, 0, "x before start");
        Near(0, sample.Y, 0, "y before start");
        Eq(0u, sample.Held, "nothing held before start");
        Eq(-1, sample.StepIndex, "no step before start");
        Eq(false, sample.Finished, "not finished before start");
    }

    private static void TimelineLongMove()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(
            "{\"steps\":[{\"move\":{\"x\":1,\"y\":-1},\"seconds\":120}]}"));
        var early = timeline.Sample(4.0);
        Near(1, early.X, 0, "x at 4 s");
        var late = timeline.Sample(119.999);
        Near(1, late.X, 0, "x at 119.999 s");
        Near(-1, late.Y, 0, "y at 119.999 s");
        Eq(0, late.StepIndex, "still step 0 at 119.999 s");
    }

    private static void TimelineBoundaries()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(DemoJson));
        Near(-1, timeline.Sample(0).X, 0, "move starts at 0");
        Near(-1, timeline.Sample(9.999).X, 0, "move still held just before 10");
        var wait = timeline.Sample(10.0);
        Near(0, wait.X, 0, "wait starts at exactly 10");
        Eq(1, wait.StepIndex, "step 1 at exactly 10");
        Eq(0u, wait.Held, "nothing held during wait");

        var hold = timeline.Sample(11.0);
        Eq(2, hold.StepIndex, "step 2 at exactly 11");
        Eq(1u << 0, hold.Held, "Interact held");

        var tap = timeline.Sample(11.5);
        Eq(3, tap.StepIndex, "step 3 at exactly 11.5");
        Eq(1u << 1, tap.Held, "Confirm held");

        var both = timeline.Sample(11.65);
        Eq(4, both.StepIndex, "step 4 at exactly 11.65");
        Eq((1u << 1) | (1u << 2), both.Held, "Confirm stays held; Cancel joins");
    }

    private static void TimelineTap()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(
            "{\"steps\":[{\"wait\":2},{\"tap\":[\"Confirm\"]},{\"wait\":2}]}"));
        Eq(1u << 0, timeline.Sample(2.05).Held, "tap held during its short window");
        Eq(0u, timeline.Sample(2.3).Held, "tap released afterwards");
        Eq(0u, timeline.Sample(1.9).Held, "tap not held before it starts");
    }

    private static void TimelineFinished()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(DemoJson));
        var atEnd = timeline.Sample(timeline.TotalSeconds);
        Eq(true, atEnd.Finished, "finished at total");
        Near(0, atEnd.X, 0, "neutral x when finished");
        Eq(0u, atEnd.Held, "nothing held when finished");
        Eq(true, timeline.Sample(timeline.TotalSeconds + 500).Finished, "stays finished");
    }

    private static void TimelineStepAt()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(DemoJson));
        Eq(-1, timeline.StepAt(-1), "before start");
        Eq(0, timeline.StepAt(0), "step 0");
        Eq(5, timeline.StepAt(13.5), "last step");
        Eq(-1, timeline.StepAt(timeline.TotalSeconds), "after the end");
    }

    // ---------------------------------------------------------------- edges

    private static ScenarioTimeline EdgeScenario() => new(ScenarioParser.Parse(
        "{\"steps\":[" +
        "{\"hold\":[\"A\"],\"seconds\":1}," +
        "{\"hold\":[\"A\",\"B\"],\"seconds\":1}," +
        "{\"wait\":1}]}"));

    private static void EdgesFirstPress()
    {
        var timeline = EdgeScenario();
        timeline.EdgesBetween(-1, 0.5, out var pressed, out var released);
        Eq(1u << 0, pressed, "A presses at t=0");
        Eq(0u, released, "nothing releases");
    }

    private static void EdgesAddsAction()
    {
        var timeline = EdgeScenario();
        timeline.EdgesBetween(0.5, 1.5, out var pressed, out var released);
        Eq(1u << 1, pressed, "only B presses at t=1");
        Eq(0u, released, "A stays held");
    }

    private static void EdgesRelease()
    {
        var timeline = EdgeScenario();
        timeline.EdgesBetween(1.5, 2.5, out var pressed, out var released);
        Eq(0u, pressed, "nothing presses");
        Eq((1u << 0) | (1u << 1), released, "A and B release at t=2");

        // Half-open: a window starting exactly on the boundary does not re-report it.
        timeline.EdgesBetween(2.0, 2.5, out pressed, out released);
        Eq(0u, pressed, "no press in a window that starts on the boundary");
        Eq(0u, released, "no release in a window that starts on the boundary");
    }

    private static void EdgesTapInsideGap()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(
            "{\"steps\":[{\"wait\":2},{\"tap\":[\"Confirm\"]},{\"wait\":2}]}"));
        // A 0.15 s tap entirely inside one sampling gap still yields both edges.
        timeline.EdgesBetween(0, 5, out var pressed, out var released);
        Eq(1u << 0, pressed, "tap press survives a long frame");
        Eq(1u << 0, released, "tap release survives a long frame");
    }

    private static void EdgesNoRepeatPress()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(
            "{\"steps\":[{\"hold\":[\"A\"],\"seconds\":1},{\"hold\":[\"A\"],\"seconds\":1}]}"));
        timeline.EdgesBetween(0.5, 1.5, out var pressed, out var released);
        Eq(0u, pressed, "A is not pressed twice");
        Eq(0u, released, "A is not released between the two holds");
    }

    private static void EdgesEndRelease()
    {
        var timeline = new ScenarioTimeline(ScenarioParser.Parse(
            "{\"steps\":[{\"hold\":[\"Interact\"],\"seconds\":1}]}"));
        timeline.EdgesBetween(0.5, 1.0, out var pressed, out var released);
        Eq(0u, pressed, "no new press at the end");
        Eq(1u << 0, released, "the last step's action releases at the end");
    }

    private static void EdgesEmptyWindow()
    {
        var timeline = EdgeScenario();
        timeline.EdgesBetween(0.5, 0.5, out var pressed, out var released);
        Eq(0u, pressed, "no press in an empty window");
        Eq(0u, released, "no release in an empty window");
        timeline.EdgesBetween(1.5, 0.5, out pressed, out released);
        Eq(0u, pressed, "no press in a reversed window");
        Eq(0u, released, "no release in a reversed window");
    }

    // ------------------------------------------------------------ action map

    private static void ActionResolution()
    {
        var map = ActionNames.Resolve(
            new[] { "interact", "Confirm", "Nope" },
            new[] { "Interact", "Confirm", "Cancel" });

        Eq(2, map.ResolvedCount, "resolved count");
        Eq(1, map.Unknown.Count, "unknown count");
        Eq("Nope", map.Unknown[0], "unknown name");

        True(map.TryGetIndex("Interact", out var interact) && interact == 0, "Interact -> 0");
        True(map.TryGetIndex("interact", out var lower) && lower == 0, "lookup is case-insensitive");
        True(map.TryGetIndex("Confirm", out var confirm) && confirm == 1, "Confirm -> 1");
        True(!map.TryGetIndex("Cancel", out _), "Cancel is not in the scenario");
        True(!map.TryGetIndex("", out _), "empty name resolves to nothing");
        True(!map.TryGetIndex(null!, out _), "null name resolves to nothing");
    }

    private static void ActionResolutionIgnoresOthers()
    {
        var map = ActionNames.Resolve(new[] { "Jump" }, new[] { "jump", "Jump", "Interact" });
        Eq(1, map.ResolvedCount, "one resolved");
        Eq(0, map.Unknown.Count, "no unknown");
        True(map.TryGetIndex("Jump", out var index) && index == 0, "Jump -> 0");
    }

    // ------------------------------------------------------------- harness

    /// <summary>Parses scenario files without running the game: a runner can check a new file before
    /// launching a copy. Usage: ScriptedInput.Tests --validate &lt;file&gt; [file...]</summary>
    private static int ValidateFiles(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: ScriptedInput.Tests --validate <scenario.json> [more.json...]");
            return 2;
        }

        var ok = true;
        for (var i = 1; i < args.Length; i++)
        {
            try
            {
                var scenario = ScenarioParser.Parse(File.ReadAllText(args[i]));
                Console.WriteLine($"OK   {args[i]}: '{scenario.Name}' {scenario.Steps.Count} steps, " +
                                  $"{scenario.Actions.Count} actions, {scenario.TotalSeconds:F2}s, " +
                                  $"startDelay={scenario.StartDelay:F1}s");
            }
            catch (Exception ex)
            {
                ok = false;
                Console.WriteLine($"FAIL {args[i]}: {ex.Message}");
            }
        }

        return ok ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            Failures.Add(name + ": " + ex.Message);
            Console.WriteLine("FAIL " + name + ": " + ex.Message);
        }
    }

    private static void True(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    private static void Eq(object? expected, object? actual, string what)
    {
        if (!Equals(expected, actual))
            throw new Exception($"{what}: expected <{expected}> but was <{actual}>");
    }

    private static void Near(double expected, double actual, double tolerance, string what)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new Exception($"{what}: expected <{expected}> +/- {tolerance} but was <{actual}>");
    }

    private static void Throws<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new Exception($"{what}: expected {typeof(TException).Name} but got {ex.GetType().Name}: {ex.Message}");
        }

        throw new Exception($"{what}: expected {typeof(TException).Name} but nothing was thrown");
    }
}
