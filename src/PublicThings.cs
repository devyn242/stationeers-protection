using System;
using System.Collections.Generic;
using System.IO;
using Assets.Scripts;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;

namespace ItemProtection
{
    /// <summary>
    /// Structures their owner made public with /public: anyone may use them (open, buttons, take, put, sort) but the
    /// owner keeps them, so nobody else can dismantle, rename, paint, reconfigure or lock them.
    /// The game's save has no field for this, so it is kept in BepInEx/config/itemprotection.public.txt, one
    /// "referenceId owner prefabName" per line. An entry counts only while owner and prefab still match, so loading
    /// another save, or the owner changing, can't make the wrong thing public.
    /// </summary>
    internal static class PublicThings
    {
        private struct Entry { public ulong Owner; public string Prefab; }
        private static Dictionary<long, Entry> _entries;

        private static string FilePath => Path.Combine(BepInEx.Paths.ConfigPath, "itemprotection.public.txt");

        private static bool Load()
        {
            if (_entries != null) return true;
            try
            {
                var d = new Dictionary<long, Entry>();
                if (File.Exists(FilePath))
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        var p = line.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length == 3 && long.TryParse(p[0], out var id) && ulong.TryParse(p[1], out var owner))
                            d[id] = new Entry { Owner = owner, Prefab = p[2].Trim() };
                    }
                _entries = d;
                return true;
            }
            catch (Exception ex)
            {
                // Treat everything as private until a restart; Set() refuses, so the file is not overwritten.
                if (!_loadFailed) Plugin.Log.LogWarning("Could not read " + FilePath + " (public things are private for now): " + ex.Message);
                _loadFailed = true;
                return false;
            }
        }
        private static bool _loadFailed;

        internal static bool IsPublic(Thing t)
        {
            if (!(t is Structure) || _loadFailed || !Load() || _entries.Count == 0) return false;
            return _entries.TryGetValue(t.ReferenceId, out var e) && e.Prefab == t.PrefabName
                && e.Owner == Plugin.ResolveOwner(t.OwnerClientId);
        }

        /// <summary>Make a structure public or private again. False if it could not be saved.</summary>
        internal static bool Set(Structure s, bool isPublic)
        {
            if (_loadFailed || !Load()) return false;
            if (isPublic) _entries[s.ReferenceId] = new Entry { Owner = Plugin.ResolveOwner(s.OwnerClientId), Prefab = s.PrefabName };
            else if (!_entries.Remove(s.ReferenceId)) return true;
            try
            {
                var lines = new List<string>();
                foreach (var kv in _entries) lines.Add(kv.Key + " " + kv.Value.Owner + " " + kv.Value.Prefab);
                File.WriteAllLines(FilePath, lines.ToArray());
                return true;
            }
            catch (Exception ex) { Plugin.Log.LogWarning("Could not save " + FilePath + ": " + ex.Message); return false; }
        }

        /// <summary>
        /// Before an item inside a public container is moved: drop its owner, so whoever takes it can really use it.
        /// (Items carry their own owner; without this the taker would be left holding something they can't put down.)
        /// Does nothing for items that are not in a public container.
        /// </summary>
        internal static bool Release(Thing item)
        {
            if (!Plugin.Enabled.Value || !(item is DynamicThing) || item is Entity) return false;
            int guard = 0;
            Thing cur = (item as DynamicThing).ParentSlot?.Parent;
            while (cur is DynamicThing d && !(cur is Entity) && guard++ < 16) cur = d.ParentSlot?.Parent;
            if (!IsPublic(cur)) return false;
            Disown(item, 0);
            return true;
        }

        /// <summary>Drop the owner of everything in a container, so other players' things don't get stuck when it goes private.</summary>
        internal static void ReleaseContents(Thing container)
        {
            if (container.Slots == null) return;
            foreach (var slot in container.Slots) { var o = slot?.Get(); if (o != null) Disown(o, 0); }
        }

        private static void Disown(Thing t, int depth)
        {
            if (t is Entity || depth > 8) return;
            if (t.OwnerClientId != 0) t.OwnerClientId = 0;
            if (t.Slots == null) return;
            foreach (var slot in t.Slots) { var o = slot?.Get(); if (o != null) Disown(o, depth + 1); }
        }
    }
}
