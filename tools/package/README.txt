Sea of Stars Online @VERSION@
=============================

What this is
------------
Online co-op for Sea of Stars, built on the game's own local co-op. Two players, two PCs: the host
keeps the party leader, the guest controls another party member, and each machine sees the other
player's character as a real co-op player. No game files are modified and no game files are included.

Requirements
------------
- Sea of Stars build 2.0.58728 (Unity 2021.3.25f1, IL2CPP), 64-bit Windows 10/11.
  The exact exe this package supports:
    SHA-256 8009B8C8F842E02C12F8576F3B3AEFCADDFC76048FE4D5233F5B5055BF08E427
  Both players must run the same build.
- Steam installed, running and signed in on BOTH PCs. The host must be signed in: it creates the
  lobby. No Spacewar ownership is needed.
- The two Steam accounts must be Steam friends. The host creates a friends-only lobby.

Install
-------
1. Extract this zip to any folder (not inside the game folder).
2. Double-click Install.cmd.
   It finds the Steam install automatically. If it cannot, it asks for the folder that contains
   SeaOfStars.exe.
   It installs BepInEx 6 (pinned build), the plugin and the Steamworks steam_api64.dll, and writes
   steam_appid.txt = 480 in the game folder. No game file is modified.
3. Check the result (optional; reads only, writes nothing):
     powershell -ExecutionPolicy Bypass -File install.ps1 -Verify
   or: install.ps1 -Verify -GameDir "D:\Games\Sea of Stars"

Play
----
Start the game with "Play Host.cmd" or "Play Join.cmd". These start SeaOfStars.exe directly so Steam
initializes the game as AppID 480 (Spacewar); do not start the game through Steam.

Both players:
  - load the SAME save and stand in the same area;
  - keep Steam running and signed in.

Host:
  1. Press F9 in the game.
  2. The lobby id is written to:
       <game folder>\BepInEx\config\seaofstars-online\endpoint.txt
     and to BepInEx\config\seaofstars-online\plugin.log
  3. Send the id to your friend.

Guest:
  1. Put the lobby id in %TEMP%\seaofstars-online\join.txt, or copy it to the clipboard.
  2. Press F10 in the game.

F11 leaves the session. The session keeps running while the game window is not focused.

Troubleshooting
---------------
- No lobby id after F9: Steam is not running or not signed in on the host. Sign in and press F9 again.
- Guest cannot join: the host must have the guest on their Steam friends list (friends-only lobby),
  and the lobby id must come from this run (an exited host invalidates it). See the handshake note
  in KNOWN-ISSUES.md and retry once.
- Game looks unmodded: run install.ps1 -Verify. It names the missing or mismatched piece.
- Logs: <game folder>\BepInEx\config\seaofstars-online\plugin.log

Known issues
------------
Read KNOWN-ISSUES.md before playing. This is early software: the co-op slot and input replication
work; combat, chests/items, map transitions and save transfer do not. One unexplained handshake
failure is listed there with a workaround.

Uninstall
---------
Double-click Uninstall.cmd. It removes the plugin. BepInEx stays installed; delete winhttp.dll and
the BepInEx folder in the game folder to remove that too.

Credits / licenses
------------------
BepInEx 6 (LGPL-2.1), bundled unmodified.
steam_api64.dll from Steamworks.NET standalone 2025.164.1 (Valve's redistributable Steamworks SDK).
The plugin's source is MIT. No game files or assets are included.

The installer and launchers are unsigned command/PowerShell files; Windows SmartScreen may warn.
