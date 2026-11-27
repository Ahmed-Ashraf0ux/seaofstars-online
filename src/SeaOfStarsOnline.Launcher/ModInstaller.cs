using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SeaOfStarsOnline.Launcher;

internal sealed record InstallCheckResult(bool IsValidGameDir, bool IsModInstalled, bool IsUpToDate, string Summary);

internal static class ModInstaller
{
    private const string BepInExZipName = "BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip";
    private const string BepInExZipSha = "616EC7EB06CF11B2A0000E8FCEF04D1B12BB58E84A2E0BDAC9523234FC193CEB";
    private const string BepInExUrl = "https://github.com/BepInEx/BepInEx/releases/download/v6.0.0-pre.2/BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip";

    public static string PackageRoot
    {
        get
        {
            var baseDir = AppContext.BaseDirectory;
            if (File.Exists(Path.Combine(baseDir, "plugin", "SeaOfStarsOnline.dll")))
                return baseDir;
            // Dev fallback: walk up from bin/Release/net6.0-windows
            var dir = new DirectoryInfo(baseDir);
            for (var i = 0; i < 6 && dir is not null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "plugin", "SeaOfStarsOnline.dll")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return baseDir;
        }
    }

    public static string? DetectSeaOfStarsDir()
    {
        var recorded = Path.Combine(PackageRoot, "install-location.txt");
        if (File.Exists(recorded))
        {
            var saved = File.ReadAllText(recorded).Trim();
            if (IsValidGameFolder(saved)) return saved;
        }

        var roots = new List<string>();
        foreach (var (hive, sub) in new[]
        {
            (RegistryHive.CurrentUser, @"Software\Valve\Steam"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam"),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(sub);
                if (key is null) continue;
                foreach (var name in new[] { "SteamPath", "InstallPath" })
                {
                    var v = key.GetValue(name) as string;
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        var norm = v.Replace('/', '\\');
                        if (!roots.Contains(norm, StringComparer.OrdinalIgnoreCase)) roots.Add(norm);
                    }
                }
            }
            catch { }
        }

        var libs = new List<string>();
        foreach (var root in roots)
        {
            if (!libs.Contains(root, StringComparer.OrdinalIgnoreCase)) libs.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                var text = File.ReadAllText(vdf);
                foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                {
                    var lib = m.Groups[1].Value.Replace("\\\\", "\\").Replace('/', '\\');
                    if (!libs.Contains(lib, StringComparer.OrdinalIgnoreCase)) libs.Add(lib);
                }
            }
            catch { }
        }

        libs.Add(@"C:\Program Files (x86)\Steam");
        foreach (var lib in libs)
        {
            var candidate = Path.Combine(lib, "steamapps", "common", "Sea of Stars");
            if (IsValidGameFolder(candidate)) return candidate;
        }

