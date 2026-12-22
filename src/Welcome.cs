using System;
using System.Collections.Generic;
using System.IO;
using Assets.Scripts;
using Assets.Scripts.Networking;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Shows the /help popup (welcome version) once per player, a few seconds after they are in the world.
    /// The client sends its ClientReady handshake (-> ClientState.Ready) after its character exists and the world is
    /// loaded. Players already shown are kept, one Steam ID per line, in BepInEx/config/itemprotection.welcomed.txt
    /// (delete a line, or the file, and restart to show it again).
    /// </summary>
    internal static class Welcome
    {
        private const float DelaySeconds = 5f; // let the client's loading screen close first

        private static HashSet<ulong> _shown;
        private static readonly Dictionary<ulong, float> _readySince = new Dictionary<ulong, float>();
        private static float _nextCheck;

        private static string FilePath => Path.Combine(BepInEx.Paths.ConfigPath, "itemprotection.welcomed.txt");

        /// <summary>Called every frame from Plugin.Pulse on the main thread; does its work once a second.</summary>
        internal static void Tick()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 1f;
            // The popup lists the chat commands, so it is pointless when those are off.
            if (!Plugin.Enabled.Value || !Plugin.CommandsEnabled.Value || !Plugin.WelcomePopup.Value || !GameManager.RunSimulation) return;
            if (_shown == null && !Load()) { _nextCheck = Time.unscaledTime + 60f; return; }

            foreach (var c in NetworkBase.Clients)
            {
                if (c == null || !Plugin.IsRealOwner(c.ClientId) || _shown.Contains(c.ClientId)) continue;
                if (c.state != ClientState.Ready) { _readySince.Remove(c.ClientId); continue; }
                if (!_readySince.TryGetValue(c.ClientId, out var since)) { _readySince[c.ClientId] = Time.unscaledTime; continue; }
                if (Time.unscaledTime - since < DelaySeconds) continue;

                _readySince.Remove(c.ClientId);
                if (!Plugin.Popup(c, ChatCommands.HelpText(welcome: true))) continue; // not sent: try again
                _shown.Add(c.ClientId);
                Plugin.Log.LogInfo("WELCOME popup sent to " + c.ClientId);
                try { File.AppendAllText(FilePath, c.ClientId + Environment.NewLine); }
                catch (Exception ex) { Plugin.Log.LogWarning("Could not save " + FilePath + " (the popup will show again after a restart): " + ex.Message); }
            }
        }

        private static bool Load()
        {
            try
            {
                var ids = new HashSet<ulong>();
                if (File.Exists(FilePath))
                    foreach (var line in File.ReadAllLines(FilePath))
                        if (ulong.TryParse(line.Trim(), out var id)) ids.Add(id);
                _shown = ids;
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not read " + FilePath + " (no welcome popups for now): " + ex.Message);
                return false;
            }
        }
    }
}
