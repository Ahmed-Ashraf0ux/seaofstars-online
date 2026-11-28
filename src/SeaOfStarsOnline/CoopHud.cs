using System;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Minimal Sea of Stars themed in-game co-op overlay (toggle with F8).
/// Shows role (Host / Guest), connection status, peer count, lobby code, and active scene.
/// </summary>
internal static class CoopHud
{
    private static bool _visible = true;
    private static Texture2D? _bgTex;
    private static Texture2D? _borderHostTex;
    private static Texture2D? _borderGuestTex;
    private static GUIStyle? _titleStyle;
    private static GUIStyle? _bodyStyle;

    public static void Toggle() => _visible = !_visible;

    public static void Draw()
    {
        if (!_visible) return;
        var session = GameSync.Session;
        if (session is null || session.Disposed) return;

        try
        {
            EnsureStyles();
            var isHost = session.LocalPlayerIndex == 0;
            var connected = session.Connected;
            var peers = session.Peers.Count;
            var lobby = session.Transport.LobbyId ?? "";
            var scene = LevelTravel.CurrentSceneName ?? "";

            const float w = 276f;
            const float h = 68f;
            var x = Screen.width - w - 14f;
            const float y = 14f;

            var borderTex = isHost ? _borderHostTex : _borderGuestTex;
            if (borderTex is not null)
                GUI.DrawTexture(new Rect(x - 1.5f, y - 1.5f, w + 3f, h + 3f), borderTex);
            if (_bgTex is not null)
                GUI.DrawTexture(new Rect(x, y, w, h), _bgTex);

            var role = isHost ? "HOST · ZALE" : "GUEST · VALERE";
            var status = connected ? $"Connected ({peers + 1}P)" : "Waiting for peer...";
            var lobbyLine = string.IsNullOrEmpty(lobby) ? "Lobby: —" : $"Lobby: {lobby}";

            GUI.Label(new Rect(x + 10f, y + 6f, w - 20f, 20f), $"SEA OF STARS ONLINE  |  {role}", _titleStyle);
            GUI.Label(new Rect(x + 10f, y + 26f, w - 20f, 18f), $"{status}  ·  {scene}", _bodyStyle);
            GUI.Label(new Rect(x + 10f, y + 44f, w - 20f, 18f), $"{lobbyLine}   [F8] Hide", _bodyStyle);
        }
        catch { }
    }

    private static void EnsureStyles()
    {
        if (_bgTex is null)
        {
            _bgTex = MakeTex(new Color(0.035f, 0.051f, 0.122f, 0.88f));         // #090D1F
            _borderHostTex = MakeTex(new Color(0.961f, 0.773f, 0.259f, 0.95f)); // #F5C542 Solstice Gold
            _borderGuestTex = MakeTex(new Color(0.424f, 0.831f, 1.0f, 0.95f));  // #6CD4FF Lunar Cyan
        }
        if (_titleStyle is null)
        {
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = false,
                normal = { textColor = new Color(0.957f, 0.933f, 0.859f, 1f) }  // #F4EEDB Parchment
            };
        }
        if (_bodyStyle is null)
        {
            _bodyStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 10,
                normal = { textColor = new Color(0.541f, 0.588f, 0.722f, 1f) }  // #8A96B8 Astral Slate
            };
        }
    }

    private static Texture2D MakeTex(Color c)
    {
        var tex = new Texture2D(1, 1);
        tex.SetPixel(0, 0, c);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        return tex;
    }
}
