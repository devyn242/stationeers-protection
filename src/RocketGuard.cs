using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Assets.Scripts;
using Assets.Scripts.GridSystem;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Motherboards;
using Assets.Scripts.Objects.Pipes;
using HarmonyLib;
using Networks;
using Objects.Rockets;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Rockets: only the owner and their friends can link to a rocket, fly it or abandon it, and rockets can only be
    /// sent to launch pads of their owner, a friend, nobody, or pads shared with /public.
    /// </summary>
    internal static class RocketGuard
    {
        private const float SweepSeconds = 10f, RepeatSeconds = 60f;

        /// <summary>Player whose rocket message is being processed on the main thread (0 = none, e.g. a logic chip).</summary>
        internal static ulong CurrentUser;
        /// <summary>The screwdriver click being processed goes backwards through the list of rockets.</summary>
        internal static bool AltKey;

        private static int _mainThread;
        private static float _nextSweep;
        private static readonly ConcurrentQueue<KeyValuePair<RocketAvionicsDevice, SpaceMapNode>> _later =
            new ConcurrentQueue<KeyValuePair<RocketAvionicsDevice, SpaceMapNode>>();
        private static readonly Dictionary<string, float> _reported = new Dictionary<string, float>();

        // ---------------- owners ----------------

        /// <summary>Whoever owns the most parts (0 = nobody). So one part added by someone else doesn't change it.</summary>
        internal static ulong OwnerOf(Rocket rocket)
        {
            var net = rocket?.RocketNetwork;
            if (net == null) return 0;
            var owners = new List<ulong>();
            foreach (var part in net.StructureList) if (part is Thing t) owners.Add(Plugin.ResolveOwner(t.OwnerClientId));
            foreach (var part in net.Internals) if (part is Thing t) owners.Add(Plugin.ResolveOwner(t.OwnerClientId));
            return Majority(owners);
        }

        /// <summary>Most frequent real owner; unowned parts don't count. A tie goes to the lowest id, so it is stable.</summary>
        internal static ulong Majority(IEnumerable<ulong> owners)
        {
            var count = new Dictionary<ulong, int>();
            ulong best = 0;
            int most = 0;
            foreach (ulong o in owners)
            {
                if (o == 0) continue;
                count.TryGetValue(o, out int n);
                count[o] = n + 1;
            }
            foreach (var kv in count)
                if (kv.Value > most || (kv.Value == most && kv.Key < best)) { best = kv.Key; most = kv.Value; }
            return best;
        }

        // ---------------- flying and abandoning ----------------

        /// <summary>True = block a rocket manager button.</summary>
        internal static bool BlockControl(string what, long hostId, Rocket rocket, Thing device)
        {
            if (!Plugin.Enabled.Value || !Plugin.RocketControls.Value || rocket == null) return false;
            ulong actor = Plugin.Actor(hostId);
            if (actor == 0) return !Plugin.FailOpen.Value && Plugin.Deny(what + "(unknown actor)", 0, device, 0);
            if (Plugin.IsTrusted(actor)) return false;
            ulong owner = OwnerOf(rocket);
            return !Plugin.Allowed(owner, actor) && Plugin.Deny(what, actor, device, owner, "That rocket belongs to another player.");
        }

        internal static bool BlockControl(string what, long hostId, long avionicsId)
        {
            var avionics = Referencable.Find<RocketAvionicsDevice>(avionicsId);
            return avionics != null && BlockControl(what, hostId, avionics.Rocket, avionics);
        }

        /// <summary>True = block using somebody else's rocket manager. One in a public computer is free to use.</summary>
        internal static bool BlockManager(string what, long hostId, long motherboardId)
        {
            var board = Referencable.Find<RocketMotherboard>(motherboardId);
            if (board == null || !Plugin.RocketControls.Value || PublicThings.IsPublic(board.ParentSlot?.Parent)) return false;
            return Plugin.BlockItemAction(what, hostId, board);
        }

        /// <summary>True = block taking a launch pad of somebody else off the space map.</summary>
        internal static bool BlockNode(string what, long hostId, long nodeId) =>
            Plugin.RocketControls.Value && Plugin.BlockThingAction(what, hostId, Referencable.Find<SpaceMapNode>(nodeId)?.Owner as Thing);

        // ---------------- launch pads ----------------

        /// <summary>May this rocket go to this pad? The player at the controls counts too: a friend may bring your rocket to their pad.</summary>
        internal static bool PadAllowed(ulong padOwner, bool isPublic, ulong rocketOwner, ulong pilot) =>
            padOwner == 0 || isPublic || Plugin.Allowed(padOwner, rocketOwner) || (pilot != 0 && Plugin.Allowed(padOwner, pilot))
            || Plugin.IsTrusted(rocketOwner) || Plugin.IsTrusted(pilot);

        /// <summary>
        /// Before a rocket gets a new destination, from the rocket manager or from logic. True = don't set it (now).
        /// Logic can run on another thread, where owners can't be looked up safely, so that is redone on the main thread.
        /// </summary>
        internal static bool BlockDestination(RocketAvionicsDevice avionics, SpaceMapNode node)
        {
            if (!Plugin.Enabled.Value || !Plugin.RocketPads.Value) return false;
            var pad = node?.Owner as Thing;
            var rocket = avionics.Rocket;
            if (ReferenceEquals(pad, null) || rocket == null) return false; // space, or "stay here"
            // Turning back to the pad it came from is always possible.
            if (rocket.TargetNode == node || rocket.CurrentNode == node) return false;
            if (Thread.CurrentThread.ManagedThreadId != _mainThread)
            {
                if (_later.Count < 1000) _later.Enqueue(new KeyValuePair<RocketAvionicsDevice, SpaceMapNode>(avionics, node));
                return true;
            }

            ulong padOwner = Plugin.ResolveOwner(pad.OwnerClientId);
            ulong rocketOwner = OwnerOf(rocket);
            ulong pilot = CurrentUser;
            if (PadAllowed(padOwner, PublicThings.IsPublic(pad), rocketOwner, pilot)) return false;
            // A logic chip repeats itself many times a second: block every time, report once a minute.
            if (pilot == 0 && !FirstReport("pad" + rocket.ReferenceId + "/" + pad.ReferenceId)) return !Plugin.DenyOnlyLog.Value;
            return Plugin.Deny("RocketDestination", pilot != 0 ? pilot : rocketOwner, pad, padOwner,
                "That launch pad belongs to another player. They can share it with /public.");
        }

        // ---------------- data links ----------------

        /// <summary>
        /// May this uplink be linked to this rocket? Judged by the uplink's owner, because the link stays after the
        /// player leaves. An uplink nobody owns can only link to a rocket nobody owns: anyone could use it.
        /// </summary>
        internal static bool LinkAllowed(RocketDataUpLink uplink, ITransmitDataNetworkDevices target, out ulong uplinkOwner, out ulong rocketOwner)
        {
            uplinkOwner = Plugin.ResolveOwner(uplink.OwnerClientId);
            rocketOwner = 0;
            if (!(target is RocketDataDownLink link)) return true;
            rocketOwner = OwnerOf(link.RocketNetwork?.Rocket);
            if (rocketOwner == 0) rocketOwner = Plugin.ResolveOwner(link.OwnerClientId);
            return Plugin.Allowed(rocketOwner, uplinkOwner) || Plugin.IsTrusted(uplinkOwner);
        }

        private static bool LinksOn => Plugin.Enabled.Value && Plugin.RocketControls.Value && GameManager.RunSimulation
            && GameManager.GameState == GameState.Running;

        /// <summary>
        /// The game links an uplink to the next rocket in the list of all rockets. Skip the ones that are off limits,
        /// so players can still reach their own.
        /// </summary>
        internal static void FilterLink(RocketDataUpLink uplink, ref ITransmitDataNetworkDevices target)
        {
            if (target == null || !LinksOn || LinkAllowed(uplink, target, out var user, out var owner)) return;
            if (!Plugin.DenyOnlyLog.Value)
            {
                var all = RocketDataDownLink.AllITransmitDataNetworkDevices;
                var next = target;
                for (int i = all.Count; i > 0; i--)
                {
                    next = Logicable.GetNextValidReadable(uplink, next, all, AltKey);
                    if (next == null) break;
                    if (LinkAllowed(uplink, next, out _, out _)) { target = next; return; }
                }
            }
            if (!Plugin.Deny("RocketLink", user, uplink, owner, "You can only link to your own rockets and those of friends.")) return;
            var now = uplink.ConnectedDataNetTransmitter;
            target = now != null && LinkAllowed(uplink, now, out _, out _) ? now : null;
        }

        /// <summary>Every frame, main thread.</summary>
        internal static void Tick()
        {
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            for (int i = _later.Count; i > 0 && _later.TryDequeue(out var job); i--)
                if (job.Key != null && !job.Key.BeingDestroyed && !job.Value.BeingDestroyed) job.Key.SetTargetDestination(job.Value);

            if (Time.unscaledTime < _nextSweep) return;
            _nextSweep = Time.unscaledTime + SweepSeconds;
            if (LinksOn && BaseZones.LastScanOk) Sweep();
        }

        /// <summary>Cut links that are no longer allowed: made before this guard existed, or a friend removed since.</summary>
        private static void Sweep()
        {
            List<RocketDataUpLink> cut = null;
            foreach (var l in RocketDataDownLink.AllITransmitDataNetworkDevices)
            {
                if (!(l is RocketDataDownLink link) || link.ConnectedDataNetReceivers == null) continue;
                foreach (var r in link.ConnectedDataNetReceivers)
                {
                    if (!(r is RocketDataUpLink up) || LinkAllowed(up, link, out var user, out var owner)) continue;
                    if (user == 0 && up.OwnerClientId != 0) continue; // built by someone who can't be identified any more
                    if (Plugin.DenyOnlyLog.Value && !FirstReport("link" + up.ReferenceId + "/" + link.ReferenceId)) continue;
                    if (Plugin.Deny("RocketLink(cut)", user, up, owner, "Your data uplink was disconnected: that rocket belongs to another player."))
                        (cut ?? (cut = new List<RocketDataUpLink>())).Add(up);
                }
            }
            if (cut != null) foreach (var up in cut) up.ConnectedDataNetTransmitter = null;
        }

        private static bool FirstReport(string key)
        {
            float now = Time.unscaledTime;
            if (_reported.TryGetValue(key, out var last) && now - last < RepeatSeconds) return false;
            if (_reported.Count > 500) _reported.Clear();
            _reported[key] = now;
            return true;
        }
    }

    [HarmonyPatch(typeof(RocketDataUpLink), nameof(RocketDataUpLink.ConnectedDataNetTransmitter), MethodType.Setter)]
    internal static class P_UplinkTarget
    {
        static void Prefix(RocketDataUpLink __instance, ref ITransmitDataNetworkDevices value)
        {
            try { RocketGuard.FilterLink(__instance, ref value); }
            catch (Exception ex) { Plugin.Log.LogWarning("Rocket link check failed: " + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(RocketDataUpLink), nameof(RocketDataUpLink.InteractWith))]
    internal static class P_UplinkClick
    {
        static void Prefix(Interaction interaction) { RocketGuard.AltKey = interaction.AltKey; }
        static void Finalizer() { RocketGuard.AltKey = false; }
    }

    // Covers the rocket manager's map, logic chips writing DestinationCode, and SetLogicValue from the rocket manager.
    [HarmonyPatch(typeof(RocketAvionicsDevice), nameof(RocketAvionicsDevice.SetTargetDestination))]
    internal static class P_RocketDestination
    {
        static bool Prefix(RocketAvionicsDevice __instance, SpaceMapNode destination)
        {
            if (!GameManager.RunSimulation) return true;
            try { return !RocketGuard.BlockDestination(__instance, destination); }
            catch (Exception ex) { Plugin.Log.LogWarning("Launch pad check failed: " + ex.Message); return true; }
        }
    }

    [HarmonyPatch]
    internal static class P_RocketPilot
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(SetRocketTargetDestinationMessage), nameof(SetRocketTargetDestinationMessage.Process));
            yield return AccessTools.Method(typeof(SetLogicValueMessage), nameof(SetLogicValueMessage.Process));
            yield return AccessTools.Method(typeof(SetLogicFromClient), nameof(SetLogicFromClient.Process));
        }
        static void Prefix(long hostId) { RocketGuard.CurrentUser = GameManager.RunSimulation ? Plugin.Actor(hostId) : 0; }
        static void Finalizer() { RocketGuard.CurrentUser = 0; }
    }

    [HarmonyPatch(typeof(SetRocketTargetDestinationMessage), nameof(SetRocketTargetDestinationMessage.Process))]
    internal static class P_RocketTarget
    {
        static bool Prefix(SetRocketTargetDestinationMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketTarget", hostId, __instance.AvionicsId);
    }

    [HarmonyPatch(typeof(SetRocketModeMessage), nameof(SetRocketModeMessage.Process))]
    internal static class P_RocketMode
    {
        static bool Prefix(SetRocketModeMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketMode", hostId, __instance.AvionicsId);
    }

    [HarmonyPatch(typeof(AutoLandRocketMessage), nameof(AutoLandRocketMessage.Process))]
    internal static class P_RocketAutoLand
    {
        static bool Prefix(AutoLandRocketMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketAutoLand", hostId, __instance.AvionicsId);
    }

    [HarmonyPatch(typeof(AutoShutOffRocketMessage), nameof(AutoShutOffRocketMessage.Process))]
    internal static class P_RocketAutoShutOff
    {
        static bool Prefix(AutoShutOffRocketMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketAutoShutOff", hostId, __instance.AvionicsId);
    }

    [HarmonyPatch(typeof(SetReEntryProfileMessage), nameof(SetReEntryProfileMessage.Process))]
    internal static class P_RocketProfile
    {
        static bool Prefix(SetReEntryProfileMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketLandingProfile", hostId, __instance.AvionicsId);
    }

    // Destroys the whole rocket.
    [HarmonyPatch(typeof(AbandonRocketMessage), nameof(AbandonRocketMessage.Process))]
    internal static class P_RocketAbandon
    {
        static bool Prefix(AbandonRocketMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockControl("RocketAbandon", hostId, Referencable.Find<Rocket>(__instance.RocketId), null);
    }

    // Pumping gas or power between two docked rockets: both umbilicals must be the player's to use.
    [HarmonyPatch(typeof(SetTransferTargetMessage), nameof(SetTransferTargetMessage.Process))]
    internal static class P_RocketTransfer
    {
        static bool Prefix(SetTransferTargetMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation || !Plugin.RocketControls.Value) return true;
            return !Plugin.BlockThingAction("RocketTransfer", hostId, Thing.Find<Thing>(__instance.SourceId))
                && !Plugin.BlockThingAction("RocketTransfer", hostId, Thing.Find<Thing>(__instance.TargetId));
        }
    }

    [HarmonyPatch(typeof(SelectRocketMessage), nameof(SelectRocketMessage.Process))]
    internal static class P_SelectRocket
    {
        static bool Prefix(SelectRocketMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockManager("SelectRocket", hostId, __instance.MotherboardRefId);
    }

    [HarmonyPatch(typeof(SelectDeviceMessage), nameof(SelectDeviceMessage.Process))]
    internal static class P_SelectRocketDevice
    {
        static bool Prefix(SelectDeviceMessage __instance, long hostId) =>
            !GameManager.RunSimulation || !RocketGuard.BlockManager("SelectRocketDevice", hostId, __instance.MotherboardRefId);
    }

    [HarmonyPatch(typeof(RemoveSpaceMapNodeMessage), nameof(RemoveSpaceMapNodeMessage.Process))]
    internal static class P_RemoveNode
    {
        static bool Prefix(RemoveSpaceMapNodeMessage __instance, long hostId) =>
            !GameManager.RunSimulation || (!RocketGuard.BlockManager("RemoveMapNode", hostId, __instance.MotherboardRefId)
                && !RocketGuard.BlockNode("RemoveMapNode", hostId, __instance.NodeRefId));
    }

    [HarmonyPatch(typeof(RemoveSpaceMapNodesOfTypeMessage), nameof(RemoveSpaceMapNodesOfTypeMessage.Process))]
    internal static class P_RemoveNodes
    {
        static bool Prefix(RemoveSpaceMapNodesOfTypeMessage __instance, long hostId) =>
            !GameManager.RunSimulation || (!RocketGuard.BlockManager("RemoveMapNodes", hostId, __instance.MotherboardRefId)
                && !RocketGuard.BlockNode("RemoveMapNodes", hostId, __instance.NodeRefId));
    }
}
