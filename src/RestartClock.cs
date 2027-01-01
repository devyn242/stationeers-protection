using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace ItemProtection
{
    /// <summary>Times and wording for the scheduled restart. No game code in here, so it can be tested outside the game.</summary>
    internal static class RestartClock
    {
        /// <summary>Seconds before the restart at which players are warned.</summary>
        internal static readonly int[] Warnings = { 600, 300, 60, 10 };

        /// <summary>Parse "10:00,22:00". False if any part is not a time of day, or if there is none.</summary>
        internal static bool TryParse(string value, out List<TimeSpan> times)
        {
            times = new List<TimeSpan>();
            foreach (var part in (value ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!TimeSpan.TryParseExact(part, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t)) return false;
                times.Add(t);
            }
            return times.Count > 0;
        }

        /// <summary>First of the daily times strictly after `utcNow`, in UTC. The times are on a clock `offsetHours` ahead of UTC.</summary>
        internal static DateTime Next(DateTime utcNow, List<TimeSpan> times, double offsetHours)
        {
            var local = utcNow.AddHours(offsetHours);
            var best = DateTime.MaxValue;
            for (int day = 0; day <= 1; day++)
                foreach (var t in times)
                {
                    var at = local.Date.AddDays(day) + t;
                    if (at > local && at < best) best = at;
                }
            return best.AddHours(-offsetHours);
        }

        /// <summary>How long the server must have been empty, so a player who crashed can get back in.</summary>
        internal const double EmptySeconds = 300;

        /// <summary>
        /// Once a restart is due: true if it should start now. That is when the server has been empty for a few minutes, or when
        /// the wait is over and the warnings have run. `left` = seconds until it starts even with players online.
        /// </summary>
        internal static bool Go(double secondsDue, double secondsEmpty, double waitSeconds, out double left)
        {
            left = Math.Max(0, waitSeconds) + Warnings[0] - secondsDue;
            return left <= 0 || secondsEmpty >= EmptySeconds;
        }

        /// <summary>The warning to send now, or 0. `last` = the previous one sent (int.MaxValue = none yet). Late starts skip to the closest one.</summary>
        internal static int Due(double secondsLeft, int last)
        {
            int due = 0;
            foreach (var w in Warnings)
                if (secondsLeft <= w && w < last) due = w;
            return secondsLeft > 0 ? due : 0;
        }

        internal static string Describe(double secondsLeft)
        {
            if (secondsLeft <= 45) { int s = Math.Max(1, (int)Math.Ceiling(secondsLeft)); return s + (s == 1 ? " second" : " seconds"); }
            int m = Math.Max(1, (int)Math.Ceiling(secondsLeft / 60 - 0.05));
            return m + (m == 1 ? " minute" : " minutes");
        }
    }

    /// <summary>Sends AMP's "Webhook Event Received" event. Blocking: call it off the main thread.</summary>
    internal static class AmpWebhook
    {
        /// <summary>Null if the address may be used, else why not. Plain http is only allowed to this machine, because the token travels with it.</summary>
        internal static string Problem(string url, string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return "Restart.AmpToken is empty";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return "Restart.AmpUrl is not a web address";
            if (u.Scheme == "http" && !u.IsLoopback) return "Restart.AmpUrl must be https unless it points to this machine";
            return null;
        }

        /// <summary>Null if AMP accepted it, else the reason. The token never appears in the reason.</summary>
        internal static string Send(string url, string token, string payload)
        {
            try
            {
                var r = (HttpWebRequest)WebRequest.Create(url);
                r.Method = "POST";
                r.ContentType = "application/json";
                r.Accept = "application/json";
                r.UserAgent = "ItemProtection";
                r.Timeout = 15000;
                r.ReadWriteTimeout = 15000;
                r.AllowAutoRedirect = false;
                r.Proxy = null;
                r.ServicePoint.Expect100Continue = false;
                r.Headers["Authorization"] = "Bearer " + token;
                // AMP's guide: the token also goes in SESSIONID, because its proxy drops the header.
                var body = Encoding.UTF8.GetBytes("{\"payload\":" + Json(payload) + ",\"data\":\"\",\"SESSIONID\":" + Json(token) + "}");
                r.ContentLength = body.Length;
                using (var s = r.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var a = (HttpWebResponse)r.GetResponse())
                using (var reader = new StreamReader(a.GetResponseStream()))
                {
                    var text = reader.ReadToEnd();
                    if ((int)a.StatusCode >= 300) return "AMP answered " + (int)a.StatusCode;
                    // AMP reports refusals with status 200 and a body like {"Title":"Unauthorized Access","Message":...}
                    // or {"Status":false,"Reason":...}.
                    var flat = text.Replace(" ", "");
                    if (flat.IndexOf("\"Title\":", StringComparison.OrdinalIgnoreCase) >= 0 || flat.IndexOf("\"Status\":false", StringComparison.OrdinalIgnoreCase) >= 0)
                        return Clean("AMP refused: " + text, token);
                    return null;
                }
            }
            catch (WebException ex)
            {
                var a = ex.Response as HttpWebResponse;
                return a != null ? "AMP answered " + (int)a.StatusCode : Clean(ex.Status + ": " + ex.Message, token);
            }
            catch (Exception ex) { return Clean(ex.GetType().Name + ": " + ex.Message, token); }
        }

        private static string Clean(string s, string token)
        {
            s = s.Replace(token, "***").Replace('\r', ' ').Replace('\n', ' ');
            return s.Length > 200 ? s.Substring(0, 200) : s;
        }

        private static string Json(string s)
        {
            var b = new StringBuilder("\"");
            foreach (var c in s ?? "")
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < ' ') b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            return b.Append('"').ToString();
        }
    }
}
