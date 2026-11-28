using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using SeaOfStarsOnline.Net;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Full-coop world & economy synchronization layer:
///   80 MsgTod       host -> peers: Time-of-Day sundial hour (TODManager.GetCurrentTime / SetCurrentTime)
///   81 MsgPlate     host -> peers: PressurePlate pressed state
///   82 MsgShopCraft host -> peers: ShopManager.BuyItem & CookingManager.CraftItem mirror
/// Also handles mid-session peer reconnect detection so world state re-syncs cleanly.
/// </summary>
internal static class WorldCoopSync
{
    public const byte MsgTod = 80;
    public const byte MsgPlate = 81;
    public const byte MsgShopCraft = 82;
    public const byte MsgBoatPose = 83;
    public const byte MsgPartyProgress = 84;

    private const byte OpBuy = 1;
    private const byte OpCraft = 2;
    private const int ChannelControl = 1;
    private const int ChannelData = 0;

    private static Session? _session;
    private static bool _isHost;
    private static bool _applyingRemote;
    private static double _nextTodPoll;
    private static double _nextPlatePoll;
    private static double _nextBoatPoll;
    private static double _nextProgressPoll;
    private static float _lastTodSent = -999f;
    private static int _lastPeerCount;
    private static int _lastXpSent = -1;
    private static int _lastLevelSent = -1;
    private static readonly Dictionary<string, bool> HostPlates = new(StringComparer.Ordinal);
    private static string _lastQuizScene = "";
    private static Type? _todManagerType;
    private static bool _todTypeLookedUp;

    public static bool Handles(byte type) => type >= MsgTod && type <= MsgPartyProgress;

    public static void Reset()
    {
        _session = null;
        _isHost = false;
        _applyingRemote = false;
        _lastTodSent = -999f;
        _lastPeerCount = 0;
        HostPlates.Clear();
        _lastQuizScene = "";
    }

    public static void Tick(Session? session, double now)
    {
        if (session is null || session.Disposed)
        {
            if (_session is not null) Reset();
            return;
        }

        _session = session;
        _isHost = session.LocalPlayerIndex == 0;

        // Reconnect detection: when peer count rises after a drop, force-resend current TOD & plates.
        var peers = session.Peers.Count;
        if (_isHost && peers > _lastPeerCount)
        {
            _lastTodSent = -999f;
            HostPlates.Clear();
            Diag.Log($"world: peer joined/reconnected peers={peers}; resyncing TOD & puzzles");
        }
        _lastPeerCount = peers;

        ScanQuizOncePerScene();

        if (!_isHost || !session.Connected) return;

        if (now >= _nextTodPoll)
        {
            _nextTodPoll = now + 0.5;
            PollAndSendTod(session);
        }

        if (now >= _nextPlatePoll)
        {
            _nextPlatePoll = now + 0.25;
            PollAndSendPlates(session);
        }

        if (now >= _nextBoatPoll)
        {
            _nextBoatPoll = now + 0.1;
            PollAndSendBoat(session);
        }

        if (now >= _nextProgressPoll)
        {
            _nextProgressPoll = now + 1.0;
            PollAndSendProgress(session);
        }
    }

    private static void PollAndSendBoat(Session session)
    {
        try
        {
            var bm = Manager<BoatManager>.Instance;
            if (bm is null || !bm.IsInBoatMode) return;
            var boat = bm.BoatInstance;
            if (boat is null) return;
            var t = boat.transform;
            var p = t.position;
            var yaw = t.eulerAngles.y;

            using var ms = new MemoryStream(20);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(p.x);
            w.Write(p.y);
            w.Write(p.z);
            w.Write(yaw);
            BroadcastOn(session, MsgBoatPose, ms.ToArray(), ChannelData, reliable: false);
        }
        catch { }
    }

    private static void PollAndSendProgress(Session session)
    {
        try
        {
            var csm = Manager<CharacterStatsManager>.Instance;
            var prog = csm?.CurrentPartyProgressData;
            if (prog is null) return;
            var xp = prog.totalXP;
            var lvl = prog.currentLevel;
            if (xp == _lastXpSent && lvl == _lastLevelSent) return;
            _lastXpSent = xp;
            _lastLevelSent = lvl;

            using var ms = new MemoryStream(12);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(xp);
            w.Write(lvl);
            Broadcast(session, MsgPartyProgress, ms.ToArray());
            Diag.Log($"world: progress out level={lvl} xp={xp}");
        }
        catch { }
    }

