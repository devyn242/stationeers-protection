using System;
using System.Collections.Generic;
using System.IO;
using Assets.Scripts;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using Assets.Scripts.Objects.Structures;

namespace ItemProtection
{
    /// <summary>
    /// Structures their owner made public with /public: anyone may use them (open, buttons, take, put, sort) but the
    /// owner keeps them, so nobody else can dismantle, rename, paint, reconfigure or lock them.
    /// The game's save has no field for this, so it is kept in BepInEx/config/itemprotection.public.txt, one
    /// "referenceId owner prefabName colourBefore colourPainted" per line (-1 = not painted). An entry counts only while owner and prefab still match, so loading
    /// another save, or the owner changing, can't make the wrong thing public.
    /// </summary>
    internal static class PublicThings
    {
        private struct Entry { public ulong Owner; public string Prefab; public int OldColor, NewColor; }
        private const string NamePrefix = "PUBLIC - ";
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
                        var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length == 5 && long.TryParse(p[0], out var id) && ulong.TryParse(p[1], out var owner)
                            && int.TryParse(p[3], out var oldColor) && int.TryParse(p[4], out var newColor))
                            d[id] = new Entry { Owner = owner, Prefab = p[2], OldColor = oldColor, NewColor = newColor };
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
            bool had = _entries.TryGetValue(s.ReferenceId, out var before);
            var entry = before;
            if (isPublic)
            {
                entry = new Entry { Owner = Plugin.ResolveOwner(s.OwnerClientId), Prefab = s.PrefabName, OldColor = -1, NewColor = -1 };
                PickColors(s, ref entry);
                _entries[s.ReferenceId] = entry;
            }
            else if (!had) return true;
            else _entries.Remove(s.ReferenceId);
            try
            {
                var lines = new List<string>();
                foreach (var kv in _entries) lines.Add(kv.Key + " " + kv.Value.Owner + " " + kv.Value.Prefab + " " + kv.Value.OldColor + " " + kv.Value.NewColor);
                File.WriteAllLines(FilePath, lines.ToArray());
            }
            catch (Exception ex)
            {
                if (had) _entries[s.ReferenceId] = before; else _entries.Remove(s.ReferenceId);
                Plugin.Log.LogWarning("Could not save " + FilePath + ": " + ex.Message);
                return false;
            }
            try { MarkName(s, isPublic); } catch (Exception ex) { Plugin.Log.LogWarning("Could not rename " + s.PrefabName + ": " + ex.Message); }
            try { MarkColor(s, isPublic, entry); } catch (Exception ex) { Plugin.Log.LogWarning("Could not paint " + s.PrefabName + ": " + ex.Message); }
            return true;
        }

        // The marks are the game's own custom name and paint, so every client sees them without a mod and the save keeps them.

        /// <summary>
        /// Put "PUBLIC - " in front of the name, or take it off. Machines the owner already labelled keep their name:
        /// IC10 scripts can find devices by name.
        /// </summary>
        private static void MarkName(Structure s, bool on)
        {
            string custom = s.CustomName ?? "";
            bool marked = custom.StartsWith(NamePrefix, StringComparison.Ordinal);
            if (on)
            {
                if (marked || !Plugin.PublicRename.Value || (custom.Length > 0 && s is Device && !(s is Locker))) return;
                OnServer.SetCustomName(s, NamePrefix + s.DisplayName);
            }
            else if (marked)
            {
                string rest = custom.Substring(NamePrefix.Length);
                OnServer.SetCustomName(s, rest == Localization.GetThingName(s.PrefabName) ? "" : rest);
            }
        }

        private static void PickColors(Structure s, ref Entry e)
        {
            if (!s.IsPaintable || s.HasColorState || !Enum.TryParse(Plugin.PublicColor.Value.Trim(), true, out ColorType color)) return;
            int now = GameManager.GetColorIndex(s.CustomColor);
            if (now < 0 || now == (int)color || !GameManager.IsValidColor((int)color)) return;
            e.OldColor = now;
            e.NewColor = (int)color;
        }

        /// <summary>Paint it, or put the old colour back unless it was repainted in the meantime.</summary>
        private static void MarkColor(Structure s, bool on, Entry e)
        {
            if (e.NewColor < 0) return;
            if (on) s.SetCustomColor(e.NewColor);
            else if (GameManager.GetColorIndex(s.CustomColor) == e.NewColor) s.SetCustomColor(e.OldColor);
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

        internal static void Disown(Thing t, int depth)
        {
            if (t is Entity || depth > 8) return;
            if (t.OwnerClientId != 0) t.OwnerClientId = 0;
            if (t.Slots == null) return;
            foreach (var slot in t.Slots) { var o = slot?.Get(); if (o != null) Disown(o, depth + 1); }
        }
    }
}
