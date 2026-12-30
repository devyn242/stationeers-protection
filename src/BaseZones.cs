using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.GridSystem;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Base protection zones. A "base" is a cluster of at least Zones.MinParts building parts (Wall, Frame by default;
    /// roofs and floors are Wall pieces) owned by one player, where parts within about Zones.LinkDistance of each other
    /// belong to the same cluster. Nobody else may build within Zones.Radius of a base's bounding box.
    /// The minimum size stops griefers from claiming land with a few scattered frames.
    /// Zones are rebuilt every Zones.RefreshSeconds from GridController.AllStructuresPool, never per message.
    /// </summary>
    internal static class BaseZones
    {
        internal struct Zone
        {
            public ulong Owner;
            public Vector3 Min, Max;
            public int Parts;
        }

        private static List<Zone> _zones = new List<Zone>();
        private static List<Zone> _clusters = new List<Zone>(); // every cluster, protected or not (for /base)
        private static float _nextRefresh;
        private static string _lastStat;
        private static readonly Dictionary<Type, bool> _countable = new Dictionary<Type, bool>();
        private static HashSet<string> _countTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static IReadOnlyList<Zone> Zones => _zones;

        /// <summary>False if the last scan failed, so Zones may be out of date.</summary>
        internal static bool LastScanOk { get; private set; }

        internal static bool HasBase(ulong owner)
        {
            foreach (var z in _zones) if (z.Owner == owner) return true;
            return false;
        }

        /// <summary>Owner of the protected base that `p` is in or right beside (LinkDistance), other than `except`; or 0.</summary>
        internal static ulong BaseAt(Vector3 p, ulong except)
        {
            float link = Mathf.Max(2f, Plugin.ZoneLinkDistance.Value);
            foreach (var z in _zones)
                if (z.Owner != except && SqrDistanceToBox(p, z.Min, z.Max) <= link * link) return z.Owner;
            return 0;
        }

        internal static void Reload()
        {
            _countTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in Plugin.ZoneCountTypes.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                _countTypes.Add(n.Trim());
            _countable.Clear();
            _nextRefresh = 0f; // rebuild on the next tick with the new settings
        }

        /// <summary>Called from Plugin.Update on the main thread.</summary>
        internal static void Tick()
        {
            if (Time.unscaledTime >= _nextRefresh) Refresh();
        }

        /// <summary>Rebuild the zones now (main thread).</summary>
        internal static void Refresh()
        {
            _nextRefresh = Time.unscaledTime + Mathf.Max(5f, Plugin.ZoneRefreshSeconds.Value);
            if (!Plugin.Enabled.Value || !Plugin.ZonesEnabled.Value || !GameManager.RunSimulation)
            {
                _zones = new List<Zone>();
                _clusters = new List<Zone>();
                DigGuard.Clear();
                return;
            }
            LastScanOk = false;
            try { _zones = Build(); LastScanOk = true; }
            catch (Exception ex) { Plugin.Log.LogWarning("BaseZones refresh failed: " + ex.Message); }
        }

        private static bool Countable(Structure s)
        {
            var t = s.GetType();
            if (_countable.TryGetValue(t, out var ok)) return ok;
            ok = false;
            for (Type ty = t; ty != null && ty != typeof(object); ty = ty.BaseType)
                if (_countTypes.Contains(ty.Name)) { ok = true; break; }
            _countable[t] = ok;
            return ok;
        }

        private struct CellKey : IEquatable<CellKey>
        {
            public ulong Owner; public int X, Y, Z;
            public bool Equals(CellKey o) => Owner == o.Owner && X == o.X && Y == o.Y && Z == o.Z;
            public override bool Equals(object obj) => obj is CellKey o && Equals(o);
            public override int GetHashCode() => (((Owner.GetHashCode() * 397) ^ X) * 397 ^ Y) * 397 ^ Z;
        }

        private class Cell
        {
            public int Parts; public Vector3 Min, Max; public Cell Parent;
            public Cell Root()
            {
                var r = this;
                while (r.Parent != null) r = r.Parent;
                for (var c = this; c != r; ) { var next = c.Parent; c.Parent = r; c = next; } // path compression
                return r;
            }
        }

        private static List<Zone> Build()
        {
            float link = Mathf.Max(2f, Plugin.ZoneLinkDistance.Value);
            var cells = new Dictionary<CellKey, Cell>();

            // 1. Bucket every countable, owned part into a grid cell per owner.
            int scanned = 0, migrated = 0;
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (s == null) return;
                scanned++;
                if (!Countable(s)) return;
                ulong owner = Plugin.ResolveOwner(s.OwnerClientId);
                if (owner == 0) return;
                // Migrate legacy brain-id owners to the real Steam ID so the saved world no longer depends on old brains.
                if (!Plugin.IsRealOwner(s.OwnerClientId)) { try { s.OwnerClientId = owner; migrated++; } catch { } }
                Vector3 p;
                try { p = s.ThingTransformPosition; } catch { return; }
                var key = new CellKey { Owner = owner, X = Mathf.FloorToInt(p.x / link), Y = Mathf.FloorToInt(p.y / link), Z = Mathf.FloorToInt(p.z / link) };
                if (!cells.TryGetValue(key, out var c)) cells[key] = c = new Cell { Min = p, Max = p };
                c.Parts++;
                c.Min = Vector3.Min(c.Min, p);
                c.Max = Vector3.Max(c.Max, p);
            });

            // 2. Join neighbouring cells of the same owner (union-find).
            foreach (var kv in cells)
            {
                var k = kv.Key;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dy == 0 && dz == 0) continue;
                    var nk = new CellKey { Owner = k.Owner, X = k.X + dx, Y = k.Y + dy, Z = k.Z + dz };
                    if (!cells.TryGetValue(nk, out var n)) continue;
                    Cell a = kv.Value.Root(), b = n.Root();
                    if (!ReferenceEquals(a, b)) b.Parent = a;
                }
            }

            // 3. Sum each cluster and keep the big ones.
            var sums = new Dictionary<Cell, Zone>();
            foreach (var kv in cells)
            {
                var r = kv.Value.Root();
                var c = kv.Value;
                if (sums.TryGetValue(r, out var z))
                {
                    z.Parts += c.Parts; z.Min = Vector3.Min(z.Min, c.Min); z.Max = Vector3.Max(z.Max, c.Max);
                    sums[r] = z;
                }
                else sums[r] = new Zone { Owner = kv.Key.Owner, Min = c.Min, Max = c.Max, Parts = c.Parts };
            }

            var result = new List<Zone>();
            int min = Math.Max(1, Plugin.ZoneMinParts.Value);
            foreach (var z in sums.Values) if (z.Parts >= min) result.Add(z);
            _clusters = new List<Zone>(sums.Values);
            DigGuard.Build(result, link);

            if (migrated > 0) Plugin.Log.LogInfo("BaseZones: migrated " + migrated + " structure owner(s) from legacy brain ids to Steam IDs.");
            int counted = 0; foreach (var c in cells.Values) counted += c.Parts;
            string stat = scanned + "/" + counted + "/" + cells.Count + "/" + result.Count;
            if (stat != _lastStat)
            {
                _lastStat = stat;
                Plugin.Log.LogInfo("BaseZones: scanned " + scanned + " structures, " + counted + " owned building parts in " + cells.Count + " cells -> " + result.Count + " protected base(s).");
            }
            return result;
        }

        /// <summary>
        /// The building cluster of `owner` nearest to `p` (within LinkDistance of its parts' box), from the last
        /// refresh. Protected or not: compare Parts with Zones.MinParts. False if zones are off or nothing is near.
        /// </summary>
        internal static bool FindCluster(ulong owner, Vector3 p, out Zone found)
        {
            found = default(Zone);
            float link = Mathf.Max(2f, Plugin.ZoneLinkDistance.Value);
            float best = link * link;
            bool any = false;
            foreach (var z in _clusters)
            {
                if (z.Owner != owner) continue;
                float d = SqrDistanceToBox(p, z.Min, z.Max);
                if (d <= best) { best = d; found = z; any = true; }
            }
            return any;
        }

        internal static float SqrDistanceToBox(Vector3 p, Vector3 min, Vector3 max)
        {
            float dx = Mathf.Max(min.x - p.x, 0f, p.x - max.x);
            float dy = Mathf.Max(min.y - p.y, 0f, p.y - max.y);
            float dz = Mathf.Max(min.z - p.z, 0f, p.z - max.z);
            return dx * dx + dy * dy + dz * dz;
        }

        /// <summary>
        /// Owner of a foreign base whose zone covers `p`, or 0. A point inside the actor's own zone (or the zone of
        /// someone who shares with them) is never blocked, so neighbours whose zones overlap can both keep building.
        /// </summary>
        internal static ulong ForeignZoneOwner(Vector3 p, ulong actor) => ForeignZoneOwner(p, actor, Plugin.ZoneRadius.Value);

        private static ulong ForeignZoneOwner(Vector3 p, ulong actor, float r)
        {
            var zones = _zones;
            if (zones.Count == 0) return 0;
            float r2 = r * r;
            ulong foreign = 0;
            foreach (var z in zones)
            {
                if (SqrDistanceToBox(p, z.Min, z.Max) > r2) continue;
                if (Plugin.Allowed(z.Owner, actor)) return 0; // own (or shared) zone wins
                if (foreign == 0) foreign = z.Owner;
            }
            return foreign;
        }

        /// <summary>
        /// Owner of a foreign base whose zone comes within `spread` metres of `p` on the map (height is ignored), or 0.
        /// A building of the player's own (or of someone who shares with them) that is closer, even one too small to be
        /// protected, makes the place fine for them.
        /// </summary>
        internal static ulong SpawnBlockedBy(Vector3 p, ulong player, float spread)
        {
            float r = Plugin.ZoneRadius.Value + spread;
            float nearest = r * r;
            ulong foreign = 0;
            foreach (var z in _clusters)
            {
                bool shared = Plugin.Allowed(z.Owner, player);
                if (!shared && z.Parts < Math.Max(1, Plugin.ZoneMinParts.Value)) continue;
                float d = SqrDistanceToBox(new Vector3(p.x, z.Min.y, p.z), z.Min, z.Max);
                if (d > nearest) continue;
                nearest = d;
                foreign = shared ? 0 : z.Owner;
            }
            return foreign;
        }

        /// <summary>Centre of the player's biggest building, protected or not. False if they have none.</summary>
        internal static bool HomeOf(ulong player, out Vector3 centre)
        {
            centre = Vector3.zero;
            int parts = 0;
            foreach (var z in _clusters)
                if (z.Owner == player && z.Parts > parts) { parts = z.Parts; centre = (z.Min + z.Max) * 0.5f; }
            return parts > 0;
        }

        /// <summary>
        /// Owner for a structure `builder` is placing at `points`. Normally the builder; but if the nearest owned
        /// structure within Commands.UnclaimLinkDistance belongs to someone who has the builder as a friend (Shares or
        /// /addfriend), the new part joins that player's building and becomes theirs, so they can still remove it.
        /// Building next to your own parts, or away from everything, keeps it yours.
        /// </summary>
        internal static ulong BuildOwner(ulong builder, string what, params Vector3[] points)
        {
            if (!Plugin.FriendBuildsToOwner.Value) return builder;
            float link = Mathf.Max(1f, Plugin.UnclaimLinkDistance.Value);
            float best = link * link;
            ulong nearestOwner = 0;
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (s == null) return;
                Vector3 sp;
                try { sp = s.ThingTransformPosition; } catch { return; }
                foreach (var p in points)
                {
                    float d = (sp - p).sqrMagnitude;
                    if (d > best) continue;
                    ulong o = Plugin.ResolveOwner(s.OwnerClientId);
                    if (o == 0) continue;
                    best = d; nearestOwner = o;
                }
            });
            if (nearestOwner == 0 || nearestOwner == builder || !Plugin.Allowed(nearestOwner, builder)) return builder;
            Plugin.Log.LogInfo("FRIEND build: " + what + " by " + builder + " attached to the building of " + nearestOwner + " -> owner " + nearestOwner);
            return nearestOwner;
        }

        /// <summary>
        /// Player other than `actor` whose place `p` is, or 0: the owner of the nearest owned structure within
        /// Zones.LinkDistance, else of a base zone covering `p` (unless `p` is also in the actor's own zone).
        /// Friends are "others" here: being allowed to use a base doesn't make its parts yours.
        /// </summary>
        internal static ulong LocalOwner(Vector3 p, ulong actor)
        {
            ulong nearest = NearestOwner(p);
            if (nearest != 0) return nearest == actor ? 0 : nearest;

            if (!Plugin.ZonesEnabled.Value) return 0;
            float r2 = Plugin.ZoneRadius.Value * Plugin.ZoneRadius.Value;
            ulong other = 0;
            foreach (var z in _zones)
            {
                if (SqrDistanceToBox(p, z.Min, z.Max) > r2) continue;
                if (z.Owner == actor) return 0;
                if (other == 0) other = z.Owner;
            }
            return other;
        }

        /// <summary>Owner of the nearest owned structure within Zones.LinkDistance of `p`, or 0.</summary>
        private static ulong NearestOwner(Vector3 p)
        {
            float link = Mathf.Max(1f, Plugin.ZoneLinkDistance.Value);
            float best = link * link;
            ulong nearest = 0;
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (s == null) return;
                Vector3 sp;
                try { sp = s.ThingTransformPosition; } catch { return; }
                float d = (sp - p).sqrMagnitude;
                if (d > best) return;
                ulong o = Plugin.ResolveOwner(s.OwnerClientId);
                if (o == 0) return;
                best = d; nearest = o;
            });
            return nearest;
        }

        /// <summary>
        /// True = block dropping, throwing or placing a loose item in or near (Zones.NoDropRadius) someone else's base.
        /// Never for things being dragged: letting go of a tank or crate is the same message, and blocking it would
        /// leave the player stuck to it. Also not right beside the actor's own (or a sharing friend's) structures.
        /// </summary>
        internal static bool BlockDrop(long hostId, DynamicThing item, Vector3? placedAt)
        {
            float r = Plugin.NoDropRadius.Value;
            if (!Plugin.Enabled.Value || !Plugin.ZonesEnabled.Value || r <= 0f || _zones.Count == 0) return false;
            if (item is Entity || item is DraggableThing || item.ParentSlot == null || item.IsBeingDragged) return false;
            ulong actor = Plugin.Actor(hostId, item);
            if (actor == 0 || Plugin.IsTrusted(actor)) return false; // unknown actor: BlockItemAction already decided
            Thing holder = (Thing)item.RootParentHuman ?? item;
            Vector3 p = placedAt ?? holder.ThingTransformPosition;
            ulong o = ForeignZoneOwner(p, actor, r);
            if (o == 0) return false;
            ulong near = NearestOwner(p);
            if (near != 0 && Plugin.Allowed(near, actor)) return false;
            return Plugin.Deny("Drop(base zone)", actor, item, o, Plugin.NoDropNotifyText.Value);
        }

        /// <summary>
        /// A base owner may take loose items other players left in or right beside (Zones.LinkDistance) their protected
        /// base. Clears the item's owner (and its contents') so the normal pickup goes through and claims it.
        /// Only things lying free: nothing carried, dragged, or stored in a container.
        /// </summary>
        internal static void ReleaseLitter(long hostId, DynamicThing item)
        {
            if (!Plugin.Enabled.Value || !Plugin.ZonesEnabled.Value || !Plugin.BaseOwnerPickup.Value || Plugin.DenyOnlyLog.Value) return;
            if (item == null || item is Entity || item.ParentSlot != null) return;
            ulong actor = Plugin.Actor(hostId);
            ulong owner = Plugin.ResolveOwner(item.OwnerClientId);
            // owner 0 also covers the game's unowned "belongings" box: its contents stay their owner's.
            if (actor == 0 || owner == 0 || owner == actor) return;
            Vector3 p = item.ThingTransformPosition;
            float link = Mathf.Max(1f, Plugin.ZoneLinkDistance.Value);
            bool mine = false;
            foreach (var z in _zones)
                if (z.Owner == actor && SqrDistanceToBox(p, z.Min, z.Max) <= link * link) { mine = true; break; }
            if (!mine) return;
            ulong near = NearestOwner(p);
            if (near != 0 && near != actor) return; // beside someone else's structure
            PublicThings.Disown(item, 0);
            Plugin.Log.LogInfo("BASE pickup: actor=" + actor + " took " + item.GetType().Name + "#" + item.ReferenceId + " left by " + owner);
        }

        internal static Vector3 ToWorld(Grid3 g) => GridController.World != null ? GridController.World.LocalToWorld(g) : g.ToVector3();

        /// <summary>True = block building at these points.</summary>
        internal static bool BlockBuild(string what, long hostId, params Vector3[] points)
        {
            if (!Plugin.Enabled.Value || !Plugin.ZonesEnabled.Value || _zones.Count == 0) return false;
            ulong actor = Plugin.Actor(hostId);
            if (actor == 0) return !Plugin.FailOpen.Value && Plugin.Deny(what + "(unknown actor)", 0, null, 0);
            if (Plugin.IsTrusted(actor)) return false;
            foreach (var p in points)
            {
                ulong o = ForeignZoneOwner(p, actor);
                if (o != 0) return Plugin.Deny(what + "(base zone @" + p.ToString("F0") + ")", actor, null, o, Plugin.ZoneNotifyText.Value);
            }
            return false;
        }
    }

    // Runs before P_CreateStructure's owner fix; both only read hostId, so order does not matter.
    [HarmonyPatch(typeof(CreateStructureMessage), nameof(CreateStructureMessage.Process))]
    internal static class P_CreateStructureZone
    {
        static bool Prefix(CreateStructureMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !BaseZones.BlockBuild("Build", hostId, BaseZones.ToWorld(__instance.LocalPosition));
        }
    }

    [HarmonyPatch(typeof(PlaceCableRunMessage), nameof(PlaceCableRunMessage.Process))]
    internal static class P_PlaceCableRunZone
    {
        static bool Prefix(PlaceCableRunMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !BaseZones.BlockBuild("CableRun", hostId, BaseZones.ToWorld(__instance.Origin), BaseZones.ToWorld(__instance.End));
        }
    }
}
