using System;
using Assets.Scripts;
using Assets.Scripts.GridSystem;
using Assets.Scripts.Networking;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Items;
using Assets.Scripts.Objects.Weapons;
using HarmonyLib;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Mining charges, dynamite and grenades fizzle (no damage, no digging) when somebody else's structure is within the
    /// blast radius + Explosives.SafeMargin. "Somebody else" is judged from the explosive's owner; an explosive nobody
    /// owns fizzles near any owned structure. Checked at the moment of the blast, so moving an armed charge doesn't help.
    /// They also fizzle when the blast would dig into ground protected by DigGuard.
    /// Other explosions (over-pressured tanks, furnaces, suits, rockets) are not touched.
    /// </summary>
    internal static class ExplosiveGuard
    {
        /// <summary>Player whose "use item" message is being processed (0 = none).</summary>
        internal static ulong CurrentUser;
        /// <summary>Charge currently in OnDestroy (it can blow up there, when it may already be off the thing list).</summary>
        internal static Thing Destroying;

        internal static bool IsExplosive(Thing t) => t is ItemExplosive || t is Dynamite || t is Grenade;

        /// <summary>
        /// Give an unowned explosive to the player dropping or arming it. Needed because dropping one charge off a
        /// stack creates a new thing without an owner.
        /// </summary>
        internal static void Claim(Thing t, ulong actor)
        {
            if (t == null || !Plugin.IsRealOwner(actor) || !IsExplosive(t) || Plugin.ResolveOwner(t.OwnerClientId) != 0) return;
            t.OwnerClientId = actor;
        }

        /// <summary>True = suppress this explosion.</summary>
        internal static bool Block(Vector3 pos, float radius, bool mineTerrain)
        {
            if (!Plugin.Enabled.Value || !Plugin.ExplosivesGuard.Value) return false;
            var source = Destroying ?? SourceAt(pos);
            if (source == null) return false; // not one of the hand-placed explosives
            ulong user = Plugin.ResolveOwner(source.OwnerClientId);
            if (user != 0 && Plugin.IsTrusted(user)) return false;

            if (mineTerrain)
            {
                ulong ground = DigGuard.ForeignOwner(pos, user, radius);
                if (ground != 0) return Plugin.Deny("Explosion(" + source.GetType().Name + " near base @" + pos.ToString("F0") + ")", user, null, ground,
                    "Your explosive fizzled: too close to another player's base.");
            }

            float r = radius + Mathf.Max(0f, Plugin.ExplosivesMargin.Value);
            float r2 = r * r;
            Structure hit = null;
            ulong owner = 0;
            GridController.AllStructuresPool.ForEach(s =>
            {
                if (hit != null || s == null) return;
                ulong o = Plugin.ResolveOwner(s.OwnerClientId);
                if (o == 0 || Plugin.Allowed(o, user)) return;
                Vector3 p;
                try { p = s.ThingTransformPosition; } catch { return; }
                if ((p - pos).sqrMagnitude > r2) return;
                hit = s; owner = o;
            });
            return hit != null && Plugin.Deny("Explosion(" + source.GetType().Name + " @" + pos.ToString("F0") + ")", user, hit, owner,
                "Your explosive fizzled: too close to another player's building.");
        }

        /// <summary>The game passes only a position, which is exactly that of the explosive going off.</summary>
        private static Thing SourceAt(Vector3 pos)
        {
            Thing best = null;
            float bestD = 0.05f * 0.05f;
            OcclusionManager.AllThings.ForEach(t =>
            {
                if (t == null || !IsExplosive(t)) return;
                float d = (t.transform.position - pos).sqrMagnitude;
                if (d <= bestD) { bestD = d; best = t; }
            });
            return best;
        }

        /// <summary>
        /// True = block. Wrenching a loose tank connects it to the connector it stands on. The tank's owner is checked
        /// by the normal rules, but the connector can be somebody else's (free gas from their pipes).
        /// </summary>
        internal static bool BlockTankConnect(long hostId, Thing target, Thing attacker)
        {
            if (!(target is PortableAtmospherics tank) || tank.ParentSlot != null) return false;
            Thing connector = null;
            try { connector = SmallCell.Get<IPortablesConnector>(tank.CenterPosition) as Thing; } catch { }
            return connector != null && Plugin.BlockStructureAction("ConnectTank", hostId, connector, attacker, honourExempt: false);
        }
    }

    [HarmonyPatch(typeof(global::Explosion), nameof(global::Explosion.Explode))]
    internal static class P_Explode
    {
        static bool Prefix(Vector3 pos, float radius, bool mineTerrain)
        {
            if (!GameManager.RunSimulation) return true;
            try { return !ExplosiveGuard.Block(pos, radius, mineTerrain); }
            catch (Exception ex) { Plugin.Log.LogWarning("Explosive check failed: " + ex.Message); return true; }
        }
    }

    [HarmonyPatch(typeof(ItemExplosive), nameof(ItemExplosive.OnDestroy))]
    internal static class P_ExplosiveDestroyed
    {
        static void Prefix(ItemExplosive __instance) { ExplosiveGuard.Destroying = __instance; }
        static void Finalizer() { ExplosiveGuard.Destroying = null; }
    }

    [HarmonyPatch(typeof(RequestUseItemToServer), nameof(RequestUseItemToServer.Process))]
    internal static class P_UseItemUser
    {
        static void Prefix(long hostId) { ExplosiveGuard.CurrentUser = GameManager.RunSimulation ? Plugin.Actor(hostId) : 0; }
        static void Finalizer() { ExplosiveGuard.CurrentUser = 0; }
    }

    [HarmonyPatch(typeof(OnServer), nameof(OnServer.MoveToWorld), new[] { typeof(DynamicThing), typeof(float) })]
    internal static class P_DropExplosive
    {
        static void Prefix(DynamicThing dynamicThing)
        {
            if (ExplosiveGuard.CurrentUser != 0 && Plugin.Enabled.Value) ExplosiveGuard.Claim(dynamicThing, ExplosiveGuard.CurrentUser);
        }
    }

    // Linking a detonator to somebody else's charge would let a player set it off as if it were the owner's doing.
    [HarmonyPatch(typeof(NetworkMessages.ExplosiveLinkMessage), nameof(NetworkMessages.ExplosiveLinkMessage.Process))]
    internal static class P_ExplosiveLink
    {
        static bool Prefix(NetworkMessages.ExplosiveLinkMessage __instance, long hostId)
        {
            if (!GameManager.RunSimulation) return true;
            return !Plugin.BlockItemAction("ExplosiveLink", hostId, Thing.Find<Thing>(__instance.ExplosiveId))
                && !Plugin.BlockItemAction("ExplosiveLink", hostId, Thing.Find<Thing>(__instance.DetonatorId));
        }
    }
}
