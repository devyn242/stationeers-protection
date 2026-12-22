using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Networking;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Stops players spawning items for free. `thing spawn X` typed in a client's console sends
    /// SpawnDynamicThingMaxStackMessage, which the game's server obeys without any admin, secret or creative check.
    /// Admins (Spawning.AdminSteamIds, General.TrustedSteamIds) may spawn anything; everyone else only the items in
    /// Spawning.AllowedItems, up to Spawning.ItemsPerHour. The server console, SSUI and `serverrun` do not go
    /// through these messages, so they are not affected.
    /// </summary>
    internal static class SpawnGuard
    {
        private static HashSet<ulong> _admins = new HashSet<ulong>();
        private static HashSet<string> _allowed = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<ulong, Queue<float>> _recent = new Dictionary<ulong, Queue<float>>();

        internal static void Reload()
        {
            var admins = new HashSet<ulong>();
            foreach (var s in Plugin.SpawnAdmins.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (ulong.TryParse(s, out var id)) admins.Add(id);
            _admins = admins;
            // Case-sensitive like the game: it looks prefabs up by a hash of the exact name.
            _allowed = new HashSet<string>(Plugin.SpawnAllowedItems.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        }

        /// <summary>True = block. `item` is the prefab name, or null for spawns that are never on the allowed list.</summary>
        internal static bool Block(string what, long hostId, string item)
        {
            if (!Plugin.Enabled.Value || !Plugin.SpawnGuardEnabled.Value) return false;
            ulong actor = Plugin.Actor(hostId);
            // Unknown sender: refused whatever FailOpen says. Nobody loses access to their own things by this.
            if (actor != 0 && (_admins.Contains(actor) || Plugin.IsTrusted(actor))) return false;

            if (actor == 0 || item == null || !_allowed.Contains(item))
                return Plugin.Deny(what + (item != null ? "(" + Clean(item) + ")" : ""), actor, null, 0,
                    "Only basic tools can be spawned on this server (for example: thing spawn ItemCrowbar).");

            int max = Plugin.SpawnItemsPerHour.Value;
            float now = Time.unscaledTime;
            if (!_recent.TryGetValue(actor, out var times)) _recent[actor] = times = new Queue<float>();
            while (times.Count > 0 && now - times.Peek() > 3600f) times.Dequeue();
            if (times.Count >= max)
                return Plugin.Deny(what + "(hourly limit)", actor, null, 0, "You can only spawn " + max + " tools per hour.");
            times.Enqueue(now);
            Plugin.Log.LogInfo("SPAWN allowed: actor=" + actor + " item=" + item);
            return false;
        }

        /// <summary>The name comes from the client: keep it short and on one line in the log.</summary>
        private static string Clean(string s)
        {
            var chars = s.Substring(0, Math.Min(s.Length, 60)).ToCharArray();
            for (int i = 0; i < chars.Length; i++) if (char.IsControl(chars[i])) chars[i] = '?';
            return new string(chars);
        }
    }

    [HarmonyPatch(typeof(SpawnDynamicThingMaxStackMessage), nameof(SpawnDynamicThingMaxStackMessage.Process))]
    internal static class P_SpawnItem
    {
        static bool Prefix(SpawnDynamicThingMaxStackMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !SpawnGuard.Block("Spawn", hostId, __instance.PrefabName ?? "");
        }
    }

    // Creative-menu bundles (item sets). Same missing check, reachable with a modified client.
    [HarmonyPatch(typeof(SpawnSpawnDataMessage), nameof(SpawnSpawnDataMessage.Process))]
    internal static class P_SpawnBundle
    {
        static bool Prefix(long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !SpawnGuard.Block("SpawnBundle", hostId, null);
        }
    }

    // Creates any thing at any position. Nothing in the stock game sends it, so only a modified client would.
    [HarmonyPatch(typeof(ThingSpawnMessage), nameof(ThingSpawnMessage.Process))]
    internal static class P_SpawnThing
    {
        static bool Prefix(long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !SpawnGuard.Block("SpawnThing", hostId, null);
        }
    }
}
