using Assets.Scripts;
using Assets.Scripts.GridSystem;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Longer (or shorter) days and nights. The game has one speed for the sun; this sets it to a different value while
    /// the sun is up (Time.DayMultiplier) than while it is down (Time.NightMultiplier). The server sends the speed to
    /// every client itself. Saves hold the sun's position, not its speed, so nothing in the world changes for good.
    /// </summary>
    internal static class DayLength
    {
        private static float _next;
        private static double _set; // the speed we last asked for; 0 = the game's own is in use

        internal static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            if (!GameManager.RunSimulation || GameManager.GameState != GameState.Running || !OrbitalSimulation.IsValid) return;

            var sim = OrbitalSimulation.System;
            float day = Mathf.Clamp(Plugin.DayMultiplier.Value, 0.1f, 20f), night = Mathf.Clamp(Plugin.NightMultiplier.Value, 0.1f, 20f);
            if (!Plugin.Enabled.Value || Plugin.DenyOnlyLog.Value) day = night = 1f;
            bool normal = day == 1f && night == 1f;
            if (normal && _set == 0) return; // never touched: leave the game (and its console command) alone

            // CalculateTimeScale gives the speed for sim.DayLengthSeconds; scale it back to the game's 20-minute day.
            double standard = OrbitalSimulation.CalculateTimeScale(sim) * sim.DayLengthSeconds / OrbitalSimulation.DEFAULT_DAY_SECONDS;
            double wanted = standard / (OrbitalSimulation.WorldSunVector.y > 0f ? day : night);
            // Plants measure their daily light and darkness needs against this.
            sim.DayLengthSeconds = Mathf.RoundToInt(OrbitalSimulation.DEFAULT_DAY_SECONDS * (day + night) / 2f);

            if (System.Math.Abs(sim.TimeScale - wanted) > wanted * 0.0001) OrbitalSimulation.SetTimeScale((float)wanted);
            if (_set == 0 || normal)
                Plugin.Log.LogInfo("DayLength: day x" + day + ", night x" + night + (normal ? " (normal)" : "") + ", sun speed now " + wanted + " (standard " + standard + ")");
            _set = normal ? 0 : wanted;
        }
    }
}
