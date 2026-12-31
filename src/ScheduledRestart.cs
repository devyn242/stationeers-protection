using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Assets.Scripts;
using Assets.Scripts.Networking;
using Assets.Scripts.Serialization;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace ItemProtection
{
    /// <summary>
    /// Restarts at fixed times of day: warn the players, save, check the save worked, then ask AMP (the server panel)
    /// to do the rest through its webhook. AMP stops the game, updates, backs up and starts it again.
    /// If the save fails or AMP doesn't answer, the restart is called off and players are told.
    /// </summary>
    internal static class ScheduledRestart
    {
        private enum Step { Waiting, Saving, Calling, Stopping }

        private const float MinUptime = 1800f;   // a server that has only just started doesn't need a restart
        private const float SaveTimeout = 120f, StopTimeout = 180f;
        private const string Payload = "restart";

        private static Step _step;
        private static string _plan;             // settings the current plan was made from
        private static DateTime _next;           // UTC
        private static int _lastWarning;
        private static float _nextTick, _deadline;
        private static SaveResult? _saved;
        private static int _run;                 // ignores the answer of a save that already timed out
        private static Task<string> _call;

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.5f;
            switch (_step)
            {
                case Step.Waiting: Wait(); break;
                case Step.Saving:
                    if (_saved.HasValue)
                    {
                        if (_saved.Value.Success) Call();
                        else CallOff("the save failed: " + _saved.Value.Message);
                    }
                    else if (Time.unscaledTime > _deadline) CallOff("the save took too long");
                    break;
                case Step.Calling:
                    if (!_call.IsCompleted) break;
                    var problem = _call.IsFaulted ? "the call to AMP failed" : _call.Result;
                    _call = null;
                    if (problem != null) { CallOff(problem); break; }
                    Plugin.Log.LogInfo("Restart: AMP has the request, waiting for it to stop the game.");
                    _deadline = Time.unscaledTime + StopTimeout;
                    _step = Step.Stopping;
                    break;
                case Step.Stopping:
                    if (Time.unscaledTime > _deadline) CallOff("AMP accepted the request but did not stop the game (is its webhook trigger on?)");
                    break;
            }
        }

        private static void Wait()
        {
            var plan = Plugin.RestartEnabled.Value + "|" + Plugin.RestartTimes.Value + "|" + Plugin.RestartUtcOffset.Value + "|" + Plugin.RestartAmpUrl.Value + "|" + Plugin.RestartAmpToken.Value;
            if (plan != _plan) { _plan = plan; Plan(true); }
            if (_next == default) return;

            double left = (_next - DateTime.UtcNow).TotalSeconds;
            if (left < -300) { Plan(false); return; } // the machine slept or its clock jumped: don't restart late
            bool tooNew = Time.realtimeSinceStartup + left < MinUptime;
            if (left > 0)
            {
                int w = RestartClock.Due(left, _lastWarning);
                if (w == 0) return;
                _lastWarning = w;
                if (!tooNew) Say("The server restarts in " + RestartClock.Describe(left) + " for a backup and updates. Your progress is saved first.");
                return;
            }
            if (tooNew)
            {
                Plugin.Log.LogInfo("Restart: skipped, the server started less than " + (int)(MinUptime / 60) + " minutes ago.");
                Plan(false);
                return;
            }
            Save();
        }

        /// <summary>Work out the next restart, or switch the feature off with the reason in the log.</summary>
        private static void Plan(bool settingsChanged)
        {
            bool wasOn = _next != default;
            _next = default;
            _lastWarning = int.MaxValue;
            if (!Plugin.RestartEnabled.Value) { if (settingsChanged && wasOn) Plugin.Log.LogInfo("Restart: switched off."); return; }
            if (!RestartClock.TryParse(Plugin.RestartTimes.Value, out var times)) { Plugin.Log.LogWarning("Restart: off, Restart.Times must look like 10:00,22:00"); return; }
            var problem = AmpWebhook.Problem(Plugin.RestartAmpUrl.Value, Plugin.RestartAmpToken.Value);
            if (problem != null) { Plugin.Log.LogWarning("Restart: off, " + problem); return; }
            _next = RestartClock.Next(DateTime.UtcNow, times, Plugin.RestartUtcOffset.Value);
            Plugin.Log.LogInfo("Restart: next at " + _next.AddHours(Plugin.RestartUtcOffset.Value).ToString("yyyy-MM-dd HH:mm") + ", in " + (_next - DateTime.UtcNow).TotalHours.ToString("0.0") + " h.");
        }

        private static void Save()
        {
            int players = Players().Count;
            Plugin.Log.LogInfo("Restart: starting, " + players + " player(s) online.");
            if (WorldManager.IsGamePaused && players == 0)
            {
                // The game saved when the last player left and nothing has moved since. Saving a paused game could hang.
                Call();
                return;
            }
            Say("Saving, then restarting. The server is back in a few minutes.");
            _saved = null;
            _deadline = Time.unscaledTime + SaveTimeout;
            _step = Step.Saving;
            SaveNow(++_run).Forget();
        }

        private static async UniTaskVoid SaveNow(int run)
        {
            SaveResult result;
            try
            {
                result = await SaveHelper.AutoSave(XmlSaveLoad.Instance.CurrentStationName, default(CancellationToken));
                // The 5-minute autosave may be busy at this very moment: give it time and save again after it.
                for (int i = 0; i < 6 && !result.Success && run == _run && (result.Message ?? "").Contains("Already saving"); i++)
                {
                    await UniTask.Delay(5000, true);
                    result = await SaveHelper.AutoSave(XmlSaveLoad.Instance.CurrentStationName, default(CancellationToken));
                }
            }
            catch (Exception ex) { result = SaveResult.Fail(ex.Message); }
            await UniTask.SwitchToMainThread();
            if (run == _run) _saved = result;
        }

        private static void Call()
        {
            Plugin.Log.LogInfo("Restart: world is saved, asking AMP to restart.");
            string url = Plugin.RestartAmpUrl.Value.Trim(), token = Plugin.RestartAmpToken.Value.Trim();
            _call = Task.Run(() => AmpWebhook.Send(url, token, Payload));
            _step = Step.Calling;
        }

        private static void CallOff(string why)
        {
            _run++;
            _step = Step.Waiting;
            Plugin.Log.LogError("Restart: called off, " + why + ".");
            Say("The restart was called off. Carry on playing.");
            Plan(false);
        }

        private static List<Client> Players()
        {
            var list = new List<Client>();
            foreach (var c in NetworkBase.Clients)
                if (c != null && !c.IsHost && c.ClientId != 0) list.Add(c);
            return list;
        }

        private static void Say(string text)
        {
            foreach (var c in Players())
                if (c.state == ClientState.Ready) Plugin.Tell(c, text);
        }
    }
}
