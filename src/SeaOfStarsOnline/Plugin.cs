using System;
using System.Linq;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SeaOfStarsOnline.Net;
using UnityEngine;

namespace SeaOfStarsOnline;

[BepInPlugin(Guid, "Sea of Stars Online", "0.1.0")]
public sealed class Plugin : BasePlugin
{
    public const string Guid = "seaofstars.online";
    public const string DefaultLobbyKey = "soso1";

    internal static ManualLogSource Logx = null!;
    internal static Plugin Instance = null!;

    private static bool _hostRequested;
    private static string? _joinRequested;
    private static bool _bootstrapped;
    private static int _loadSlot = -1;
    private static int _playerIndex;
    private static string _endpointLobby = "\0";
    private static double _nextLoadAttempt;

    public override void Load()
    {
        Instance = this;
        Logx = Log;
        Diag.Init();
        Diag.Log($"Load() build={typeof(Plugin).Assembly.GetName().Version} pid={Environment.ProcessId}");
        var protocolVersion = SeaOfStarsOnline.Session.ProtocolVersion;
        Diag.Log($"plugin: protocol={protocolVersion} build={typeof(Plugin).Assembly.GetName().Version}");

        // The playbook's install rule: Steam only treats this process as Spacewar if the app id file
        // says 480. The installer writes it too; this covers a manual copy.
        EnsureAppIdFile();

        // Unity stops calling Update when the window loses focus and runInBackground is false; a
        // network peer must keep its session alive while the player alt-tabs or is in another copy.
        try { Application.runInBackground = true; } catch (Exception ex) { Diag.Log("runInBackground failed: " + Diag.Describe(ex)); }

        // Test mode: the game's saved screen state is native 1920x1080, which covers the screen and
        // looks fullscreen. Lab runs force a small windowed surface before the first frame.
        if (Environment.GetEnvironmentVariable("SOSO_TEST_WINDOW") == "1")
        {
            try
            {
                Screen.fullScreenMode = FullScreenMode.Windowed;
                Screen.fullScreen = false;
                Screen.SetResolution(1024, 576, FullScreenMode.Windowed);
                Diag.Log($"window: forced windowed {Screen.width}x{Screen.height} mode={Screen.fullScreenMode}");
            }
            catch (Exception ex)
            {
                Diag.Log("window: forcing windowed failed: " + Diag.Describe(ex));
            }
        }

        try
        {
            HarmonyTypeGuards.Verify();
            var harmony = new Harmony(Guid);
            harmony.PatchAll(typeof(TickHook).Assembly);
            var applied = harmony.GetPatchedMethods().Count();
            Diag.Log($"harmony: applied {applied} patches");
            if (!HarmonyTypeGuards.InputPatchesPresent(harmony))
                Diag.Log("harmony: INPUT PATCHES MISSING — co-op input will not work");
        }
        catch (Exception ex)
        {
            // One greppable line: every gate script fails fast on it instead of printing RESULT.
            Diag.Log("harmony: PATCHALL FAILED " + ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            AddComponent<Ticker>();
            Diag.Log("AddComponent<Ticker> ok");
        }
        catch (Exception ex)
        {
            Diag.Log("AddComponent<Ticker> failed, relying on the Harmony tick: " + Diag.Describe(ex));
        }

        ParseEnvironment();
    }

    private static void ParseEnvironment()
    {
        if (Environment.GetEnvironmentVariable("SOSO_HOST") == "1") _hostRequested = true;
        var join = Environment.GetEnvironmentVariable("SOSO_JOIN");
        if (!string.IsNullOrWhiteSpace(join)) _joinRequested = join.Trim();
        if (int.TryParse(Environment.GetEnvironmentVariable("SOSO_LOAD_SLOT"), out var slot)) _loadSlot = slot;
        if (int.TryParse(Environment.GetEnvironmentVariable("SOSO_PLAYER_INDEX"), out var index)) _playerIndex = index;
    }

    /// <summary>Test hook: presses Continue the way the title screen does, without any keyboard
    /// input, so lab copies can run minimized. Returns true once the request has been issued.</summary>
    internal static bool TryHeadlessLoad(double now)
    {
        if (_loadSlot < 0 || now < _nextLoadAttempt) return false;
        _nextLoadAttempt = now + 1.0;
        try
        {
            var title = UnityEngine.Object.FindObjectOfType<TitleScreen>();
            if (title is null) return false;

            // SOSO_LOAD_SLOT only gates this headless Continue press; it does NOT select a slot.
            // SaveManager.LoadSaveSlot(n) from the title screen was tried on 2026-11-20 and the
            // game stayed on TitleScreen, so that branch was removed. To run a specific save,
            // serve its file as slot 0 (docs/headless-lab.md, "Loading a specific save slot").
            title.OnContinue();
            Diag.Log($"auto: TitleScreen.OnContinue() requested (slot preference {_loadSlot})");
            _loadSlot = -1;
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("auto: OnContinue failed: " + Diag.Describe(ex));
            return false;
        }
    }

    /// <summary>Called from the main-thread tick once the game is past its first frames.</summary>
    internal static void BootOnce()
    {
        if (_bootstrapped) return;
        _bootstrapped = true;

        if (_hostRequested)
        {
            _hostRequested = false;
            Diag.Log("auto: hosting from SOSO_HOST");
            StartHosting();
        }
        else if (_joinRequested is not null)
        {
            var id = _joinRequested;
            _joinRequested = null;
            Diag.Log($"auto: joining '{id}' from SOSO_JOIN");
            StartJoining(id);
        }
    }

    /// <summary>Rewrites the endpoint file when the lobby id changes: hosting completes a frame or
    /// two after the session starts, so the first write has no id yet.</summary>
    internal static void RefreshEndpoint()
    {
        var session = GameSync.Session;
        if (session is null) return;
        var lobby = session.Transport.LobbyId ?? "";
        if (lobby == _endpointLobby) return;
        _endpointLobby = lobby;
        WriteEndpoint(session.Transport, session);
    }

    public static bool StartHosting()
    {
        if (GameSync.Session is not null) return false;
        try
        {
            ITransport transport = CreateTransport();
            if (!transport.Host(DefaultLobbyKey))
            {
                Diag.Log("host failed: " + transport.Status);
                transport.Dispose();
                return false;
            }

            Attach(transport);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("host threw: " + Diag.Describe(ex));
            return false;
        }
    }

    public static bool StartJoining(string lobbyId)
    {
        if (GameSync.Session is not null) return false;
        try
        {
            ITransport transport = CreateTransport();
            if (!transport.Join(lobbyId))
            {
                Diag.Log("join failed: " + transport.Status);
                transport.Dispose();
                return false;
            }

            Attach(transport);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("join threw: " + Diag.Describe(ex));
            return false;
        }
    }

    private static void Attach(ITransport transport)
    {
        var session = new Session(transport, Environment.MachineName, DefaultLobbyKey)
        {
            LocalPlayerIndex = (byte)_playerIndex
        };
        GameSync.Bind(session);
        WriteEndpoint(transport, session);
        Diag.Log($"session started: kind={transport.Kind} local={transport.LocalId} lobby={transport.LobbyId} status={transport.Status}");
    }

    internal static Session? Session() => GameSync.Session;

    public static void StopSession()
    {
        var session = GameSync.Session;
        if (session is null) return;
        Diag.Log("session stopping");
        GameSync.Unbind();
        ActorSync.Reset();
        StorySync.Reset();
        LevelTravel.Reset();
        SaveTransfer.Reset();
        session.Dispose();
        var endpoint = EndpointPath();
        try { if (File.Exists(endpoint)) File.Delete(endpoint); } catch { /* best effort */ }
    }

    private static ITransport CreateTransport()
    {
        var kind = Environment.GetEnvironmentVariable("SOSO_TRANSPORT") ?? "steam";
        if (string.Equals(kind, "mock", StringComparison.OrdinalIgnoreCase))
        {
            var slot = int.TryParse(Environment.GetEnvironmentVariable("SOSO_SLOT"), out var s) ? s : 1;
            Diag.Log($"transport: mock slot {slot}");
            return new MockTransport(slot, MockTransport.Root());
        }

        var dll = Path.Combine(Paths.PluginPath, "SeaOfStarsOnline", "native", "steam_api64.dll");
        if (!File.Exists(dll))
        {
            // Fall back to the copy next to the plugin dll (BepInEx flattens plugin folders for
            // some loaders, so check both layouts).
            dll = Path.Combine(Paths.PluginPath, "native", "steam_api64.dll");
        }

        if (!File.Exists(dll)) throw new FileNotFoundException("steam_api64.dll not found next to the plugin", dll);

        var steam = Net.SteamApi.TryLoad(dll, out var error);
        if (steam is null) throw new InvalidOperationException("Steam unavailable: " + error);
        Diag.Log($"transport: steam id {steam.LocalSteamId} from {dll}");
        return new Net.SteamTransport(steam, DefaultLobbyKey);
    }

    private static void EnsureAppIdFile()
    {
        try
        {
            var root = Paths.GameRootPath;
            var appId = Path.Combine(root, "steam_appid.txt");
            if (!File.Exists(appId)) File.WriteAllText(appId, "480");
        }
        catch (Exception ex)
        {
            Diag.Log("steam_appid.txt failed: " + Diag.Describe(ex));
        }
    }

    private static string EndpointPath() =>
        Path.Combine(Paths.ConfigPath, "seaofstars-online", "endpoint.txt");

    private static void WriteEndpoint(ITransport transport, Session session)
    {
        try
        {
            var path = EndpointPath();
            var text = $"kind={transport.Kind}\nlocal={transport.LocalId}\nlobby={transport.LobbyId}\n";
            File.WriteAllText(path, text);
        }
        catch (Exception ex)
        {
            Diag.Log("endpoint write failed: " + Diag.Describe(ex));
        }
    }
}

/// <summary>Injected MonoBehaviour; this build's ClassInjector accepts it, so the tick is a normal
/// Unity Update. The Harmony hooks stay as a fallback for builds where it does not.</summary>
public sealed class Ticker : MonoBehaviour
{
    private void Update()
    {
        Tick.Run("mono");
    }

    private void OnGUI()
    {
        CoopHud.Draw();
    }

    private void OnApplicationQuit()
    {
        Plugin.StopSession();
    }
}
