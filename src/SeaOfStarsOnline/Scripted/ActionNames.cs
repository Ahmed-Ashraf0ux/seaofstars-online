using System;
using System.Collections.Generic;

namespace SeaOfStarsOnline.Scripted;

/// <summary>
/// Maps the action names a scenario was written with onto the action names the game's Rewired
/// mapping actually has. Matching is case-insensitive, but the map keys keep Rewired's own casing:
/// the runtime queries with the name Rewired hands it, so the scenario's spelling never has to be
/// byte-identical. Names with no match are reported instead of dropped, which is how a runner
/// discovers that it guessed an action name wrong.
/// </summary>
internal sealed class ActionNameMap
{
    private readonly Dictionary<string, int> _byAvailableName;

    internal ActionNameMap(Dictionary<string, int> byAvailableName, IReadOnlyList<string> unknown, int resolvedCount)
    {
        _byAvailableName = byAvailableName;
        Unknown = unknown;
        ResolvedCount = resolvedCount;
    }

    public IReadOnlyList<string> Unknown { get; }
    public int ResolvedCount { get; }

    /// <summary>Scenario action index for a name as Rewired spells it, or false when this scenario
    /// never addresses that action.</summary>
    public bool TryGetIndex(string availableName, out int index)
    {
        index = -1;
        return !string.IsNullOrEmpty(availableName) && _byAvailableName.TryGetValue(availableName, out index);
    }
}

internal static class ActionNames
{
    /// <summary>Resolves every scenario action name against the supplied available names. The first
    /// available name that matches case-insensitively wins; one available name never maps to two
    /// scenario actions because the parser already deduplicated the scenario's list.</summary>
    public static ActionNameMap Resolve(
        IReadOnlyList<string> scenarioNames,
        IReadOnlyList<string> availableNames)
    {
        if (scenarioNames is null) throw new ArgumentNullException(nameof(scenarioNames));
        if (availableNames is null) throw new ArgumentNullException(nameof(availableNames));

        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        var resolved = 0;

        for (var scenarioIndex = 0; scenarioIndex < scenarioNames.Count; scenarioIndex++)
        {
            var wanted = scenarioNames[scenarioIndex];
            string? match = null;
            for (var i = 0; i < availableNames.Count; i++)
            {
                var candidate = availableNames[i];
                if (string.IsNullOrEmpty(candidate)) continue;
                if (!string.Equals(candidate, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                match = candidate;
                break;
            }

            if (match is null)
            {
                unknown.Add(wanted);
                continue;
            }

            resolved++;
            // Keep the first Rewired spelling if the mapping contains case-variant duplicates.
            if (!map.ContainsKey(match)) map[match] = scenarioIndex;
        }

        return new ActionNameMap(map, unknown, resolved);
    }
}
