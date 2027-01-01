using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Assets.Scripts;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Entities;
using Assets.Scripts.Objects.Items;
using Assets.Scripts.Objects.Structures;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Server-side per-player ownership protection for Stationeers (SSUI v5 / BepInEx 5).
    /// Ownership uses the game's own Thing.OwnerClientId (Steam ID), which the game already
    /// stores in the save file, so no extra persistence is needed for ownership itself.
    /// </summary>
    [BepInPlugin(Guid, "Item Protection", "0.17.0")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.devyn.stationeers.itemprotection";
        internal static ManualLogSource Log;
        internal static Plugin Instance;

        internal static ConfigEntry<bool> Enabled, ProtectItems, ProtectPlacing, ProtectStructures,
            ProtectHumanInventories, ClaimOnPickup, FailOpen, LogDenials, DenyOnlyLog, NotifyPlayer, ZonesEnabled, CommandsEnabled, WelcomePopup, PublicRename, BaseOwnerPickup, FriendBuildsToOwner, SpawnGuardEnabled, SpawnAwayFromBases, ExplosivesGuard, InactiveKeepFriends, RocketControls, RocketPads, RestartEnabled;
        internal static ConfigEntry<string> LegacyOwners, TrustedIds, Shares, Friends, InteractExemptTypes, NotifyText, ZoneCountTypes, ZoneNotifyText, NoDropNotifyText, DigNotifyText, DiscordInvite, PublicColor, SpawnAdmins, SpawnAllowedItems, InactiveMode, RestartTimes, RestartAmpUrl, RestartAmpToken;
        internal static ConfigEntry<float> ZoneRadius, NoDropRadius, DigRadius, ZoneLinkDistance, ZoneRefreshSeconds, UnclaimLinkDistance, ExplosivesMargin, DayMultiplier, NightMultiplier, InactiveHours, RestartUtcOffset, RestartMaxWait;
        internal static ConfigEntry<int> ZoneMinParts, SpawnItemsPerHour, InactiveMaxThings;

        private static HashSet<ulong> _trusted = new HashSet<ulong>();
        private static Dictionary<ulong, ulong> _legacy = new Dictionary<ulong, ulong>();
        private static Dictionary<ulong, HashSet<ulong>> _shares = new Dictionary<ulong, HashSet<ulong>>();
        private static HashSet<string> _exempt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void Awake()
        {
            Log = Logger;
            Instance = this;
            Enabled = Config.Bind("General", "Enabled", true, "Master switch.");
            DenyOnlyLog = Config.Bind("General", "DryRun", false, "If true, only log what WOULD be denied; block nothing.");
            LogDenials = Config.Bind("General", "LogDenials", true, "Log every denied action.");
            FailOpen = Config.Bind("General", "FailOpen", true, "If the acting player can't be identified, allow the action (true) or deny it (false).");
            TrustedIds = Config.Bind("General", "TrustedSteamIds", "", "Comma-separated Steam IDs (admins) that bypass all protection.");
            NotifyPlayer = Config.Bind("General", "NotifyPlayer", true, "Send the denied player a private 'Server:' chat line (max one per 3 s). Never sent in DryRun.");
            NotifyText = Config.Bind("General", "NotifyText", "That belongs to another player.", "Text of the deny notice.");
            LegacyOwners = Config.Bind("General", "LegacyOwners", "", "Map old brain ids (the bogus owner ids the game stored, e.g. 294) to Steam IDs, for players who have since respawned. Format: 294:7656...,493:7656...");
            Friends = Config.Bind("General", "Friends", "", "Written by the /addfriend and /removefriend chat commands (same format as Shares). Merged with Shares; safe to edit by hand.");
            Shares = Config.Bind("General", "Shares","", "Owner->friends allowances. Format: 7656...:7656...,7656...;7656...:7656...  (owner:friend,friend;owner2:friend)");
            ProtectItems = Config.Bind("Rules", "ProtectItems", true, "Block picking up / moving / merging / swapping items owned by someone else.");
            ProtectPlacing = Config.Bind("Rules", "ProtectPlacing", true, "Block putting items into someone else's containers/structures.");
            ProtectStructures = Config.Bind("Rules", "ProtectStructures", true, "Block interacting with / deconstructing / welding / using structures owned by someone else.");
            ProtectHumanInventories = Config.Bind("Rules", "ProtectHumanInventories", true, "Block taking items out of another player's inventory/body.");
            ClaimOnPickup = Config.Bind("Rules", "ClaimOnPickup", true, "Unowned items (owner 0) become owned by the first player who picks them up.");
            FriendBuildsToOwner = Config.Bind("Rules", "FriendBuildsToOwner", true, "A part a friend attaches to your building (nearest owned part within Commands.UnclaimLinkDistance is yours, and you have them as a friend) becomes yours, so you can still remove it.");
            InteractExemptTypes = Config.Bind("Rules", "InteractExemptTypes", "Door", "Comma-separated class names (incl. base classes) of structures anyone may use even if owned. Using means pressing buttons, and for doors also forcing them with a crowbar; it never allows dismantling. On doors only the open/close button is shared, not on/off or lock.");

            ZonesEnabled = Config.Bind("Zones", "Enabled", true, "Stop players building near someone else's base (see MinParts / Radius).");
            ZoneRadius = Config.Bind("Zones", "Radius", 250f, "Metres around a base's outermost parts where only the owner (and Shares friends) may build.");
            ZoneMinParts = Config.Bind("Zones", "MinParts", 20, "Building parts one player needs in one cluster before it counts as a protected base. Stops single-frame land grabs.");
            ZoneCountTypes = Config.Bind("Zones", "CountTypes", "Wall,Frame", "Class names (incl. base classes) that count as building parts. Roofs and floors are Wall pieces.");
            ZoneLinkDistance = Config.Bind("Zones", "LinkDistance", 10f, "Parts about this many metres apart (or closer) belong to the same base.");
            ZoneRefreshSeconds = Config.Bind("Zones", "RefreshSeconds", 30f, "How often the list of protected bases is rebuilt (min 5).");
            ZoneNotifyText = Config.Bind("Zones", "NotifyText", "You can't build this close to another player's base.", "Deny notice for building in someone else's base zone.");

            NoDropRadius = Config.Bind("Zones", "NoDropRadius", 50f, "Other players can't drop, throw or place loose items inside a protected base or within this many metres of it. Friends can; letting go of a dragged tank or crate always works. 0 = off.");
            NoDropNotifyText = Config.Bind("Zones", "NoDropNotifyText", "You can't drop things in or near another player's base.", "Deny notice for dropping something there.");
            DigRadius = Config.Bind("Zones", "DigRadius", 25f, "Other players can't dig or fill terrain within this many metres of any structure of a protected base. A square, not a circle, and at every height down to bedrock. Friends can. 0 = off.");
            DigNotifyText = Config.Bind("Zones", "DigNotifyText", "You can't dig this close to another player's base.", "Deny notice for digging there.");
            BaseOwnerPickup = Config.Bind("Zones", "OwnerPickup", true, "A base owner may take loose items other players left lying in or right beside (LinkDistance) their protected base.");
            CommandsEnabled = Config.Bind("Commands", "Enabled", true, "Chat commands /friends, /addfriend, /removefriend, /unclaim, /claim, /public, /private, /owner, /base, /help.");
            WelcomePopup = Config.Bind("Commands", "WelcomePopup", true, "Show each player the /help popup once, the first time they join. Players already shown are listed in itemprotection.welcomed.txt next to this file.");
            PublicRename = Config.Bind("Commands", "PublicRename", true, "/public puts \"PUBLIC - \" in front of the name shown when looking at it; /private takes it off again.");
            PublicColor = Config.Bind("Commands", "PublicColor", "Green", "/public paints it this colour; /private puts the old colour back. Blue, Gray, Green, Orange, Red, Yellow, White, Black, Brown, Khaki, Pink or Purple. Empty = don't paint.");
            DiscordInvite = Config.Bind("Commands", "DiscordInvite", "https://discord.gg/Xuk3mPzSjv", "Discord invite shown in /help and the welcome popup. Empty = no Discord line.");
            UnclaimLinkDistance = Config.Bind("Commands", "UnclaimLinkDistance", 3f, "/unclaim releases every part of yours within this many metres of another part of the building, starting from the one you look at.");

            SpawnGuardEnabled = Config.Bind("Spawning", "Enabled", true, "Limit what players can spawn with the console command 'thing spawn' (the game itself lets every player spawn anything).");
            SpawnAdmins = Config.Bind("Spawning", "AdminSteamIds", "", "Comma-separated Steam IDs that may spawn anything. Unlike General.TrustedSteamIds this does not bypass item/base protection. TrustedSteamIds may spawn anything too.");
            SpawnAllowedItems = Config.Bind("Spawning", "AllowedItems", "ItemCrowbar,ItemWrench,ItemScrewdriver,ItemWireCutters,ItemDrill,ItemAngleGrinder,ItemWeldingTorch,ItemPickaxe,ItemFlashlight,ItemDuctTape", "Item names everyone may spawn, so a stuck player can help themselves. Exact names, case-sensitive.");
            SpawnItemsPerHour = Config.Bind("Spawning", "ItemsPerHour", 10, "How many allowed items each player may spawn per hour (admins: no limit).");

            SpawnAwayFromBases = Config.Bind("Spawning", "AwayFromBases", true, "Players whose start location is in someone else's base zone (Zones.Radius) spawn somewhere free instead, with their lander and supplies. Respawning players land beside their own base if they have one. Assigned spawn points are left alone.");

            ExplosivesGuard = Config.Bind("Explosives", "Enabled", true, "Mining charges, dynamite and grenades fizzle when another player's structure is within the blast radius + SafeMargin.");
            ExplosivesMargin = Config.Bind("Explosives", "SafeMargin", 10f, "Extra metres around the blast (about 4-5 m) that must be free of other players' structures.");

            RocketControls = Config.Bind("Rockets", "ProtectControls", true, "Only a rocket's owner (whoever owns most of its parts) and their friends can link a data uplink to it, fly it or abandon it. Links to other players' rockets are cut.");
            RocketPads = Config.Bind("Rockets", "ProtectPads", true, "Rockets can only be sent to launch pads of their owner or a friend, pads nobody owns, and pads shared with /public.");

            DayMultiplier = Config.Bind("Time", "DayMultiplier", 2f, "How many times longer daylight lasts than normal (about 10 minutes). 1 = normal. Changes apply within a minute, no restart.");
            NightMultiplier = Config.Bind("Time", "NightMultiplier", 1.5f, "How many times longer the night lasts than normal (about 10 minutes). 1 = normal.");

            InactiveMode = Config.Bind("Inactive", "Mode", "List", "Players without a protected base (Zones.MinParts) who have not been on for Hours. Off = ignore them. List = only write in the log who would be removed. Remove = delete their body, items and structures, after copying the newest save to removed-players-backups. DryRun = true also only lists.");
            InactiveHours = Config.Bind("Inactive", "Hours", 48f, "Hours without joining. Only time the server is running counts, and counting starts when this version is first installed (kept in itemprotection.away.txt).");
            InactiveKeepFriends = Config.Bind("Inactive", "KeepFriends", true, "Never remove a player who is a friend (/addfriend) of someone with a protected base: they may live there.");
            InactiveMaxThings = Config.Bind("Inactive", "MaxThings", 300, "Don't remove a player who owns more things than this; write it in the log instead, so a person can decide.");

            RestartEnabled = Config.Bind("Restart", "Enabled", false, "Restart at Times if nobody is online, else wait for them to leave (see MaxWaitMinutes). Saves, then asks AMP to stop, update, back up and start the server. Needs AmpToken and a \"Webhook Event Received\" trigger in AMP's schedule. Called off if the save fails.");
            RestartTimes = Config.Bind("Restart", "Times", "10:00,22:00", "Times of day, 24-hour clock, separated by commas.");
            RestartMaxWait = Config.Bind("Restart", "MaxWaitMinutes", 60f, "With players online at the set time, wait up to this many minutes for the server to be empty (5 minutes with nobody on). After that players are warned 10 and 5 minutes, 1 minute and 10 seconds ahead and it restarts anyway. 0 = start the warnings at the set time.");
            RestartUtcOffset = Config.Bind("Restart", "UtcOffset", 10f, "How many hours the clock used in Times is ahead of UTC. 10 = Brisbane. No daylight saving.");
            RestartAmpUrl = Config.Bind("Restart", "AmpUrl", "http://127.0.0.1:8083/API/WebhookPlugin/TriggerWebhookEvent", "AMP's webhook address. Must be https unless it is on this machine.");
            RestartAmpToken = Config.Bind("Restart", "AmpToken", "", "Secret bearer token made in AMP's webhook settings. Never share this file with the token in it.");

            Config.SettingChanged += (s, e) => Reload();
            Reload();

            var h = new Harmony(Guid);
            h.PatchAll(typeof(Plugin).Assembly);
            // Reload config when the file is edited on disk.
            _cfgPath = Config.ConfigFilePath;
            try { _cfgStamp = System.IO.File.GetLastWriteTimeUtc(_cfgPath); } catch { }
            Log.LogInfo("ItemProtection loaded. Enabled=" + Enabled.Value + " DryRun=" + DenyOnlyLog.Value);
        }

        private static string _cfgPath; private static DateTime _cfgStamp; private static float _nextPoll; private static bool _dayFailed;
        private void Update() { Pulse(); }

        /// <summary>
        /// Per-frame work (zone refresh, config reload). BaseUnityPlugin.Update never runs on this dedicated server,
        /// so P_Pulse also calls this from NetworkManager.ManagerUpdate. Safe to call from both: it is time-throttled.
        /// </summary>
        internal static void Pulse()
        {
            BaseZones.Tick();
            SpawnPlace.Tick();
            try { DayLength.Tick(); }
            catch (Exception ex) { if (!_dayFailed) Log.LogWarning("DayLength failed: " + ex.Message); _dayFailed = true; }
            try { Welcome.Tick(); }
            catch (Exception ex) { Log.LogWarning("Welcome popup failed: " + ex.Message); }
            try { Inactive.Tick(); }
            catch (Exception ex) { Log.LogWarning("Inactive players check failed: " + ex.Message); }
            try { RocketGuard.Tick(); }
            catch (Exception ex) { Log.LogWarning("Rocket check failed: " + ex.Message); }
            try { ScheduledRestart.Tick(); }
            catch (Exception ex) { Log.LogWarning("Scheduled restart failed: " + ex.Message); }
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + 60f;
            try
            {
                var t = System.IO.File.GetLastWriteTimeUtc(_cfgPath);
                if (t != _cfgStamp) { _cfgStamp = t; Instance.Config.Reload(); Reload(); Log.LogInfo("Config reloaded. Enabled=" + Enabled.Value + " DryRun=" + DenyOnlyLog.Value); }
            }
            catch { }
        }

        internal static void Reload()
        {
            _trusted = new HashSet<ulong>();
            foreach (var t in TrustedIds.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (ulong.TryParse(t, out var id)) _trusted.Add(id);

            _legacy = new Dictionary<ulong, ulong>();
            foreach (var entry in LegacyOwners.Value.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = entry.Split(':');
                if (p.Length == 2 && ulong.TryParse(p[0].Trim(), out var oldId) && ulong.TryParse(p[1].Trim(), out var steam) && IsRealOwner(steam)) _legacy[oldId] = steam;
            }

            // Shares (hand-edited) and Friends (written by chat commands) are merged into one allowance table.
            _shares = ParseShares(Shares.Value);
            foreach (var kv in ParseShares(Friends.Value))
            {
                if (!_shares.TryGetValue(kv.Key, out var set)) _shares[kv.Key] = set = new HashSet<ulong>();
                set.UnionWith(kv.Value);
            }

            _exempt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in InteractExemptTypes.Value.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                _exempt.Add(n.Trim());

            SpawnGuard.Reload();
            BaseZones.Reload();
        }

        /// <summary>Parse "owner:friend,friend;owner2:friend". Repeated owners are merged.</summary>
        internal static Dictionary<ulong, HashSet<ulong>> ParseShares(string value)
        {
            var result = new Dictionary<ulong, HashSet<ulong>>();
            foreach (var entry in (value ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = entry.Split(':');
                if (parts.Length != 2 || !ulong.TryParse(parts[0].Trim(), out var owner)) continue;
                if (!result.TryGetValue(owner, out var set)) result[owner] = set = new HashSet<ulong>();
                foreach (var f in parts[1].Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    if (ulong.TryParse(f, out var fid)) set.Add(fid);
            }
            return result;
        }

        internal static string FormatShares(Dictionary<ulong, HashSet<ulong>> shares)
        {
            var entries = new List<string>();
            foreach (var kv in shares)
                if (kv.Value.Count > 0) entries.Add(kv.Key + ":" + string.Join(",", kv.Value));
            return string.Join(";", entries);
        }

        // ---------------- decision logic ----------------

        /// <summary>Steam ID of the player who sent the message currently being processed, or 0 if unknown.</summary>
        internal static ulong Actor(long hostId, params Thing[] hints)
        {
            Client c = null;
            try { c = Client.Find(hostId); } catch { }
            if (c != null && c.ClientId != 0) return c.ClientId;
            foreach (var t in hints)
            {
                if (t == null) continue;
                Human h = t as Human ?? t.RootParentHuman;
                if (h != null && h.OwnerClientId != 0) return h.OwnerClientId;
            }
            return 0;
        }

        // Real Steam64 IDs start at 76561197960265728. Smaller values (e.g. legacy/local ids like 294 in old saves)
        // are not players, so treat them as "unowned".
        internal const ulong MinSteamId = 76561197960265728UL;
        internal static bool IsRealOwner(ulong id) => id >= MinSteamId;

        /// <summary>
        /// The game's build code stores the builder's Brain ReferenceId (e.g. 294) as owner instead of the Steam ID.
        /// Map such legacy values back to the real Steam ID via the Brain thing; returns 0 if it can't be resolved.
        /// </summary>
        internal static ulong ResolveOwner(ulong owner)
        {
            if (owner == 0 || IsRealOwner(owner)) return owner;
            if (_legacy.TryGetValue(owner, out var mapped)) return mapped;
            try
            {
                var brain = Thing.Find<Brain>((long)owner);
                if (brain != null && IsRealOwner(brain.ClientId)) return brain.ClientId;
            }
            catch { }
            return 0;
        }

        internal static bool Allowed(ulong owner, ulong actor)
        {
            owner = ResolveOwner(owner);
            if (owner == 0 || owner == actor) return true;
            if (_shares.TryGetValue(owner, out var set) && set.Contains(actor)) return true;
            return false;
        }

        /// <summary>Returns the foreign owner blocking `actor` from touching `t` (checking containing parents too), or 0.
        /// Things inside a public structure (/public) are free to use; `publicOk` = the public structure itself is too.</summary>
        internal static ulong ForeignOwner(Thing t, ulong actor, bool publicOk = false)
        {
            int guard = 0;
            Thing cur = t;
            while (cur != null && guard++ < 16)
            {
                if (cur is Human)
                {
                    if (!ProtectHumanInventories.Value || ReferenceEquals(cur, t)) break;
                    if (!Allowed(cur.OwnerClientId, actor)) return cur.OwnerClientId;
                    break;
                }
                if ((publicOk || !ReferenceEquals(cur, t)) && PublicThings.IsPublic(cur)) return 0;
                if (!Allowed(cur.OwnerClientId, actor)) return ResolveOwner(cur.OwnerClientId);
                var dt = cur as DynamicThing;
                cur = dt?.ParentSlot?.Parent;
            }
            return 0;
        }

        internal static bool IsTrusted(ulong actor) => _trusted.Contains(actor);

        private static bool IsExempt(Thing t)
        {
            for (Type ty = t.GetType(); ty != null && ty != typeof(object); ty = ty.BaseType)
                if (_exempt.Contains(ty.Name)) return true;
            return false;
        }

        private static readonly Dictionary<string, int> _lastLog = new Dictionary<string, int>();

        /// <summary>True = block the action.</summary>
        internal static bool Deny(string what, ulong actor, Thing target, ulong owner, string notice = null)
        {
            if (LogDenials.Value)
            {
                string key = what + actor + (target != null ? target.ReferenceId : 0);
                int now = Environment.TickCount;
                if (!_lastLog.TryGetValue(key, out var last) || now - last > 2000)
                {
                    if (_lastLog.Count > 2000) _lastLog.Clear(); // keep the throttle table bounded on long uptimes
                    _lastLog[key] = now;
                    Log.LogInfo((DenyOnlyLog.Value ? "[DRY-RUN] would deny " : "DENIED ") + what + ": actor=" + actor +
                                " target=" + (target != null ? target.GetType().Name + "#" + target.ReferenceId : "null") + " owner=" + owner);
                }
            }
            if (DenyOnlyLog.Value) return false;
            Notify(actor, notice ?? NotifyText.Value);
            return true;
        }

        private static readonly Dictionary<ulong, int> _lastNotice = new Dictionary<ulong, int>();

        /// <summary>
        /// Tell the denied player why, as a "Server:" chat line sent only to them. This is the same ChatMessage
        /// (HumanId -1, DisplayName "Server") the game's own `say` command broadcasts from a dedicated server;
        /// we just send it to one client. At most one notice per player every 3 s.
        /// </summary>
        private static void Notify(ulong actor, string text)
        {
            if (!NotifyPlayer.Value || actor == 0 || string.IsNullOrEmpty(text)) return;
            int now = Environment.TickCount;
            if (_lastNotice.TryGetValue(actor, out var last) && now - last < 3000) return;
            _lastNotice[actor] = now;
            Tell(Client.Find(actor), text);
        }

        /// <summary>Private "Server:" chat line to one client (no throttle). Never throws.</summary>
        internal static void Tell(Client c, string text)
        {
            if (c == null || string.IsNullOrEmpty(text)) return;
            try
            {
                NetworkServer.SendToClient(new ChatMessage { HumanId = -1, DisplayName = "Server", ChatText = text },
                    NetworkChannel.GeneralTraffic, c);
            }
            catch (Exception ex) { Log.LogWarning("Chat message failed: " + ex.Message); }
        }

        /// <summary>
        /// Centre-screen popup with an OK button on one client: the game's own AnnounceMessage (what the `announce`
        /// console command sends), whose client handler shows it in the ConfirmationPanel titled "Server Announcement".
        /// Returns false if it could not be sent.
        /// </summary>
        internal static bool Popup(Client c, string text)
        {
            if (c == null || string.IsNullOrEmpty(text)) return false;
            try { NetworkServer.SendToClient(new AnnounceMessage { AnnounceText = text }, NetworkChannel.GeneralTraffic, c); return true; }
            catch (Exception ex) { Log.LogWarning("Popup failed: " + ex.Message); return false; }
        }

        /// <summary>Core check for an action on an item/container. Returns true if the action must be blocked.</summary>
        internal static bool BlockItemAction(string what, long hostId, Thing target, Thing actorHint = null, Thing destination = null)
        {
            if (!Enabled.Value || target == null) return false;
            // Fallback order matters if SenderPatch ever fails: the destination's holder (e.g. the player taking
            // the item) is a better guess than the target's holder, which is often the victim.
            ulong actor = Actor(hostId, actorHint, destination, target);
            if (actor == 0) return !FailOpen.Value && Deny(what + "(unknown actor)", 0, target, 0);
            if (_trusted.Contains(actor)) return false;

            if (ProtectItems.Value)
            {
                ulong o = ForeignOwner(target, actor);
                if (o != 0) return Deny(what, actor, target, o);
            }
            if (ProtectPlacing.Value && destination != null)
            {
                ulong o = ForeignOwner(destination, actor, publicOk: true);
                if (o != 0) return Deny(what + "(place)", actor, destination, o);
            }
            return false;
        }

        internal static bool BlockStructureAction(string what, long hostId, Thing target, Thing actorHint, bool honourExempt = true, bool publicOk = false)
        {
            if (!Enabled.Value || !ProtectStructures.Value || target == null) return false;
            ulong actor = Actor(hostId, actorHint, target);
            if (actor == 0) return !FailOpen.Value && Deny(what + "(unknown actor)", 0, target, 0);
            if (_trusted.Contains(actor)) return false;
            if (honourExempt && IsExempt(target)) return false;
            ulong o = ForeignOwner(target, actor, publicOk);
            if (o != 0) return Deny(what, actor, target, o);
            return false;
        }

        /// <summary>
        /// Settings-style change (rename, paint, logic value) on any thing: items go through the item rules,
        /// everything else through the structure rules. InteractExemptTypes is NOT honoured here: "anyone may
        /// open my door" should not mean "anyone may rename, repaint or re-lock my door".
        /// </summary>
        internal static bool BlockThingAction(string what, long hostId, Thing target)
        {
            if (target == null) return false;
            return target is DynamicThing
                ? BlockItemAction(what, hostId, target)
                : BlockStructureAction(what, hostId, target, null, honourExempt: false);
        }

        /// <summary>
        /// May InteractExemptTypes apply to this button press? On doors only to a normal open/close press, which the
        /// game refuses when the door is locked or needs an access card. Not to on/off (switching a door off lets a
        /// crowbar open it), the lock itself, or messages that set a state directly (these skip the lock check; the
        /// stock client never sends them for doors). So whatever lock the owner builds keeps working.
        /// </summary>
        internal static bool UseIsShareable(Thing target, bool normalPress, int interactionId)
        {
            if (!(target is Door)) return true;
            var list = target.Interactables;
            return normalPress && list != null && interactionId >= 0 && interactionId < list.Count
                && list[interactionId].Action == InteractableType.Open;
        }

        /// <summary>The interactable a message refers to, or null.</summary>
        internal static Interactable InteractableOf(Thing t, int id) =>
            t?.Interactables != null && id >= 0 && id < t.Interactables.Count ? t.Interactables[id] : null;

        /// <summary>
        /// May this press be done by anyone on a public structure? Everything except its lock, which stays the owner's.
        /// Doors have their own rules (UseIsShareable).
        /// </summary>
        internal static bool PublicPress(Thing t, int id)
        {
            var i = InteractableOf(t, id);
            return i != null && i.Action != InteractableType.Lock && !(t is Door);
        }

        /// <summary>
        /// May InteractExemptTypes apply to this tool use? Only to forcing a finished door with a crowbar (the game
        /// refuses that while the door is locked or powered). Every other tool use changes or dismantles the thing.
        /// </summary>
        internal static bool ToolIsShareable(Thing target, Thing attacker, int handSlot)
        {
            if (!(target is Door door) || !door.IsStructureCompleted || !door.AllowInteraction) return false;
            return attacker?.Slots != null && handSlot >= 0 && handSlot < attacker.Slots.Count
                && attacker.Slots[handSlot]?.Get() is Crowbar;
        }

        internal static void MaybeClaim(Thing item, Thing destination, long hostId)
        {
            // ResolveOwner, not IsRealOwner: a legacy owner (Brain ReferenceId) that maps to a real player is still
            // owned, so a trusted admin or a shared friend moving it must not take ownership away from that player.
            if (!Enabled.Value || !ClaimOnPickup.Value || item == null || ResolveOwner(item.OwnerClientId) != 0) return;
            // Never claim creatures (chickens etc. are pick-up-able Entities): the game's Entity.GetClientEntity(steamId)
            // finds a player's own entity by OwnerClientId (days-lived display), and a claimed chicken could match first.
            if (item is Entity) return;
            Human h = destination as Human ?? destination?.RootParentHuman;
            if (h == null || h.OwnerClientId == 0) return;
            item.OwnerClientId = h.OwnerClientId;
        }
    }

    // Poll-based config reloader (avoids depending on FileSystemWatcher behaviour under Unity mono).
    internal class FileSystemWatcherShim
    {
        public FileSystemWatcherShim(string path, Action onChange)
        {
            try
            {
                var w = new System.IO.FileSystemWatcher(System.IO.Path.GetDirectoryName(path), System.IO.Path.GetFileName(path));
                w.NotifyFilter = System.IO.NotifyFilters.LastWrite;
                w.Changed += (s, e) => { try { onChange(); } catch { } };
                w.EnableRaisingEvents = true;
                GC.KeepAlive(w);
                _w = w;
            }
            catch (Exception ex) { Plugin.Log.LogWarning("Config watcher unavailable: " + ex.Message); }
        }
        private readonly System.IO.FileSystemWatcher _w;
    }

    // Drives Plugin.Pulse() every frame on the main thread (Plugin.Update is not called on the dedicated server).
    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.ManagerUpdate))]
    internal static class P_Pulse
    {
        static void Postfix()
        {
            try { Plugin.Pulse(); }
            catch (Exception ex) { Plugin.Log.LogWarning("Pulse failed: " + ex.Message); }
        }
    }

    // ---------------- identify the sender of each network message ----------------
    // NetworkManager.ReceiveEvents passes the static _hostId (always -1 on a server) to every
    // message's Process(hostId). Swap that argument for the sender's RakNet GUID (local #3) so
    // Client.Find(hostId) resolves the real sending player.
    [HarmonyPatch]
    internal static class SenderPatch
    {
        static MethodBase TargetMethod() => AccessTools.Method(typeof(NetworkManager), "ReceiveEvents");

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instrs)
        {
            var list = new List<CodeInstruction>(instrs);
            var hostField = AccessTools.Field(typeof(NetworkManager), "_hostId");
            var handle = AccessTools.Method(typeof(NetworkManager), "HandleGeneralTraffic");
            int replaced = 0;
            for (int i = 2; i < list.Count; i++)
            {
                if (list[i].Calls(handle) && list[i - 2].LoadsField(hostField) && list[i - 1].opcode == OpCodes.Ldloc_2)
                {
                    // keep labels of the original instruction
                    var repl = new CodeInstruction(OpCodes.Ldloc_3);
                    repl.labels.AddRange(list[i - 2].labels);
                    list[i - 2] = repl;
                    replaced++;
                }
            }
            if (replaced == 1) Plugin.Log.LogInfo("SenderPatch: hostId now carries the sender connection id.");
            else Plugin.Log.LogError("SenderPatch: expected 1 call site, patched " + replaced + ". Falling back to content-derived actor.");
            return list;
        }
    }

    // ---------------- message guards ----------------

    // The client sends its Brain.ReferenceId as "CreatorSteamId", which becomes the structure's owner.
    // Replace it with the verified Steam ID of the connection that actually sent the message.
    [HarmonyPatch(typeof(CreateStructureMessage), nameof(CreateStructureMessage.Process))]
    internal static class P_CreateStructure
    {
        static void Prefix(CreateStructureMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation || !Plugin.Enabled.Value) return;
            Client c = null;
            try { c = Client.Find(hostId); } catch { }
            if (c != null && c.ClientId != 0)
                __instance.CreatorSteamId = BaseZones.BuildOwner(c.ClientId, "Build", BaseZones.ToWorld(__instance.LocalPosition));
        }
    }

    // Same game bug as CreateStructureMessage: CableGun sends ParentBrain.ReferenceId as "CreatorSteamId",
    // so every cable run placed with the cable gun got a garbage owner.
    [HarmonyPatch(typeof(PlaceCableRunMessage), nameof(PlaceCableRunMessage.Process))]
    internal static class P_PlaceCableRun
    {
        static void Prefix(PlaceCableRunMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation || !Plugin.Enabled.Value) return;
            Client c = null;
            try { c = Client.Find(hostId); } catch { }
            if (c != null && c.ClientId != 0)
                __instance.CreatorSteamId = BaseZones.BuildOwner(c.ClientId, "CableRun",
                    BaseZones.ToWorld(__instance.Origin), BaseZones.ToWorld(__instance.End));
        }
    }

    // ---- settings-style changes: logic values, rename, paint ----
    // Only the SetLogic* messages that change state ON THE SERVER are patched. The others
    // (Writer, BatchWriter, BatchReader, BatchSlotReader, SlotReader, ReagentReader, Mirror, Transmitter,
    // Processor, Lfo, StepSequencer) start with a RunSimulation check that makes them a no-op on the
    // server: they are server->client sync messages, so guarding them would do nothing.

    // Labeller and hash generator writing a value to a device ("Setting", "On", ...).
    [HarmonyPatch(typeof(SetLogicFromClient), nameof(SetLogicFromClient.Process))]
    internal static class P_SetLogicFromClient
    {
        static bool Prefix(SetLogicFromClient __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("SetLogicFromClient", hostId, Thing.Find<Thing>(__instance.LogicId));
        }
    }

    // Rocket motherboard writing a logic value to a device.
    [HarmonyPatch(typeof(SetLogicValueMessage), nameof(SetLogicValueMessage.Process))]
    internal static class P_SetLogicValue
    {
        static bool Prefix(SetLogicValueMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("SetLogicValue", hostId, Thing.Find<Thing>(__instance.DeviceReferenceId));
        }
    }

    // Not sent by the stock client in this build, but it has no side check, so a modified client could
    // re-point someone else's logic reader. Only the reader is checked: reading a device changes nothing.
    [HarmonyPatch(typeof(SetLogicReaderMessage), nameof(SetLogicReaderMessage.Process))]
    internal static class P_SetLogicReader
    {
        static bool Prefix(SetLogicReaderMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("SetLogicReader", hostId, Thing.Find<Thing>(__instance.LogicReaderId));
        }
    }

    [HarmonyPatch(typeof(ThingRenameMessage), nameof(ThingRenameMessage.Process))]
    internal static class P_Rename
    {
        static bool Prefix(ThingRenameMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("Rename", hostId, Thing.Find<Thing>(__instance.ThingId));
        }
    }

    [HarmonyPatch(typeof(ThingColorMessage), nameof(ThingColorMessage.Process))]
    internal static class P_Color
    {
        static bool Prefix(ThingColorMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("Color", hostId, Thing.Find<Thing>(__instance.ThingId));
        }
    }

    [HarmonyPatch(typeof(MoveToSlotMessage), nameof(MoveToSlotMessage.Process))]
    internal static class P_MoveToSlot
    {
        static bool Prefix(MoveToSlotMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true; // clients never filter
            var child = Thing.Find<DynamicThing>(__instance.ChildId);
            var parent = Thing.Find<Thing>(__instance.ParentId);
            if (child == null || parent == null || child is Human) return true;
            PublicThings.Release(child);
            BaseZones.ReleaseLitter(hostId, child);
            if (Plugin.BlockItemAction("MoveToSlot", hostId, child, null, parent)) return false;
            Plugin.MaybeClaim(child, parent, hostId);
            return true;
        }
    }

    [HarmonyPatch(typeof(SwapSlotsMessage), nameof(SwapSlotsMessage.Process))]
    internal static class P_SwapSlots
    {
        static bool Prefix(SwapSlotsMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var p1 = Thing.Find<Thing>(__instance.ThingId1);
            var p2 = Thing.Find<Thing>(__instance.ThingId2);
            if (p1 == null || p2 == null) return true;
            Thing i1 = SlotOccupant(p1, __instance.SlotId1), i2 = SlotOccupant(p2, __instance.SlotId2);
            bool free1 = PublicThings.Release(i1), free2 = PublicThings.Release(i2);
            if (i1 != null && Plugin.BlockItemAction("SwapSlots", hostId, i1, null, p2)) return false;
            if (i2 != null && Plugin.BlockItemAction("SwapSlots", hostId, i2, null, p1)) return false;
            if (free1) Plugin.MaybeClaim(i1, p2, hostId); // taken out of a public container
            if (free2) Plugin.MaybeClaim(i2, p1, hostId);
            return true;
        }
        static Thing SlotOccupant(Thing parent, int slot) =>
            parent.Slots != null && slot >= 0 && slot < parent.Slots.Count ? parent.Slots[slot]?.Get() : null;
    }

    [HarmonyPatch(typeof(MoveToWorldMessage), nameof(MoveToWorldMessage.Process))]
    internal static class P_MoveToWorld
    {
        static bool Prefix(MoveToWorldMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var child = Thing.Find<DynamicThing>(__instance.ChildId);
            if (child == null || child is Human) return true;
            PublicThings.Release(child);
            if (Plugin.BlockItemAction("MoveToWorld", hostId, child)) return false;
            if (BaseZones.BlockDrop(hostId, child, __instance.IsPrecisionPlacement ? __instance.Position : (UnityEngine.Vector3?)null)) return false;
            if (Plugin.Enabled.Value) ExplosiveGuard.Claim(child, Plugin.Actor(hostId));
            return true;
        }
    }

    [HarmonyPatch(typeof(MergeStackablesMessage), nameof(MergeStackablesMessage.Process))]
    internal static class P_Merge
    {
        static bool Prefix(MergeStackablesMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var parent = Thing.Find<Thing>(__instance.ParentItemId);
            var child = Thing.Find<Thing>(__instance.ChildItemId);
            PublicThings.Release(child);
            PublicThings.Release(parent);
            BaseZones.ReleaseLitter(hostId, child as DynamicThing);
            if (child != null && Plugin.BlockItemAction("Merge", hostId, child, null, parent)) return false;
            if (parent != null && Plugin.BlockItemAction("Merge", hostId, parent, child)) return false;
            return true;
        }
    }

    [HarmonyPatch(typeof(UseStackableMessage), nameof(UseStackableMessage.Process))]
    internal static class P_UseStackable
    {
        static bool Prefix(UseStackableMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var t = Thing.Find<Thing>(__instance.ReferenceId);
            PublicThings.Release(t);
            return !Plugin.BlockItemAction("UseStackable", hostId, t);
        }
    }

    [HarmonyPatch(typeof(SortContentsMessage), nameof(SortContentsMessage.Process))]
    internal static class P_Sort
    {
        static bool Prefix(SortContentsMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var t = Thing.Find<Thing>(__instance.ThingId1);
            return !Plugin.BlockStructureAction("SortContents", hostId, t, null, publicOk: true);
        }
    }

    [HarmonyPatch(typeof(InteractionMessage), nameof(InteractionMessage.Process))]
    internal static class P_Interaction
    {
        static bool Prefix(InteractionMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var dest = Thing.Find<Thing>(__instance.InteractWith ? __instance.DestinationId : __instance.SourceId);
            var src = Thing.Find<Thing>(__instance.SourceId);
            if (dest == null) return true;
            // When InteractWith: Source is the acting human (or its held item) and Destination is the target.
            PublicThings.Release(dest);
            if (Plugin.BlockStructureAction("Interact", hostId, dest, __instance.InteractWith ? src : null,
                Plugin.UseIsShareable(dest, __instance.InteractWith, __instance.InteractionId),
                Plugin.PublicPress(dest, __instance.InteractionId))) return false;
            // Clicking a slot takes, swaps or stacks what is in it, without any MoveToSlot message.
            var taken = __instance.InteractWith ? Plugin.InteractableOf(dest, __instance.InteractionId)?.Slot?.Get() : null;
            if (taken != null && PublicThings.Release(taken)) Plugin.MaybeClaim(taken, src, hostId);
            return true;
        }
    }

    [HarmonyPatch(typeof(RequestInteractionToServer), nameof(RequestInteractionToServer.Process))]
    internal static class P_RequestInteraction
    {
        static bool Prefix(RequestInteractionToServer __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var t = Thing.Find<Thing>(__instance.InteractThingId);
            return !Plugin.BlockStructureAction("RequestInteraction", hostId, t, null,
                Plugin.UseIsShareable(t, false, __instance.InteractionId),
                Plugin.PublicPress(t, __instance.InteractionId));
        }
    }

    [HarmonyPatch(typeof(AttackWithMessage), nameof(AttackWithMessage.Process))]
    internal static class P_Attack
    {
        static bool Prefix(AttackWithMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            var attacker = Thing.Find(__instance.AttackParentId);
            var target = Thing.Find(__instance.TargetId);
            if (target == null || target is Human) return true;
            if (ExplosiveGuard.BlockTankConnect(hostId, target, attacker)) return false;
            // Structures: deconstruct/weld/etc. Items: tools used on someone else's items.
            if (target is DynamicThing)
                return !Plugin.BlockItemAction("AttackWith", hostId, target, attacker);
            return !Plugin.BlockStructureAction("AttackWith", hostId, target, attacker,
                Plugin.ToolIsShareable(target, attacker, __instance.ActiveHandSlotId));
        }
    }

    // Which access cards open a door or device. Without this anyone could give their own card access.
    [HarmonyPatch(typeof(AccessChangeFromClient), nameof(AccessChangeFromClient.Process))]
    internal static class P_AccessChange
    {
        static bool Prefix(AccessChangeFromClient __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockThingAction("AccessChange", hostId, Thing.Find<Thing>(__instance.ThingId));
        }
    }
}
