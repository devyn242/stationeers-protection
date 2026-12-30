using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Assets.Scripts;
using Assets.Scripts.GridSystem;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Serialization;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Removes players who have no protected base and have not been on for Inactive.Hours: their body and what they own.
    /// The game keeps no login times, so this counts for each player the minutes the server was up without them
    /// (time the server was off does not count), in BepInEx/config/itemprotection.away.txt. Everyone starts at 0.
    /// Never touches other players' things: those are taken out of a removed container first, and what the removed
    /// player left in someone else's base, container or hands is handed over instead of deleted.
    /// </summary>
    internal static class Inactive
    {
        private const float StartDelay = 600f; // let the world and the base scan settle after a start
        private const int BackupsKept = 10;

        private static Dictionary<ulong, InactiveRules.Away> _away;
        private static float _nextTick;
        private static DateTime _last;
        private static int _sinceSave;
        private static string _lastList;
        private static bool _loadFailed;

        private static string FilePath => Path.Combine(BepInEx.Paths.ConfigPath, "itemprotection.away.txt");

        /// <summary>Called every frame from Plugin.Pulse on the main thread; does its work once a minute.</summary>
        internal static void Tick()
        {
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 60f;
            var mode = InactiveRules.ParseMode(Plugin.InactiveMode.Value);
            if (!Plugin.Enabled.Value || mode == InactiveRules.Mode.Off || !GameManager.RunSimulation || _loadFailed) { _last = default(DateTime); return; }
            if (GameManager.GameState != GameState.Running && GameManager.GameState != GameState.Paused) { _last = default(DateTime); return; }
            if (_away == null && !Load()) return;

            DateTime now = DateTime.UtcNow;
            double minutes = _last == default(DateTime) ? 0 : InactiveRules.Step((now - _last).TotalMinutes);
            _last = now;

            foreach (var id in Owners())
                if (!_away.ContainsKey(id)) _away[id] = new InactiveRules.Away();
            var online = new HashSet<ulong>();
            foreach (var c in NetworkBase.Clients) if (c != null) online.Add(c.ClientId);
            foreach (var id in online) if (Plugin.IsRealOwner(id) && !_away.ContainsKey(id)) _away[id] = new InactiveRules.Away();
            foreach (var kv in _away)
            {
                kv.Value.Minutes = online.Contains(kv.Key) ? 0 : kv.Value.Minutes + minutes;
                var h = Human.Find(kv.Key);
                if (h != null && !string.IsNullOrEmpty(h.DisplayName)) kv.Value.Name = h.DisplayName;
            }
            if (++_sinceSave >= 5) { _sinceSave = 0; Save(); }

            if (Time.unscaledTime >= StartDelay) Check(mode == InactiveRules.Mode.Remove && !Plugin.DenyOnlyLog.Value, online);
        }

        private static void Check(bool remove, HashSet<ulong> online)
        {
            // No base list = we can't tell who has a base, so nobody is removed.
            if (!Plugin.ZonesEnabled.Value) return;
            BaseZones.Refresh();
            if (!BaseZones.LastScanOk || BaseZones.Zones.Count == 0) return;

            var list = new List<string>();
            foreach (var kv in _away.ToList())
            {
                ulong id = kv.Key;
                bool friend = Plugin.InactiveKeepFriends.Value && BaseZones.Zones.Any(z => z.Owner != id && Plugin.Allowed(z.Owner, id));
                if (!InactiveRules.Due(kv.Value.Minutes, Plugin.InactiveHours.Value, online.Contains(id), BaseZones.HasBase(id), Plugin.IsTrusted(id), friend)) continue;

                var found = Collect(id);
                if (found.Count == 0) { _away.Remove(id); continue; } // nothing of theirs left in the world
                string what = kv.Value.Name + " (" + id + "), away " + (kv.Value.Minutes / 60).ToString("F0", CultureInfo.InvariantCulture) + " h, no base: " + found;
                if (!remove) { list.Add("would remove " + what); continue; }
                if (found.Doomed.Count > Plugin.InactiveMaxThings.Value) { list.Add("NOT removed, more than MaxThings: " + what); continue; }
                if (!Backup()) { list.Add("NOT removed, no safety copy of the save could be made: " + what); continue; }
                Remove(found);
                Plugin.Log.LogInfo("INACTIVE removed " + what);
                break; // one player a minute
            }
            string text = string.Join("; ", list);
            // Hours change all the time; only log again when the players or their things do.
            string key = System.Text.RegularExpressions.Regex.Replace(text, "away \\d+ h", "");
            if (key == _lastList) return;
            _lastList = key;
            if (text != "") Plugin.Log.LogInfo("INACTIVE " + text);
        }

        /// <summary>Everything one player owns, sorted into what goes and what is handed over.</summary>
        private class Found
        {
            public ulong Id;
            public int Bodies, Items, Structures;
            public readonly HashSet<Thing> Doomed = new HashSet<Thing>();
            public readonly List<KeyValuePair<Structure, ulong>> Give = new List<KeyValuePair<Structure, ulong>>();
            public readonly List<Thing> Release = new List<Thing>();
            public int Count => Doomed.Count + Give.Count + Release.Count;
            public override string ToString() => Bodies + " body, " + Items + " items, " + Structures + " structures" +
                (Give.Count + Release.Count > 0 ? " (" + (Give.Count + Release.Count) + " more in others' bases or hands are handed over)" : "");
        }

        private static List<Thing> Owned(ulong id)
        {
            var all = new List<Thing>();
            OcclusionManager.AllThings.ForEach(t =>
            {
                if (t != null && !t.BeingDestroyed && t.OwnerClientId != 0 && Plugin.ResolveOwner(t.OwnerClientId) == id) all.Add(t);
            });
            return all;
        }

        private static HashSet<ulong> Owners()
        {
            var ids = new HashSet<ulong>();
            OcclusionManager.AllThings.ForEach(t => { if (t != null && Plugin.IsRealOwner(t.OwnerClientId)) ids.Add(t.OwnerClientId); });
            return ids;
        }

        private static Found Collect(ulong id)
        {
            var f = new Found { Id = id };
            var owned = Owned(id);
            var kept = new HashSet<Thing>();
            foreach (var t in owned)
            {
                if (t is Human) { f.Doomed.Add(t); f.Bodies++; continue; }
                if (!(t is Structure s)) continue;
                ulong host = BaseZones.BaseAt(s.ThingTransformPosition, id);
                if (PublicThings.IsPublic(s)) kept.Add(s);          // others use it
                else if (host != 0) { f.Give.Add(new KeyValuePair<Structure, ulong>(s, host)); kept.Add(s); }
                else { f.Doomed.Add(s); f.Structures++; }
            }
            foreach (var t in owned)
            {
                if (!(t is DynamicThing d) || t is Human) continue;
                bool others = false, goes = false;
                Thing root = d;
                int guard = 0;
                for (Thing p = d.ParentSlot?.Parent; p != null && guard++ < 16; p = (p as DynamicThing)?.ParentSlot?.Parent)
                {
                    root = p;
                    ulong o = Plugin.ResolveOwner(p.OwnerClientId);
                    if (kept.Contains(p) || (o != 0 && o != id)) { others = true; break; }
                    if (p is Human || (p is Structure && f.Doomed.Contains(p))) { goes = true; break; }
                }
                // Loose, or in a crate that is: where the outermost one lies decides for everything in it.
                if (!others && !goes && BaseZones.BaseAt(root.ThingTransformPosition, id) != 0) others = true;
                if (others) f.Release.Add(d);
                else { f.Doomed.Add(d); f.Items++; }
            }
            return f;
        }

        private static void Remove(Found f)
        {
            // Take other players' things (and any creature) out of what is about to go.
            var rescue = new List<DynamicThing>();
            OcclusionManager.AllDynamicThings.ForEach(d =>
            {
                if (d == null || d.BeingDestroyed || d.ParentSlot == null || f.Doomed.Contains(d)) return;
                ulong o = Plugin.ResolveOwner(d.OwnerClientId);
                if (!(d is Entity) && (o == 0 || o == f.Id)) return;
                int guard = 0;
                for (Thing p = d.ParentSlot.Parent; p != null && guard++ < 16; p = (p as DynamicThing)?.ParentSlot?.Parent)
                {
                    if (f.Doomed.Contains(p)) { rescue.Add(d); return; }
                    ulong po = Plugin.ResolveOwner(p.OwnerClientId);
                    if (p is Entity || (po != 0 && po != f.Id)) return; // comes out together with its own container
                }
            });
            foreach (var d in rescue)
            {
                OnServer.MoveToWorld(d);
                if (d.ParentSlot != null) throw new InvalidOperationException("could not take " + d.GetType().Name + "#" + d.ReferenceId + " out of its container; nothing deleted");
            }

            foreach (var g in f.Give) g.Key.OwnerClientId = g.Value;
            foreach (var t in f.Release) t.OwnerClientId = 0;
            // Containers take their contents with them, so check each one again.
            foreach (var t in f.Doomed.OrderBy(t => t is Human ? 0 : t is Structure ? 2 : 1))
                if (t != null && !t.BeingDestroyed) OnServer.Destroy(t);
        }

        /// <summary>
        /// Copy the newest save to "removed-players-backups" beside the saves folder (not inside it: the game would load
        /// it as the newest save). The game itself keeps only five autosaves.
        /// </summary>
        private static bool Backup()
        {
            try
            {
                var station = StationSaveUtils.GetWorldSaveDirectory(XmlSaveLoad.Instance.CurrentStationName);
                var newest = station.GetFiles(SaveLoadConstants.SaveFileSearchPattern, SearchOption.AllDirectories).OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
                if (newest == null || newest.Length == 0) return false;
                var dir = Directory.CreateDirectory(Path.Combine(StationSaveUtils.GetSavePath(), "removed-players-backups"));
                string to = Path.Combine(dir.FullName, station.Name + "_" + newest.Name);
                if (!File.Exists(to)) newest.CopyTo(to);
                if (new FileInfo(to).Length != newest.Length) return false;
                foreach (var old in dir.GetFiles("*.save").OrderByDescending(x => x.LastWriteTimeUtc).Skip(BackupsKept)) if (old.FullName != to) old.Delete();
                return true;
            }
            catch (Exception ex) { Plugin.Log.LogWarning("INACTIVE backup failed: " + ex.Message); return false; }
        }

        private static bool Load()
        {
            try
            {
                _away = File.Exists(FilePath) ? InactiveRules.Parse(File.ReadAllLines(FilePath)) : new Dictionary<ulong, InactiveRules.Away>();
                return true;
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                Plugin.Log.LogWarning("Could not read " + FilePath + " (nobody is counted or removed until a restart): " + ex.Message);
                return false;
            }
        }

        private static void Save()
        {
            try
            {
                string tmp = FilePath + ".tmp";
                File.WriteAllLines(tmp, InactiveRules.Format(_away));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
            }
            catch (Exception ex) { Plugin.Log.LogWarning("Could not save " + FilePath + ": " + ex.Message); }
        }
    }

    /// <summary>The decisions, without any game types, so they can be tested on their own.</summary>
    public static class InactiveRules
    {
        public enum Mode { Off, List, Remove }

        public class Away { public double Minutes; public string Name = "?"; }

        /// <summary>Anything that is not exactly Remove or Off only lists.</summary>
        public static Mode ParseMode(string s)
        {
            s = (s ?? "").Trim();
            if (s.Equals("Remove", StringComparison.OrdinalIgnoreCase)) return Mode.Remove;
            return s.Equals("Off", StringComparison.OrdinalIgnoreCase) ? Mode.Off : Mode.List;
        }

        /// <summary>Minutes to add for one tick. Capped, so a clock change or a long freeze can't age everyone at once.</summary>
        public static double Step(double minutes) => minutes <= 0 ? 0 : Math.Min(minutes, 5);

        public static bool Due(double minutes, float hours, bool online, bool hasBase, bool trusted, bool friendOfBase) =>
            !online && !hasBase && !trusted && !friendOfBase && minutes >= Math.Max(1f, hours) * 60.0;

        public static Dictionary<ulong, Away> Parse(IEnumerable<string> lines)
        {
            var r = new Dictionary<ulong, Away>();
            foreach (var line in lines)
            {
                var p = line.Split(new[] { '\t' }, 3);
                if (p.Length < 2 || !ulong.TryParse(p[0], out var id)) continue;
                // An unreadable number counts as 0: the player gets the full time again.
                double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m);
                if (!(m >= 0) || double.IsInfinity(m)) m = 0;
                r[id] = new Away { Minutes = m, Name = p.Length > 2 ? p[2] : "?" };
            }
            return r;
        }

        public static IEnumerable<string> Format(Dictionary<ulong, Away> away) =>
            away.Select(kv => kv.Key + "\t" + kv.Value.Minutes.ToString("F1", CultureInfo.InvariantCulture) + "\t" + (kv.Value.Name ?? "?").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' '));
    }
}
