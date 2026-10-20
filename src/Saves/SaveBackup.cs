using System;
using System.IO;
using UnityEngine;

namespace ShipbreakerCoop.Saves
{
    /// <summary>
    /// Automatic backups of the game's saves (career profiles, ships and meta data).
    /// - When the game starts, before the game opens any save. The very first one is labelled
    ///   "first backup (always kept)" and is never deleted automatically.
    /// - Before every co-op session, hosted or joined.
    /// A backup is skipped when nothing changed since the previous one.
    /// </summary>
    internal static class SaveBackup
    {
        public const string BackupFolderName = "ShipbreakerCoop Save Backups";

        public static string SavesDir => Path.Combine(Application.persistentDataPath, "Saves");

        public static string BackupRoot => Path.Combine(Application.persistentDataPath, BackupFolderName);

        public static string LastResult { get; private set; } = "none yet";

        public static void AtGameStart()
        {
            Run("game start");
        }

        public static void BeforeSession(string what)
        {
            Run("before " + what);
        }

        private static void Run(string reason)
        {
            if (CoopPlugin.BackupSaves == null || !CoopPlugin.BackupSaves.Value)
            {
                return;
            }
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SaveBackupCore.Result r = SaveBackupCore.Backup(SavesDir, BackupRoot, reason, true, CoopPlugin.BackupsToKeep.Value, DateTime.Now);
                LastResult = r.Message;
                string line = $"Save backup ({reason}): {r.Message}" +
                              (r.Removed > 0 ? $"; removed {r.Removed} old backup(s)" : string.Empty) +
                              $" [{sw.ElapsedMilliseconds} ms]. Backups are in: {BackupRoot}";
                if (r.Failed)
                {
                    CoopPlugin.Log.LogWarning(line);
                }
                else
                {
                    CoopPlugin.Log.LogInfo(line);
                }
            }
            catch (Exception ex)
            {
                LastResult = "backup failed: " + ex.Message;
                CoopPlugin.Log.LogWarning("Save backup failed: " + ex);
            }
        }

        public static void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(BackupRoot);
                if (Application.platform == RuntimePlatform.WindowsPlayer)
                {
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + BackupRoot + "\"");
                }
                else
                {
                    Application.OpenURL(new Uri(BackupRoot).AbsoluteUri);
                }
            }
            catch (Exception ex)
            {
                CoopPlugin.Log.LogWarning("Couldn't open the backup folder: " + ex.Message);
            }
        }
    }
}
