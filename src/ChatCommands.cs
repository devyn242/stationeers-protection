using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Structures;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Server-side chat commands (no client mod needed):
    ///   /help                        list these commands (centre-screen popup)
    ///   /friends                     list your friends
    ///   /addfriend [name]            add the player you look at, or an online player by name
    ///   /removefriend [name|#|id]    remove the player you look at, or by name / list number / Steam ID
    ///   /unclaim [confirm]           release the whole connected building you look at (two steps)
    ///   /unclaim item                release only the structure or loose item you look at
    ///   /public, /private            let everyone use the structure you look at (it stays yours), or stop that
    ///   /claim                       take ownership of the unowned structure or loose item you look at
    ///   /owner                       who owns the structure or loose item you look at
    ///   /base                        size and protection of the building you look at (or the zone you stand in)
    ///
    /// The client sends chat text as-is (it does not treat "/" specially), so the server sees these as a normal
    /// ChatMessage. P_ChatCommands handles ours and drops them, so other players never see the command.
    /// The sender is taken from the connection (SenderPatch), never from the client-supplied HumanId.
    ///
    /// "Looking at": every client streams its aim point (crosshair ray hit, max 10 m, else a point 10 m ahead) to the
    /// server as the Human's AimIk position (Human.PrepareUpdateMessage -> ChildPosition -> AimIkTarget). The game's
    /// own server-side mining uses it too.
    /// </summary>
    internal static class ChatCommands
    {
        private const float LookRange = 12f;
        private const int ConfirmMs = 30000;

        private struct PendingUnclaim { public long TargetId; public ulong Owner; public int Tick; }
        private static readonly Dictionary<ulong, PendingUnclaim> _pending = new Dictionary<ulong, PendingUnclaim>();

        /// <summary>True if the text was one of our commands (handled, and must not be broadcast).</summary>
        internal static bool TryHandle(long hostId, string text)
        {
            text = text.Trim();
            if (text.Length < 2 || text[0] != '/') return false;
            var parts = text.Substring(1).Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            if (cmd != "friends" && cmd != "addfriend" && cmd != "removefriend" && cmd != "unclaim"
                && cmd != "claim" && cmd != "public" && cmd != "private" && cmd != "owner" && cmd != "base" && cmd != "help") return false;

            Client c = null;
            try { c = Client.Find(hostId); } catch { }
            if (c == null || !Plugin.IsRealOwner(c.ClientId))
            {
                Plugin.Log.LogWarning("Chat command '" + cmd + "' from unidentified sender (hostId " + hostId + ") ignored.");
                return true;
            }
            try
            {
                switch (cmd)
                {
                    case "friends": ListFriends(c); break;
                    case "addfriend": AddFriend(c, arg); break;
                    case "removefriend": RemoveFriend(c, arg); break;
                    case "unclaim": Unclaim(c, arg); break;
                    case "claim": Claim(c); break;
                    case "public": SetPublic(c, true); break;
                    case "private": SetPublic(c, false); break;
                    case "help": Plugin.Popup(c, HelpText(welcome: false)); break;
                    case "owner": Owner(c); break;
                    case "base": Base(c); break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Chat command '" + cmd + "' failed: " + ex);
                Plugin.Tell(c, "Command failed, sorry. The server log has details.");
            }
            return true;
        }

        // ---------------- help ----------------

        /// <summary>Text of the /help popup. The one-time welcome version (Welcome.cs) also lists /help itself.</summary>
        internal static string HelpText(bool welcome)
        {
            string discord = Plugin.DiscordInvite.Value.Trim();
            return "Item Protection commands (type in chat)\n\n" +
                (welcome ? "/help - show this list again\n" : "") +
                "/friends - list your friends\n" +
                "/addfriend - add the player you look at\n" +
                "/addfriend <name> - add an online player by name\n" +
                "/removefriend - remove the player you look at\n" +
                "/removefriend <name or #> - remove by name or list number\n" +
                "/owner - who owns what you look at\n" +
                "/base - size and protection of the building you look at\n" +
                "/public - let everyone use your locker, machine or launch pad (only you can dismantle it)\n" +
                "/private - stop sharing it\n" +
                "/claim - claim the unowned thing you look at\n" +
                "/unclaim item - give up only the thing you look at\n" +
                "/unclaim - give up the whole building you look at (then /unclaim confirm)\n\n" +
                "Friends can use your things and build in your base. A base of " + Math.Max(1, Plugin.ZoneMinParts.Value) +
                "+ walls/frames/roofs is protected for " + Mathf.RoundToInt(Plugin.ZoneRadius.Value) + " m around it." +
                (discord.Length > 0 ? "\n\nJoin our Discord: " + discord : "");
        }

        // ---------------- friends ----------------

        private static void ListFriends(Client c)
        {
            var mine = Plugin.ParseShares(Plugin.Friends.Value);
            var cfg = Plugin.ParseShares(Plugin.Shares.Value);
            var list = Sorted(mine, c.ClientId);
            var fromCfg = Sorted(cfg, c.ClientId);
            if (list.Count == 0 && fromCfg.Count == 0)
            {
                Plugin.Tell(c, "You have no friends added. Look at a player and type /addfriend, or /addfriend <name>.");
                return;
            }
            var lines = new List<string>();
            for (int i = 0; i < list.Count; i++) lines.Add("#" + (i + 1) + " " + NameOf(list[i]));
            foreach (var id in fromCfg) if (!list.Contains(id)) lines.Add(NameOf(id) + " (set by admin)");
            Plugin.Tell(c, "Your friends (they can use your things and build in your base): " + string.Join(", ", lines.ToArray()));
        }

        private static void AddFriend(Client c, string arg)
        {
            ulong target;
            string err;
            if (arg.Length > 0) target = OnlinePlayerByName(arg, out err);
            else target = LookedAtPlayer(c, out err);
            if (target == 0) { Plugin.Tell(c, err); return; }
            if (target == c.ClientId) { Plugin.Tell(c, "You can't add yourself."); return; }

            var friends = Plugin.ParseShares(Plugin.Friends.Value);
            if (!friends.TryGetValue(c.ClientId, out var set)) friends[c.ClientId] = set = new HashSet<ulong>();
            if (!set.Add(target)) { Plugin.Tell(c, NameOf(target) + " is already your friend."); return; }
            Plugin.Friends.Value = Plugin.FormatShares(friends); // saves the cfg and triggers Plugin.Reload

            Plugin.Log.LogInfo("FRIEND add: owner=" + c.ClientId + " friend=" + target);
            Plugin.Tell(c, NameOf(target) + " is now your friend: they can use your things and build in your base. /removefriend to undo.");
            Plugin.Tell(Client.Find(target), c.name + " added you as a friend: you can now use their things and build in their base.");
        }

        private static void RemoveFriend(Client c, string arg)
        {
            var friends = Plugin.ParseShares(Plugin.Friends.Value);
            friends.TryGetValue(c.ClientId, out var set);
            var list = Sorted(friends, c.ClientId);

            ulong target = 0;
            string err = null;
            if (arg.Length == 0) target = LookedAtPlayer(c, out err);
            else if (int.TryParse(arg.TrimStart('#'), out var n) && n > 0 && n < 1000) // list number from /friends
            {
                if (n <= list.Count) target = list[n - 1];
                else err = "No friend #" + n + ". Type /friends to see the list.";
            }
            else if (ulong.TryParse(arg, out var id) && Plugin.IsRealOwner(id)) target = id;
            else
            {
                // Match a current friend by name first (works while they are offline too), then any online player.
                foreach (var f in list) if (NameOf(f).IndexOf(arg, StringComparison.OrdinalIgnoreCase) >= 0) { target = f; break; }
                if (target == 0) target = OnlinePlayerByName(arg, out err);
            }
            if (target == 0) { Plugin.Tell(c, err ?? "Player not found."); return; }

            if (set == null || !set.Remove(target))
            {
                bool viaCfg = Plugin.ParseShares(Plugin.Shares.Value).TryGetValue(c.ClientId, out var cs) && cs.Contains(target);
                Plugin.Tell(c, viaCfg ? NameOf(target) + " was added by an admin (Shares); ask an admin to remove them."
                                      : NameOf(target) + " is not on your friends list.");
                return;
            }
            if (set.Count == 0) friends.Remove(c.ClientId);
            Plugin.Friends.Value = Plugin.FormatShares(friends);

            Plugin.Log.LogInfo("FRIEND remove: owner=" + c.ClientId + " friend=" + target);
            Plugin.Tell(c, NameOf(target) + " is no longer your friend.");
        }

        private static List<ulong> Sorted(Dictionary<ulong, HashSet<ulong>> shares, ulong owner)
        {
            var list = shares.TryGetValue(owner, out var set) ? new List<ulong>(set) : new List<ulong>();
            list.Sort();
            return list;
        }

        /// <summary>Online player name, else the name of their character in the world, else the Steam ID.</summary>
        private static string NameOf(ulong steamId)
        {
            var c = Client.Find(steamId);
            if (c != null && !string.IsNullOrEmpty(c.name)) return c.name;
            foreach (var h in Human.AllHumans)
                if (h != null && h.OwnerClientId == steamId && !string.IsNullOrEmpty(h.DisplayName)) return h.DisplayName;
            return steamId.ToString();
        }

        private static ulong OnlinePlayerByName(string name, out string err)
        {
            err = null;
            Client exact = null; var partial = new List<Client>();
            foreach (var other in NetworkBase.Clients)
            {
                if (other == null || string.IsNullOrEmpty(other.name) || !Plugin.IsRealOwner(other.ClientId)) continue;
                if (string.Equals(other.name, name, StringComparison.OrdinalIgnoreCase)) exact = other;
                else if (other.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) partial.Add(other);
            }
            if (exact != null) return exact.ClientId;
            if (partial.Count == 1) return partial[0].ClientId;
            if (partial.Count == 0) { err = "No online player called '" + name + "'."; return 0; }
            var names = new List<string>(); foreach (var p in partial) names.Add(p.name);
            err = "'" + name + "' matches several players: " + string.Join(", ", names.ToArray()) + ". Be more specific.";
            return 0;
        }

        // ---------------- looking at things ----------------

        private static Human HumanOf(Client c)
        {
            Human h = null;
            try { h = c.RegisteredHuman; } catch { }
            if (h != null) return h;
            foreach (var other in Human.AllHumans) if (other != null && other.OwnerClientId == c.ClientId) return other;
            return null;
        }

        /// <summary>Eye position, look direction and aim point of a player, from the aim point their client streams.</summary>
        private static bool LookRay(Human h, out Vector3 eye, out Vector3 dir, out Vector3 aim)
        {
            eye = dir = aim = Vector3.zero;
            if (h == null || h.AimIk == null) return false;
            eye = h.HeadBone != null ? h.HeadBone.position : h.Position + Vector3.up * 1.6f;
            aim = h.IsOccluded ? h.AimIk.position : h.AimIkTarget;
            dir = aim - eye;
            if (dir.sqrMagnitude < 0.01f) return false;
            dir.Normalize();
            return true;
        }

        private static ulong LookedAtPlayer(Client c, out string err)
        {
            err = "Look at a player (within about 10 m) and try again, or use /addfriend <name>.";
            var me = HumanOf(c);
            if (!LookRay(me, out var eye, out var dir, out _)) return 0;
            Human best = null; float bestPerp = 1.2f;
            foreach (var h in Human.AllHumans)
            {
                if (h == null || ReferenceEquals(h, me) || !Plugin.IsRealOwner(h.OwnerClientId)) continue;
                Vector3 v = (h.Position + Vector3.up * 1f) - eye;
                float along = Vector3.Dot(v, dir);
                if (along < 0.3f || along > LookRange) continue;
                float perp = (v - dir * along).magnitude;
                if (perp < bestPerp) { bestPerp = perp; best = h; }
            }
            return best != null ? best.OwnerClientId : 0;
        }

        /// <summary>Things the commands may target: structures, and items nobody is wearing or holding. No creatures.</summary>
        private static bool Targetable(Thing t) =>
            t is Structure || (t is DynamicThing d && !(d is Entity) && d.RootParentHuman == null);

        /// <summary>
        /// The structure or loose item under the crosshair: first thing hit by a ray along the player's line of sight.
        /// Null if the ray finds nothing, or something far from the point the client says it is aiming at.
        /// </summary>
        private static Thing RaycastThing(Human me)
        {
            if (!LookRay(me, out var eye, out var dir, out var aim)) return null;
            float aimDist = (aim - eye).magnitude;
            // The client only sends a real hit point between about 2 and 10 m; otherwise a point 10 m ahead.
            bool realHit = aimDist < 9.5f;
            Thing best = null; float bestDist = float.MaxValue;
            foreach (var h in Physics.RaycastAll(eye, dir, LookRange, Physics.AllLayers, QueryTriggerInteraction.Ignore))
            {
                if (h.distance >= bestDist) continue;
                var t = Thing.Find(h.collider);
                if (t == null || !Targetable(t)) continue;
                best = t; bestDist = h.distance;
            }
            return best != null && realHit && Mathf.Abs(bestDist - aimDist) > 1f ? null : best;
        }

        private static Thing LookedAtThing(Human me)
        {
            Thing t = null;
            try { t = RaycastThing(me); } catch (Exception ex) { Plugin.Log.LogWarning("Look raycast failed: " + ex.Message); }
            return t ?? LookedAtStructure(me);
        }

        /// <summary>Structure whose position is nearest to the aim point / line of sight (ignores loose items).</summary>
        private static Structure LookedAtStructure(Human me)
        {
            if (!LookRay(me, out var eye, out var dir, out var aim)) return null;
            bool hit = (aim - eye).magnitude < 9.5f; // the client sends the ray hit point when it hit something within 10 m
            Structure best = null; float bestScore = float.MaxValue;
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (s == null) return;
                Vector3 p;
                try { p = s.ThingTransformPosition; } catch { return; }
                float score;
                if (hit)
                {
                    score = (p - aim).magnitude; // nearest to the surface point under the crosshair
                    if (score > 2f) return;
                }
                else
                {
                    Vector3 v = p - eye;
                    float along = Vector3.Dot(v, dir);
                    if (along < 0.3f || along > LookRange) return;
                    if ((v - dir * along).magnitude > 1.5f) return;
                    score = along; // first thing along the line of sight
                }
                if (score < bestScore) { bestScore = score; best = s; }
            });
            return best;
        }

        // ---------------- owner / base ----------------

        private static string ThingName(Thing t)
        {
            string n = null;
            try { n = t.DisplayName; } catch { }
            return string.IsNullOrEmpty(n) ? t.GetType().Name : n;
        }

        /// <summary>"you", "your friend X", "X (a friend of yours)"... from the asker's point of view.</summary>
        private static string Whose(Client c, ulong owner)
        {
            if (owner == c.ClientId) return "you";
            string n = NameOf(owner);
            bool canUse = Plugin.Allowed(owner, c.ClientId);  // owner shares with the asker
            bool mine = Plugin.Allowed(c.ClientId, owner);    // asker shares with the owner
            if (canUse && mine) return n + " (you are friends)";
            if (canUse) return n + " (they added you as a friend, so you can use it)";
            if (mine) return n + " (your friend; you are not on their list)";
            return n;
        }

        private static void Owner(Client c)
        {
            var t = LookedAtThing(HumanOf(c));
            if (t == null) { Plugin.Tell(c, "Look at a structure or item (within about 10 m) and try again."); return; }
            ulong owner = Plugin.ResolveOwner(t.OwnerClientId);
            Plugin.Tell(c, owner == 0 ? "This " + ThingName(t) + " is not claimed by anyone."
                                      : "This " + ThingName(t) + " belongs to " + Whose(c, owner) + "." +
                                      (PublicThings.IsPublic(t) ? " It is public: anyone can use it, but not dismantle it." : ""));
        }

        private static void Base(Client c)
        {
            if (!Plugin.ZonesEnabled.Value) { Plugin.Tell(c, "Base protection zones are switched off on this server."); return; }
            int min = Math.Max(1, Plugin.ZoneMinParts.Value);
            int radius = Mathf.RoundToInt(Plugin.ZoneRadius.Value);
            var me = HumanOf(c);
            var t = LookedAtStructure(me);

            if (t != null)
            {
                ulong owner = Plugin.ResolveOwner(t.OwnerClientId);
                if (owner == 0) { Plugin.Tell(c, "This " + ThingName(t) + " is not claimed by anyone, so it is not part of a base."); return; }
                Vector3 p;
                try { p = t.ThingTransformPosition; } catch { p = Vector3.zero; }
                if (!BaseZones.FindCluster(owner, p, out var z))
                {
                    Plugin.Tell(c, "This " + ThingName(t) + " belongs to " + Whose(c, owner) + ", but it has no walls or frames nearby yet. " +
                                   "A base needs " + min + " walls/frames/roofs together to be protected (counts refresh every " +
                                   Mathf.RoundToInt(Plugin.ZoneRefreshSeconds.Value) + " s).");
                    return;
                }
                string who = owner == c.ClientId ? "Your" : NameOf(owner) + "'s";
                if (z.Parts >= min)
                    Plugin.Tell(c, who + " base: " + z.Parts + " walls/frames/roofs. Protected: only the owner and their friends can build within " + radius + " m of it" +
                                   (Plugin.DigRadius.Value > 0f ? ", or dig within " + Mathf.RoundToInt(Plugin.DigRadius.Value) + " m of any part of it" : "") + ".");
                else
                    Plugin.Tell(c, who + " building: " + z.Parts + " of " + min + " walls/frames/roofs. Not protected yet; " + (min - z.Parts) + " more to go.");
                return;
            }

            // Not looking at anything: report the zone the player is standing in.
            if (me == null) { Plugin.Tell(c, "Look at a building and try again."); return; }
            Vector3 pos = me.Position;
            ulong foreign = BaseZones.ForeignZoneOwner(pos, c.ClientId);
            if (foreign != 0) { Plugin.Tell(c, "You are inside " + NameOf(foreign) + "'s base zone: you can't build here."); return; }
            foreach (var zone in BaseZones.Zones)
            {
                float r = Plugin.ZoneRadius.Value;
                Vector3 q = Vector3.Max(zone.Min, Vector3.Min(zone.Max, pos)); // nearest point of the base's box
                if ((q - pos).sqrMagnitude <= r * r)
                {
                    Plugin.Tell(c, "You are inside " + (zone.Owner == c.ClientId ? "your own" : NameOf(zone.Owner) + "'s") +
                                   " base zone, and you can build here.");
                    return;
                }
            }
            Plugin.Tell(c, "You are not in anyone's base zone: you can build here. Look at a building and type /base to see its size.");
        }

        // ---------------- unclaim ----------------

        private static void Unclaim(Client c, string arg)
        {
            int now = Environment.TickCount;
            if (arg.Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                if (!_pending.TryGetValue(c.ClientId, out var p) || now - p.Tick > ConfirmMs)
                {
                    _pending.Remove(c.ClientId);
                    Plugin.Tell(c, "Nothing to confirm. Look at your building and type /unclaim first.");
                    return;
                }
                _pending.Remove(c.ClientId);
                var target = Thing.Find<Structure>(p.TargetId);
                if (target == null || Plugin.ResolveOwner(target.OwnerClientId) != p.Owner)
                {
                    Plugin.Tell(c, "That building changed or is gone. Type /unclaim again.");
                    return;
                }
                var parts = ConnectedBuilding(target, p.Owner);
                foreach (var s in parts) { try { if (PublicThings.IsPublic(s)) PublicThings.Set(s, false); s.OwnerClientId = 0; } catch { } }
                BaseZones.Reload(); // rebuild zones on the next tick
                Plugin.Log.LogInfo("UNCLAIM: actor=" + c.ClientId + " owner=" + p.Owner + " parts=" + parts.Count +
                                   " from " + target.GetType().Name + "#" + target.ReferenceId);
                Plugin.Tell(c, "Unclaimed " + parts.Count + " part(s). The building now belongs to nobody.");
                return;
            }
            if (arg.Equals("item", StringComparison.OrdinalIgnoreCase) || arg.Equals("this", StringComparison.OrdinalIgnoreCase)) { UnclaimOne(c); return; }
            if (arg.Length > 0) { Plugin.Tell(c, "Usage: /unclaim item for just the thing you look at, or /unclaim for the whole building."); return; }

            var t = LookedAtStructure(HumanOf(c));
            if (t == null) { Plugin.Tell(c, "Look at a part of your building (within about 10 m) and try again."); return; }
            ulong owner = Plugin.ResolveOwner(t.OwnerClientId);
            if (owner == 0) { Plugin.Tell(c, "That isn't claimed by anyone."); return; }
            if (owner != c.ClientId && !Plugin.IsTrusted(c.ClientId)) { Plugin.Tell(c, "That belongs to another player."); return; }

            int count = ConnectedBuilding(t, owner).Count;
            _pending[c.ClientId] = new PendingUnclaim { TargetId = t.ReferenceId, Owner = owner, Tick = now };
            Plugin.Tell(c, "This will unclaim " + count + " part(s): the whole connected building" +
                           (owner != c.ClientId ? " of " + NameOf(owner) : "") +
                           ". Anyone will be able to use or take it apart. Type /unclaim confirm within 30 s, or /unclaim item for just the one part.");
        }

        /// <summary>Release one structure or loose item. No confirm step: the reply names it and /claim undoes it.</summary>
        private static void UnclaimOne(Client c)
        {
            var t = LookedAtThing(HumanOf(c));
            if (t == null) { Plugin.Tell(c, "Look at the thing you want to unclaim (within about 10 m) and try again."); return; }
            string name = ThingName(t);
            ulong owner = Plugin.ResolveOwner(t.OwnerClientId);
            if (owner == 0) { Plugin.Tell(c, "This " + name + " isn't claimed by anyone."); return; }
            if (owner != c.ClientId && !Plugin.IsTrusted(c.ClientId)) { Plugin.Tell(c, "This " + name + " belongs to another player."); return; }
            if (t is Structure st && PublicThings.IsPublic(st)) PublicThings.Set(st, false);
            t.OwnerClientId = 0;
            if (t is Structure) BaseZones.Reload();
            Plugin.Log.LogInfo("UNCLAIM item: actor=" + c.ClientId + " owner=" + owner + " " + t.GetType().Name + "#" + t.ReferenceId);
            Plugin.Tell(c, "Unclaimed this " + name + ": anyone can use it, take it or take it apart. (To share it but keep it yours, use /public instead.) " +
                           (t.Slots != null && t.Slots.Count > 0 ? "Things of yours inside it stay yours. " : "") + "Look at it and type /claim to undo.");
        }

        /// <summary>Share the structure under the crosshair with everyone (still owned and protected), or stop sharing.</summary>
        private static void SetPublic(Client c, bool on)
        {
            var t = LookedAtThing(HumanOf(c));
            // Looking into an open locker hits the items inside: mean the locker.
            for (int i = 0; i < 16 && t is DynamicThing d && d.ParentSlot?.Parent != null; i++) t = d.ParentSlot.Parent;
            string cmd = on ? "/public" : "/private";
            if (t == null) { Plugin.Tell(c, "Look at a locker or machine of yours (within about 10 m) and type " + cmd + "."); return; }
            string name = ThingName(t);
            if (!(t is Structure s)) { Plugin.Tell(c, cmd + " works on lockers and machines, not on loose items like this " + name + ". Use /unclaim item to give an item away."); return; }
            ulong owner = Plugin.ResolveOwner(s.OwnerClientId);
            if (owner == 0) { Plugin.Tell(c, "This " + name + " isn't claimed by anyone, so everyone can already use it. /claim it first."); return; }
            if (owner != c.ClientId && !Plugin.IsTrusted(c.ClientId)) { Plugin.Tell(c, "This " + name + " belongs to another player."); return; }
            if (on && s is Door) { Plugin.Tell(c, "Everyone can already use doors. Only you and your friends can dismantle them or change their locks."); return; }
            if (on && s is IPortablesConnector) { Plugin.Tell(c, "A " + name + " can't be made public."); return; }
            bool was = PublicThings.IsPublic(s);
            if (was == on) { Plugin.Tell(c, "This " + name + " is already " + (on ? "public." : "private.")); return; }
            if (!PublicThings.Set(s, on)) { Plugin.Tell(c, "Could not save that, sorry. The server log has details."); return; }
            if (!on) name = ThingName(s); // without the PUBLIC mark
            if (!on) PublicThings.ReleaseContents(s); // other players' things inside become the locker owner's to take
            Plugin.Log.LogInfo((on ? "PUBLIC: " : "PRIVATE: ") + "actor=" + c.ClientId + " owner=" + owner + " " + s.GetType().Name + "#" + s.ReferenceId);
            Plugin.Tell(c, on
                ? "This " + name + " is now public: anyone can use it and take what's inside, but only you and your friends can dismantle it. /private to undo."
                : "This " + name + " is private again. Everything still inside is yours to take.");
        }

        /// <summary>
        /// Take one unowned structure or loose item. Refused next to or inside somebody else's base, so a part its owner
        /// released for everyone to use (a shared locker) can't be taken over and locked by a visitor.
        /// </summary>
        private static void Claim(Client c)
        {
            var t = LookedAtThing(HumanOf(c));
            if (t == null) { Plugin.Tell(c, "Look at the thing you want to claim (within about 10 m) and try again."); return; }
            string name = ThingName(t);
            ulong owner = Plugin.ResolveOwner(t.OwnerClientId);
            if (owner == c.ClientId) { Plugin.Tell(c, "This " + name + " is already yours."); return; }
            if (owner != 0) { Plugin.Tell(c, "This " + name + " belongs to " + Whose(c, owner) + "."); return; }
            if (!Plugin.IsTrusted(c.ClientId))
            {
                Vector3 p;
                try { p = t.ThingTransformPosition; } catch { p = t.Position; }
                ulong other = BaseZones.LocalOwner(p, c.ClientId);
                if (other != 0) { Plugin.Tell(c, "You can't claim this " + name + ": it is at " + NameOf(other) + "'s base."); return; }
            }
            t.OwnerClientId = c.ClientId;
            if (t is Structure) BaseZones.Reload();
            Plugin.Log.LogInfo("CLAIM: actor=" + c.ClientId + " " + t.GetType().Name + "#" + t.ReferenceId);
            Plugin.Tell(c, "This " + name + " is now yours.");
        }

        /// <summary>
        /// All structures of `owner` connected to `start`: flood fill over structures whose positions are within
        /// Commands.UnclaimLinkDistance of each other. Other players' parts are never included.
        /// </summary>
        private static List<Structure> ConnectedBuilding(Structure start, ulong owner)
        {
            float link = Mathf.Max(1f, Plugin.UnclaimLinkDistance.Value);
            var cells = new Dictionary<Vector3Int, List<KeyValuePair<Structure, Vector3>>>();
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (s == null || Plugin.ResolveOwner(s.OwnerClientId) != owner) return;
                Vector3 p;
                try { p = s.ThingTransformPosition; } catch { return; }
                var key = new Vector3Int(Mathf.FloorToInt(p.x / link), Mathf.FloorToInt(p.y / link), Mathf.FloorToInt(p.z / link));
                if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<KeyValuePair<Structure, Vector3>>();
                list.Add(new KeyValuePair<Structure, Vector3>(s, p));
            });

            var result = new List<Structure>();
            var seen = new HashSet<Structure>();
            var queue = new Queue<KeyValuePair<Structure, Vector3>>();
            Vector3 sp;
            try { sp = start.ThingTransformPosition; } catch { return result; }
            seen.Add(start); queue.Enqueue(new KeyValuePair<Structure, Vector3>(start, sp));
            float link2 = link * link;
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                result.Add(cur.Key);
                var k = new Vector3Int(Mathf.FloorToInt(cur.Value.x / link), Mathf.FloorToInt(cur.Value.y / link), Mathf.FloorToInt(cur.Value.z / link));
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!cells.TryGetValue(new Vector3Int(k.x + dx, k.y + dy, k.z + dz), out var list)) continue;
                    foreach (var other in list)
                        if (!seen.Contains(other.Key) && (other.Value - cur.Value).sqrMagnitude <= link2)
                        {
                            seen.Add(other.Key);
                            queue.Enqueue(other);
                        }
                }
            }
            return result;
        }
    }

    [HarmonyPatch(typeof(ChatMessage), nameof(ChatMessage.Process))]
    internal static class P_ChatCommands
    {
        static bool Prefix(ChatMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation || !Plugin.Enabled.Value || !Plugin.CommandsEnabled.Value) return true;
            var text = __instance.ChatText;
            if (string.IsNullOrEmpty(text) || text.TrimStart().Length == 0 || text.TrimStart()[0] != '/') return true;
            return !ChatCommands.TryHandle(hostId, text);
        }
    }
}
