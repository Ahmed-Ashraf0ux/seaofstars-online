using System;
using System.Text;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Read-only reconnaissance for Gate D: with SOSO_DUMP_TRIGGERS=1, logs every encounter trigger in
/// the loaded scene (path, position, active/enabled, whether it already carries an Encounter, and
/// its collider radius) plus every live Encounter, once every 10 s. It never enables, moves or
/// starts anything, so it is safe to keep in the build behind the env flag.
/// </summary>
internal static class TriggerDump
{
    private static double _next;
    private static string _lastScene = "";

    public static void Tick(Vector3 localPosition, double now)
    {
        if (Environment.GetEnvironmentVariable("SOSO_DUMP_TRIGGERS") != "1") return;
        if (now < _next) return;
        _next = now + 10.0;
        try
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene != _lastScene)
            {
                _lastScene = scene;
                Diag.Log($"triggers: scene='{scene}' local=({localPosition.x:F1},{localPosition.y:F1},{localPosition.z:F1})");
            }

            var active = UnityEngine.Object.FindObjectsOfType<EncounterTrigger>();
            Diag.Log($"triggers: activeEncounterTriggers={active.Length}");
            for (var i = 0; i < active.Length && i < 40; i++)
            {
                var trigger = active[i];
                if (trigger is null) continue;
                var pos = trigger.transform.position;
                var dist = Vector3.Distance(pos, localPosition);
                var collider = trigger.GetComponent<UnityEngine.Collider>();
                var radius = collider is null ? -1f : SafeRadius(collider);
                Diag.Log($"triggers: [{i}] path='{Path(trigger.transform)}' pos=({pos.x:F1},{pos.y:F1},{pos.z:F1}) dist={dist:F1} " +
                         $"active={trigger.active} enabled={trigger.enabled} hasEncounter={(trigger.encounter is not null)} radius={radius:F2}");
            }

            try
            {
                var triggers = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<EncounterTrigger>());
                Diag.Log($"triggers: loaded(incl inactive)={triggers.Length}");
                for (var i = 0; i < triggers.Length && i < 20; i++)
                {
                    var trigger = triggers[i]?.TryCast<EncounterTrigger>();
                    if (trigger is null) continue;
                    var pos = trigger.transform.position;
                    Diag.Log($"triggers: loaded[{i}] path='{Path(trigger.transform)}' pos=({pos.x:F1},{pos.y:F1},{pos.z:F1}) " +
                             $"active={trigger.active} enabled={trigger.enabled} hasEncounter={(trigger.encounter is not null)} " +
                             $"inScene={(trigger.gameObject.scene.IsValid())}");
                }
            }
            catch (Exception ex)
            {
                Diag.Log("triggers: loaded scan failed: " + Diag.Describe(ex));
            }

            var encounters = UnityEngine.Object.FindObjectsOfType<Encounter>();
            Diag.Log($"triggers: liveEncounters={encounters.Length}");
            for (var i = 0; i < encounters.Length && i < 10; i++)
            {
                var encounter = encounters[i];
                if (encounter is null) continue;
                var pos = encounter.transform.position;
                Diag.Log($"triggers: encounter[{i}] path='{Path(encounter.transform)}' pos=({pos.x:F1},{pos.y:F1},{pos.z:F1}) " +
                         $"dist={Vector3.Distance(pos, localPosition):F1}");
            }
        }
        catch (Exception ex)
        {
            Diag.Log("triggers: dump failed: " + Diag.Describe(ex));
        }
    }

    private static float SafeRadius(UnityEngine.Collider collider)
    {
        try
        {
            var bounds = collider.bounds.extents;
            return Mathf.Max(bounds.x, Mathf.Max(bounds.y, bounds.z));
        }
        catch
        {
            return -1f;
        }
    }

    private static string Path(Transform transform)
    {
        var builder = new StringBuilder(64);
        var current = transform;
        while (current is not null && builder.Length < 120)
        {
            if (builder.Length > 0) builder.Insert(0, '/');
            builder.Insert(0, current.name);
            current = current.parent;
        }

        return builder.ToString();
    }
}