        return null;
    }

    public static bool IsValidGameFolder(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "SeaOfStars.exe"));

    public static InstallCheckResult Check(string? gameDir)
    {
        if (!IsValidGameFolder(gameDir))
            return new InstallCheckResult(false, false, false, "Select the folder containing SeaOfStars.exe");

        var dir = gameDir!;
        var hasBep = File.Exists(Path.Combine(dir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"))
                     && File.Exists(Path.Combine(dir, "winhttp.dll"));
        var installedDll = Path.Combine(dir, "BepInEx", "plugins", "SeaOfStarsOnline", "SeaOfStarsOnline.dll");
        var installedNative = Path.Combine(dir, "BepInEx", "plugins", "SeaOfStarsOnline", "native", "steam_api64.dll");
        var hasMod = hasBep && File.Exists(installedDll) && File.Exists(installedNative);

        var pkgDll = Path.Combine(PackageRoot, "plugin", "SeaOfStarsOnline.dll");
        var upToDate = hasMod && File.Exists(pkgDll) && Sha256(installedDll) == Sha256(pkgDll);

        if (upToDate)
            return new InstallCheckResult(true, true, true, "Mod installed and up to date");
        if (hasMod)
            return new InstallCheckResult(true, true, false, "Update ready — will auto-update");
        return new InstallCheckResult(true, false, false, "Ready to auto-install BepInEx + mod");
    }

    public static async Task InstallAsync(string gameDir, Action<string> reportStatus)
    {
        if (!IsValidGameFolder(gameDir))
            throw new InvalidOperationException("SeaOfStars.exe was not found in the selected folder.");

        var pkgDll = Path.Combine(PackageRoot, "plugin", "SeaOfStarsOnline.dll");
        var pkgNative = Path.Combine(PackageRoot, "plugin", "native", "steam_api64.dll");
        if (!File.Exists(pkgDll) || !File.Exists(pkgNative))
            throw new FileNotFoundException("Mod package files (plugin/SeaOfStarsOnline.dll) are missing next to the launcher.");

        // 1. BepInEx 6 IL2CPP if missing
        var coreDll = Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll");
        if (!File.Exists(coreDll) || !File.Exists(Path.Combine(gameDir, "winhttp.dll")))
        {
            var zipPath = FindLocalBepInExZip();
            if (zipPath is null)
            {
                zipPath = Path.Combine(Path.GetTempPath(), BepInExZipName);
                if (!File.Exists(zipPath) || Sha256(zipPath) != BepInExZipSha)
                {
                    reportStatus("Downloading BepInEx 6 (IL2CPP)...");
                    using var http = new HttpClient();
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("SeaOfStarsOnline-Launcher/0.1");
                    var bytes = await http.GetByteArrayAsync(BepInExUrl);
                    await File.WriteAllBytesAsync(zipPath, bytes);
                }
            }

            if (Sha256(zipPath) != BepInExZipSha)
                throw new InvalidDataException("BepInEx archive checksum mismatch.");

            reportStatus("Extracting BepInEx 6...");
            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, gameDir, overwriteFiles: true));
        }

        // 2. Copy mod DLL + native steam_api64.dll
        reportStatus("Installing Sea of Stars Online mod...");
        var pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", "SeaOfStarsOnline");
        var nativeDir = Path.Combine(pluginDir, "native");
        Directory.CreateDirectory(nativeDir);
        File.Copy(pkgDll, Path.Combine(pluginDir, "SeaOfStarsOnline.dll"), overwrite: true);
        File.Copy(pkgNative, Path.Combine(nativeDir, "steam_api64.dll"), overwrite: true);

        // 3. Spacewar AppID (480) for Steamworks P2P
        File.WriteAllText(Path.Combine(gameDir, "steam_appid.txt"), "480", Encoding.ASCII);

        // 4. BepInEx.cfg UnityLogListening = false (required for IL2CPP stability)
        var configDir = Path.Combine(gameDir, "BepInEx", "config");
        Directory.CreateDirectory(configDir);
        var cfgPath = Path.Combine(configDir, "BepInEx.cfg");
        if (File.Exists(cfgPath))
        {
            var lines = File.ReadAllLines(cfgPath).ToList();
            var patched = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (Regex.IsMatch(lines[i], @"^\s*UnityLogListening\s*="))
                {
                    lines[i] = "UnityLogListening = false";
                    patched = true;
                }
            }
            if (!patched)
            {
                lines.Add("");
                lines.Add("[Logging]");
                lines.Add("UnityLogListening = false");
            }
            File.WriteAllLines(cfgPath, lines, Encoding.UTF8);
        }
        else
        {
            File.WriteAllText(cfgPath, "[Logging]\r\n\r\nUnityLogListening = false\r\n", Encoding.UTF8);
        }

        // 5. Remember install folder (best effort)
        try
        {
            File.WriteAllText(Path.Combine(PackageRoot, "install-location.txt"), gameDir, Encoding.UTF8);
        }
        catch { }

        reportStatus("Mod installed and ready.");
    }

    private static string? FindLocalBepInExZip()
    {
        foreach (var candidate in new[]
        {
            Path.Combine(PackageRoot, BepInExZipName),
            Path.Combine(PackageRoot, "bepinex.zip"),
            Path.Combine(PackageRoot, "tools", BepInExZipName),
            Path.Combine(PackageRoot, "tools", "bepinex.zip"),
        })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }
}
