using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.GridSystem;
using HarmonyLib;
using TerrainSystem;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Moves a spawning player whose start location lies in somebody else's base zone. The start location itself is
    /// swapped before the character is created, so the lander and supplies the game places with it move too.
    /// New players get another free start location of this world, else the nearest free flat ground. Respawning players
    /// land beside their own base if they have one, else on the nearest free flat ground (close to what they left).
    /// Players with an assigned spawn point are left alone.
    /// </summary>
    internal static class SpawnPlace
    {
        private const float Step = 50f, MaxDistance = 1500f, FlatSample = 10f, MaxSlope = 6f;

        private static bool _attached;

        /// <summary>
        /// Patches Human.CreateCharacter once the world is running (called every frame until then). Not done with the
        /// other patches at startup: patching Human that early could run its static setup before the game is ready.
        /// </summary>
        internal static void Tick()
        {
            if (_attached || GameManager.GameState != GameState.Running) return;
            _attached = true; // one try only
            try
            {
                new Harmony(Plugin.Guid + ".spawn").Patch(AccessTools.Method(typeof(Human), nameof(Human.CreateCharacter)),
                    prefix: new HarmonyMethod(typeof(P_SpawnAwayFromBases), nameof(P_SpawnAwayFromBases.Prefix)));
                Plugin.Log.LogInfo("SpawnPlace: players will not spawn in other players' bases. Enabled=" + Plugin.SpawnAwayFromBases.Value);
            }
            catch (Exception ex) { Plugin.Log.LogError("SpawnPlace: could not attach, players spawn at the normal places: " + ex); }
        }

        /// <summary>The start location to use instead of `original`, or null to keep it.</summary>
        internal static StartLocationData Choose(ulong player, StartLocationData original, bool isRespawn)
        {
            BaseZones.Refresh(); // the list may be up to RefreshSeconds old, or from before the world finished loading
            Vector3 from = original.WorldPosition();
            float spread = original.GetSpawnRadius();
            ulong owner = BaseZones.SpawnBlockedBy(from, player, spread);
            if (owner == 0) return null;

            StartLocationData chosen = null;
            string where = null;
            if (!isRespawn)
            {
                chosen = OtherStart(player, original);
                if (chosen != null) where = chosen.Id;
            }
            if (chosen == null)
            {
                Vector3 centre = from;
                bool home = isRespawn && BaseZones.HomeOf(player, out centre);
                if (!FreeGround(player, centre, spread, home ? 0f : Step, out var spot)) return Fail(player, owner);
                // Same Id: that is all the game saves and sends to clients, and they must know it.
                chosen = new StartLocationData
                {
                    Id = original.Id, Name = original.Name, Description = original.Description,
                    Position = new Vector2Reference { x = spot.x, y = spot.z },
                    SpawnRadius = new FloatReference(Mathf.Min(spread, FlatSample))
                };
                where = (home ? "their own base, " : "free ground, ") + spot.ToString("F0");
            }

            bool dry = Plugin.DenyOnlyLog.Value;
            Plugin.Log.LogInfo((dry ? "[DRY-RUN] would move spawn: " : "SPAWN moved: ") + "player=" + player + " from " + original.Id +
                               " (base of " + owner + ") to " + where);
            return dry ? null : chosen;
        }

        private static StartLocationData Fail(ulong player, ulong owner)
        {
            Plugin.Log.LogWarning("SPAWN not moved: no free place found for player=" + player + " (base of " + owner + ")");
            return null;
        }

        private static StartLocationData OtherStart(ulong player, StartLocationData original)
        {
            var free = new List<StartLocationData>();
            var all = WorldSetting.Current.Data?.StartLocationDatas;
            if (all == null) return null;
            foreach (var entry in all)
            {
                if (entry == null || entry is RoundRobinStartLocationData || entry.Id == original.Id) continue;
                if (!DataCollection.TryGet<StartLocationData>(entry.Id, out var s) || s?.Position == null) continue;
                if (BaseZones.SpawnBlockedBy(s.WorldPosition(), player, s.GetSpawnRadius()) == 0) free.Add(s);
            }
            return free.Count == 0 ? null : free[UnityEngine.Random.Range(0, free.Count)];
        }

        /// <summary>Nearest reasonably flat ground to `centre` that is on the map and outside other players' zones.</summary>
        private static bool FreeGround(ulong player, Vector3 centre, float spread, float start, out Vector3 spot)
        {
            spot = centre;
            float best = float.MaxValue;
            for (float d = Mathf.Max(start, Step); d <= MaxDistance; d += Step)
            for (int i = 0; i < 16; i++)
            {
                float a = i * Mathf.PI / 8f;
                var p = new Vector3(centre.x + d * Mathf.Cos(a), 0f, centre.z + d * Mathf.Sin(a));
                if (!OnMap(p) || BaseZones.SpawnBlockedBy(p, player, spread) != 0) continue;
                float slope = Slope(p);
                if (slope < best) { best = slope; spot = p; }
                if (slope <= MaxSlope) return true;
            }
            return best < float.MaxValue; // nothing flat: the flattest there was
        }

        private static float Slope(Vector3 p)
        {
            float min = float.MaxValue, max = float.MinValue;
            foreach (var o in new[] { Vector3.zero, Vector3.right, Vector3.left, Vector3.forward, Vector3.back })
            {
                float y = SpawnPoint.GetSafePoint(p + o * FlatSample).y;
                min = Mathf.Min(min, y); max = Mathf.Max(max, y);
            }
            return max - min;
        }

        private static bool OnMap(Vector3 p)
        {
            float edge = VoxelConstants.Size * 0.42f; // well inside the terrain, whatever the world's own limits say
            if (Mathf.Abs(p.x) > edge || Mathf.Abs(p.z) > edge) return false;
            var regions = new List<Region>();
            if (!RegionManager.TryGetRegionsAtWorldPosition(p, regions)) return true;
            foreach (var r in regions)
                if (r?.Id != null && (r.Id.EndsWith("OutOfBounds") || r.Id.EndsWith("LeavingArea"))) return false;
            return true;
        }
    }

    // Attached by SpawnPlace.Tick, not by PatchAll.
    internal static class P_SpawnAwayFromBases
    {
        internal static void Prefix(ulong clientId, bool isRespawn, ref StartLocationData startLocation, ISpawnPoint spawnPoint)
        {
            if (!GameManager.RunSimulation || !Plugin.Enabled.Value || !Plugin.ZonesEnabled.Value || !Plugin.SpawnAwayFromBases.Value) return;
            if (spawnPoint != null) return;
            try
            {
                // Same pick the game makes when there is none yet; passing it on keeps it from picking again.
                if (startLocation == null) startLocation = WorldSetting.Current.StartLocationData.Get();
                if (startLocation != null) startLocation = SpawnPlace.Choose(clientId, startLocation, isRespawn) ?? startLocation;
            }
            catch (Exception ex) { Plugin.Log.LogWarning("Spawn check failed, using the normal place: " + ex.Message); }
        }
    }
}
