using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.GridSystem;
using Assets.Scripts.Networking;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Terrain protection. Around every structure of a protected base, other players can't dig or fill terrain within
    /// Zones.DigRadius metres, measured as a square (east-west and north-south separately) at every height, so the
    /// ground is protected from the surface down to bedrock. Rebuilt together with the base zones.
    /// </summary>
    internal static class DigGuard
    {
        private struct Column { public ulong Owner; public int X, Z; }
        private const float CellSize = 25f;

        private static Dictionary<long, List<Column>> _cells = new Dictionary<long, List<Column>>();

        private static long Key(int x, int z) => ((long)x << 32) | (uint)z;

        internal static void Clear() { _cells = new Dictionary<long, List<Column>>(); }

        /// <summary>Index the position of every structure that belongs to one of `zones` (same owner, in or right beside its box).</summary>
        internal static void Build(List<BaseZones.Zone> zones, float link)
        {
            var cells = new Dictionary<long, List<Column>>();
            var seen = new HashSet<Column>();
            if (zones.Count > 0 && Plugin.DigRadius.Value > 0f)
                GridController.AllStructuresPool.ForEach(s =>
                {
                    if (s == null) return;
                    ulong owner = Plugin.ResolveOwner(s.OwnerClientId);
                    if (owner == 0) return;
                    Vector3 p;
                    try { p = s.ThingTransformPosition; } catch { return; }
                    foreach (var z in zones)
                    {
                        if (z.Owner != owner || BaseZones.SqrDistanceToBox(p, z.Min, z.Max) > link * link) continue;
                        var c = new Column { Owner = owner, X = Mathf.RoundToInt(p.x), Z = Mathf.RoundToInt(p.z) };
                        if (!seen.Add(c)) return; // parts stacked above each other protect the same ground
                        long key = Key(Mathf.FloorToInt(c.X / CellSize), Mathf.FloorToInt(c.Z / CellSize));
                        if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<Column>();
                        list.Add(c);
                        return;
                    }
                });
            _cells = cells;
        }

        /// <summary>
        /// Owner of the base whose ground covers `p` (or comes within `extra` metres of it), or 0. Ground that is also
        /// the actor's own (or a sharing friend's) is never foreign.
        /// </summary>
        internal static ulong ForeignOwner(Vector3 p, ulong actor, float extra = 0f)
        {
            var cells = _cells;
            float r = Plugin.DigRadius.Value;
            if (cells.Count == 0 || r <= 0f || !Plugin.ZonesEnabled.Value) return 0;
            r += extra;
            int x0 = Mathf.FloorToInt((p.x - r) / CellSize), x1 = Mathf.FloorToInt((p.x + r) / CellSize);
            int z0 = Mathf.FloorToInt((p.z - r) / CellSize), z1 = Mathf.FloorToInt((p.z + r) / CellSize);
            ulong foreign = 0;
            for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            {
                if (!cells.TryGetValue(Key(x, z), out var list)) continue;
                foreach (var c in list)
                {
                    if (c.Owner == foreign || Mathf.Abs(c.X - p.x) > r || Mathf.Abs(c.Z - p.z) > r) continue;
                    if (Plugin.Allowed(c.Owner, actor)) return 0;
                    foreign = c.Owner;
                }
            }
            return foreign;
        }

        /// <summary>True = block changing the terrain at `p`.</summary>
        internal static bool Block(string what, long hostId, Vector3 p)
        {
            if (!Plugin.Enabled.Value) return false;
            ulong actor = Plugin.Actor(hostId);
            if (actor != 0 && Plugin.IsTrusted(actor)) return false;
            ulong owner = ForeignOwner(p, actor);
            if (owner == 0 || (actor == 0 && Plugin.FailOpen.Value)) return false;
            return Plugin.Deny(what, actor, null, owner, Plugin.DigNotifyText.Value);
        }
    }

    // Hand mining. The client only asks; terrain changes on the server and is then sent to everyone.
    [HarmonyPatch(typeof(MineAsteroidMessage), nameof(MineAsteroidMessage.Process))]
    internal static class P_MineTerrain
    {
        static bool Prefix(MineAsteroidMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !DigGuard.Block("Dig(near base)", hostId, __instance.WorldVoxelPosition);
        }
    }

    // Placing dirt with the voxel tool.
    [HarmonyPatch(typeof(AsteroidVoxelPaintMessage), nameof(AsteroidVoxelPaintMessage.Process))]
    internal static class P_FillTerrain
    {
        static bool Prefix(AsteroidVoxelPaintMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !DigGuard.Block("Fill(near base)", hostId, __instance.VoxelWorldPosition);
        }
    }
}
