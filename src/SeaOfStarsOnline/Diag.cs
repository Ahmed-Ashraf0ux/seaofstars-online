using System;
using System.IO;
using System.Text;
using BepInEx;

namespace SeaOfStarsOnline;

/// <summary>
/// Append-only log next to the BepInEx config folder. BepInEx' own disk log can be silent when
/// the chainloader is configured with UnityLogListening=false, so this is the ground truth for
/// what the plugin did in a copy that exits early.
/// </summary>
internal static class Diag
{
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _disabled;

    public static string? Path => _path;

    public static void Init()
    {
        try
        {
            var dir = System.IO.Path.Combine(Paths.ConfigPath, "seaofstars-online");
            Directory.CreateDirectory(dir);
            _path = System.IO.Path.Combine(dir, "plugin.log");
            File.WriteAllText(_path, "", Encoding.UTF8);
            _disabled = Environment.GetEnvironmentVariable("SOSO_DIAG") == "0";
            Log($"start pid={Environment.ProcessId} at {DateTime.UtcNow:O}");
        }
        catch
        {
            _disabled = true;
        }
    }

    public static void Log(string message)
    {
        if (_disabled || _path is null) return;
        try
        {
            lock (Gate)
            {
                File.AppendAllText(_path, $"{DateTime.UtcNow:HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            _disabled = true;
        }
    }

    public static string Describe(Exception ex) =>
        ex.GetType().Name + ": " + ex.Message + (ex.InnerException is null ? "" : " <- " + Describe(ex.InnerException));

    /// <summary>Bounded full exception text for one-line plugin logs: type, message, target
    /// site, first stack frame, and the inner chain, truncated to <paramref name="maxLen"/>
    /// so a single failing Harmony patch cannot flood the log.</summary>
    public static string FullError(Exception ex, int maxLen = 600)
    {
        try
        {
            var parts = new System.Collections.Generic.List<string>();
            for (var cur = ex; cur is not null; cur = cur.InnerException)
            {
                var s = cur.GetType().Name + ": " + (cur.Message ?? "");
                var st = cur.StackTrace;
                if (!string.IsNullOrEmpty(st))
                {
                    var line = st.Split('\n')[0].Trim();
                    if (line.Length > 0) s += " @ " + line;
                }
                parts.Add(s);
                if (parts.Count >= 4) break;
            }
            var text = string.Join(" <- ", parts);
            return text.Length <= maxLen ? text : text.Substring(0, maxLen) + "…";
        }
        catch { return ex.GetType().Name; }
    }
}
