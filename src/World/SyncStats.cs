using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// Cheap counters for sync health. Every 30 seconds in a session one summary line is written to the log
    /// (even without detailed logging), so a bug report shows what kind of desync happened.
    /// </summary>
    internal static class SyncStats
    {
        private static readonly Dictionary<string, int> sCounts = new Dictionary<string, int>();
        private static float sNextReport;

        public static void Add(string key, int n = 1)
        {
            sCounts.TryGetValue(key, out int cur);
            sCounts[key] = cur + n;
        }

        public static void Tick(bool inSession)
        {
            if (!inSession)
            {
                sCounts.Clear();
                sNextReport = Time.unscaledTime + 30f;
                return;
            }
            if (Time.unscaledTime < sNextReport)
            {
                return;
            }
            sNextReport = Time.unscaledTime + 30f;
            if (sCounts.Count == 0)
            {
                return;
            }
            var keys = new List<string>(sCounts.Keys);
            keys.Sort();
            var sb = new StringBuilder("Sync stats (30s): ");
            foreach (string k in keys)
            {
                sb.Append(k).Append('=').Append(sCounts[k]).Append("  ");
            }
            CoopPlugin.Log.LogInfo(sb.ToString());
            sCounts.Clear();
        }
    }
}