    private static void ScanQuizOncePerScene()
    {
        var scene = LevelTravel.CurrentSceneName ?? "";
        if (string.IsNullOrEmpty(scene) || scene == _lastQuizScene || scene == "TitleScreen" || scene == "InitialScene" || scene == "Empty")
            return;
        _lastQuizScene = scene;
        try
        {
            var quizzes = UnityEngine.Object.FindObjectsOfType<QuizMiniGame>();
            if (quizzes is not null && quizzes.Length > 0)
            {
                for (var i = 0; i < quizzes.Length; i++)
                {
                    var q = quizzes[i];
                    if (q is null) continue;
                    var p = q.transform.position;
                    Diag.Log($"world: QuizMiniGame found scene='{scene}' name='{q.name}' pos=({p.x:F2},{p.y:F2},{p.z:F2})");
                }
            }
        }
        catch { }
    }

    private static object? GetTodManagerInstance()
    {
        if (!_todTypeLookedUp)
        {
            _todTypeLookedUp = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    foreach (var t in asm.GetTypes())
                    {
                        if (t.Name == "TODManager") { _todManagerType = t; break; }
                    }
                }
                catch { }
                if (_todManagerType is not null) break;
            }
        }
        if (_todManagerType is null) return null;
        try
        {
            var prop = _todManagerType.GetProperty("Instance", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy);
            return prop?.GetValue(null);
        }
        catch { return null; }
    }

    private static void PollAndSendTod(Session session)
    {
        try
        {
            var tod = GetTodManagerInstance();
            if (tod is null) return;
            var ctrlProp = tod.GetType().GetProperty("controller");
            if (ctrlProp?.GetValue(tod) is null) return;
            var getMethod = tod.GetType().GetMethod("GetCurrentTime");
            if (getMethod is null) return;
            var current = Convert.ToSingle(getMethod.Invoke(tod, null));
            if (Math.Abs(current - _lastTodSent) < 0.05f) return;
            _lastTodSent = current;

            using var ms = new MemoryStream(8);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(current);
            Broadcast(session, MsgTod, ms.ToArray());
        }
        catch { }
    }

    private static void PollAndSendPlates(Session session)
    {
        try
        {
            var plates = UnityEngine.Object.FindObjectsOfType<PressurePlate>();
            if (plates is null) return;
            for (var i = 0; i < plates.Length; i++)
            {
                var plate = plates[i];
                if (plate is null) continue;
                var key = PlateKey(plate);
                var pressed = false;
                try { pressed = plate.IsPressed(); } catch { continue; }
                if (!HostPlates.TryGetValue(key, out var prev))
                {
                    HostPlates[key] = pressed;
                    continue;
                }
                if (prev == pressed) continue;
                HostPlates[key] = pressed;

                using var ms = new MemoryStream(64);
                using var w = new BinaryWriter(ms, Encoding.UTF8);
                WriteString(w, key);
                w.Write(pressed);
                Broadcast(session, MsgPlate, ms.ToArray());
                Diag.Log($"world: plate out id='{key}' pressed={pressed}");
            }
        }
        catch { }
    }

    public static void OnHostBuyItem(InventoryItemReference itemRef, int quantity)
    {
        if (!_isHost || _applyingRemote || _session is null || !_session.Connected) return;
        try
        {
            var guid = itemRef?.itemGuid ?? "";
            if (string.IsNullOrEmpty(guid)) return;
            using var ms = new MemoryStream(64);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(OpBuy);
            WriteString(w, guid);
            w.Write(quantity);
            Broadcast(_session, MsgShopCraft, ms.ToArray());
            Diag.Log($"world: shop buy out item='{guid}' qty={quantity}");
        }
        catch { }
    }

    public static void OnHostCraftItem(InventoryItemReference itemRef)
    {
        if (!_isHost || _applyingRemote || _session is null || !_session.Connected) return;
        try
        {
            var guid = itemRef?.itemGuid ?? "";
            if (string.IsNullOrEmpty(guid)) return;
            using var ms = new MemoryStream(64);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(OpCraft);
            WriteString(w, guid);
            w.Write(1);
            Broadcast(_session, MsgShopCraft, ms.ToArray());
            Diag.Log($"world: cook craft out item='{guid}'");
        }
        catch { }
    }

    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        if (!Handles(type)) return false;
        if (_isHost) return true;

        try
        {
            switch (type)
            {
                case MsgTod:
                {
                    var hour = r.ReadSingle();
                    var tod = GetTodManagerInstance();
                    if (tod is not null)
                    {
                        var ctrlProp = tod.GetType().GetProperty("controller");
                        if (ctrlProp?.GetValue(tod) is not null)
                        {
                            var getMethod = tod.GetType().GetMethod("GetCurrentTime");
                            var setMethod = tod.GetType().GetMethod("SetCurrentTime", new[] { typeof(float), typeof(bool) });
                            if (getMethod is not null && setMethod is not null)
                            {
                                var cur = Convert.ToSingle(getMethod.Invoke(tod, null));
                                if (Math.Abs(cur - hour) >= 0.05f)
                                    setMethod.Invoke(tod, new object[] { hour, true });
                            }
                        }
                    }
                    break;
                }
                case MsgPlate:
                {
                    var key = ReadString(r);
                    var pressed = r.ReadBoolean();
                    var plates = UnityEngine.Object.FindObjectsOfType<PressurePlate>();
                    if (plates is not null)
                    {
                        for (var i = 0; i < plates.Length; i++)
                        {
                            var p = plates[i];
                            if (p is null || !string.Equals(PlateKey(p), key, StringComparison.Ordinal)) continue;
                            try
                            {
                                var sw = p.toggleGPISwitch;
                                if (sw is not null)
                                {
                                    var gpi = sw.GetComponent<GPIState>();
                                    if (gpi is not null) gpi.LoadGPIState(false);
                                }
                            }
                            catch { }
                            Diag.Log($"world: plate in id='{key}' pressed={pressed}");
                            break;
                        }
                    }
                    break;
                }
                case MsgShopCraft:
                {
                    var op = r.ReadByte();
                    var guid = ReadString(r);
                    var qty = r.ReadInt32();
                    _applyingRemote = true;
                    try
                    {
                        var itemRef = new InventoryItemReference(guid);
                        if (op == OpBuy)
                        {
                            Manager<ShopManager>.Instance?.BuyItem(itemRef, qty);
                            Diag.Log($"world: shop buy in item='{guid}' qty={qty}");
                        }
                        else if (op == OpCraft)
                        {
                            Manager<CookingManager>.Instance?.CraftItem(itemRef);
                            Diag.Log($"world: cook craft in item='{guid}'");
                        }
                    }
                    finally
                    {
                        _applyingRemote = false;
                    }
                    break;
                }
                case MsgBoatPose:
                {
                    var bx = r.ReadSingle();
                    var by = r.ReadSingle();
                    var bz = r.ReadSingle();
                    var yaw = r.ReadSingle();
                    var bm = Manager<BoatManager>.Instance;
                    var boat = bm?.BoatInstance;
                    if (bm is not null && bm.IsInBoatMode && boat is not null)
                    {
                        var t = boat.transform;
                        t.position = Vector3.Lerp(t.position, new Vector3(bx, by, bz), 0.5f);
                        var e = t.eulerAngles;
                        t.eulerAngles = new Vector3(e.x, yaw, e.z);
                    }
                    break;
                }
                case MsgPartyProgress:
                {
                    var xp = r.ReadInt32();
                    var lvl = r.ReadInt32();
                    var prog = Manager<CharacterStatsManager>.Instance?.CurrentPartyProgressData;
                    if (prog is not null)
                    {
                        prog.totalXP = xp;
                        prog.currentLevel = lvl;
                        Diag.Log($"world: progress in level={lvl} xp={xp}");
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"world: handle type={type} failed: {Diag.Describe(ex)}");
        }
        return true;
    }

    private static string PlateKey(PressurePlate plate)
    {
        try
        {
            var gpi = plate.GetComponent<GPIState>();
            if (gpi?.uniqueId is not null && !string.IsNullOrEmpty(gpi.uniqueId.guid))
                return gpi.uniqueId.guid;
        }
        catch { }
        try
        {
            var p = plate.transform.position;
            return $"{plate.name}@{p.x:F1},{p.y:F1},{p.z:F1}";
        }
        catch { return "?"; }
    }

    private static void Broadcast(Session session, byte type, byte[] body) =>
        BroadcastOn(session, type, body, ChannelControl, reliable: true);

    private static void BroadcastOn(Session session, byte type, byte[] body, byte channel, bool reliable)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = (byte)'S';
        frame[1] = Session.ProtocolVersion;
        frame[2] = type;
        Buffer.BlockCopy(body, 0, frame, 3, body.Length);
        foreach (var peer in session.Peers)
        {
            if (peer.Connected)
                session.Transport.Send(peer.Id, channel, reliable: reliable, frame);
        }
    }

    private static void WriteString(BinaryWriter w, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static string ReadString(BinaryReader r)
    {
        var len = r.ReadUInt16();
        return len == 0 ? "" : Encoding.UTF8.GetString(r.ReadBytes(len));
    }
}

[HarmonyPatch(typeof(ShopManager), nameof(ShopManager.BuyItem), new[] { typeof(InventoryItemReference), typeof(int) })]
internal static class WorldShopBuyPatch
{
    [HarmonyPostfix]
    private static void Postfix(InventoryItemReference itemReference, int quantity)
    {
        try { WorldCoopSync.OnHostBuyItem(itemReference, quantity); } catch { }
    }
}

[HarmonyPatch(typeof(CookingManager), nameof(CookingManager.CraftItem), new[] { typeof(InventoryItemReference) })]
internal static class WorldCookCraftPatch
{
    [HarmonyPostfix]
    private static void Postfix(InventoryItemReference cookingItemReference)
    {
        try { WorldCoopSync.OnHostCraftItem(cookingItemReference); } catch { }
    }
}
