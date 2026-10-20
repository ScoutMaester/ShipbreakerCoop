using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ShipbreakerCoop.Saves
{
    /// <summary>
    /// Copies the game's save folder into a dated backup folder. Pure C# with no Unity calls, so it
    /// can be tested outside the game.
    ///
    /// Safety rules this class keeps:
    /// - Files in the save folder are only ever opened for reading, briefly, with sharing allowed.
    ///   Nothing there is written, moved, renamed or deleted.
    /// - A backup is first written to a ".partial" folder and only renamed to its final name once
    ///   every file has been copied, so an interrupted backup is never mistaken for a complete one.
    /// - Clean-up only deletes direct children of the backup folder whose info file names that exact
    ///   folder (so copies or renamed folders the player made are left alone), never follows links,
    ///   and never deletes the first backup ever made.
    /// </summary>
    internal static class SaveBackupCore
    {
        public const string InfoFileName = "backup-info.txt";
        public const string PartialSuffix = ".partial";
        public const string FirstReason = "first backup (always kept)";
        private const string kInfoHeader = "Shipbreaker Co-op save backup";
        private const long kMaxBytes = 512L * 1024 * 1024;
        private static readonly Regex kNamePattern = new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2} [A-Za-z0-9 ()\-]+(\.partial)?$");

        internal sealed class Result
        {
            public bool Made;
            public bool Failed;
            public string Folder;
            public int Files;
            public long Bytes;
            public string Message;
            public int Removed;
        }

        private sealed class Existing
        {
            public string Path;
            public string Name;
            public bool Keep;
            public long Utc;
            public string Fingerprint;
        }

        public static Result Backup(string savesDir, string backupRoot, string reason, bool skipIfUnchanged, int keep, DateTime now)
        {
            var result = new Result();
            try
            {
                string saves = Full(savesDir);
                string root = Full(backupRoot);
                if (IsSameOrInside(root, saves) || IsSameOrInside(saves, root))
                {
                    result.Failed = true;
                    result.Message = "backup folder overlaps the save folder; nothing done";
                    return result;
                }
                if (!Directory.Exists(saves))
                {
                    result.Message = "no save folder yet; nothing to back up";
                    return result;
                }

                // The game's saves, plus (best effort) its *.tmp files: if the game ever stopped in
                // the middle of saving, the .tmp can be the only intact copy.
                var files = new List<string>();
                var temps = new List<string>();
                long total = 0;
                foreach (string f in Directory.GetFiles(saves, "*", SearchOption.AllDirectories))
                {
                    if (f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        temps.Add(f);
                    }
                    else
                    {
                        files.Add(f);
                    }
                    total += new FileInfo(f).Length;
                }
                if (files.Count == 0)
                {
                    result.Message = "save folder is empty; nothing to back up";
                    return result;
                }
                if (total > kMaxBytes)
                {
                    result.Failed = true;
                    result.Message = $"saves are unexpectedly large ({total / (1024 * 1024)} MB); skipped";
                    return result;
                }
                files.Sort(StringComparer.Ordinal);
                string fingerprint = Fingerprint(saves, files);

                Directory.CreateDirectory(root);
                List<Existing> existing = ListBackups(root);
                bool first = existing.Count == 0;
                if (!first && skipIfUnchanged && existing[existing.Count - 1].Fingerprint == fingerprint)
                {
                    result.Message = "saves unchanged since the last backup (" + existing[existing.Count - 1].Name + ")";
                    result.Removed = Prune(root, existing, keep);
                    return result;
                }

                string label = Sanitize(first ? FirstReason : reason);
                string stamp = now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
                string name = stamp + " " + label;
                string final = Path.Combine(root, name);
                for (int n = 2; Directory.Exists(final) || Directory.Exists(final + PartialSuffix); n++)
                {
                    name = stamp + " " + label + " (" + n + ")";
                    final = Path.Combine(root, name);
                }
                string partial = final + PartialSuffix;
                Directory.CreateDirectory(partial);
                try
                {
                    foreach (string src in files)
                    {
                        if (CopyFile(saves, src, partial, true))
                        {
                            result.Files++;
                            result.Bytes += new FileInfo(Path.Combine(partial, Relative(saves, src))).Length;
                        }
                    }
                    foreach (string src in temps)
                    {
                        try
                        {
                            CopyFile(saves, src, partial, false);
                        }
                        catch (Exception)
                        {
                            // Temp files are a bonus; never fail a backup over one.
                        }
                    }
                    File.WriteAllText(Path.Combine(partial, InfoFileName), InfoText(saves, name, label, now, result.Files, result.Bytes, fingerprint, first));
                    MoveWithRetry(partial, final);
                }
                catch (Exception)
                {
                    TryDeleteOwnFolder(root, partial, false);
                    throw;
                }

                result.Made = true;
                result.Folder = final;
                result.Message = $"backed up {result.Files} files ({result.Bytes / 1024} KB) to \"{name}\"";
                result.Removed = Prune(root, ListBackups(root), keep);
                return result;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                result.Made = false;
                result.Message = "backup failed: " + ex.Message;
                return result;
            }
        }

        /// <summary>
        /// Copies one save file. The source is read completely into memory and closed before the copy
        /// is written, so it is held open (read-only, shared) for as short a time as possible.
        /// Returns false if the game removed the file in the meantime.
        /// </summary>
        private static bool CopyFile(string saves, string src, string destRoot, bool retry)
        {
            string dst = Path.Combine(destRoot, Relative(saves, src));
            for (int attempt = 0; ; attempt++)
            {
                if (!File.Exists(src))
                {
                    return false;
                }
                try
                {
                    byte[] data;
                    DateTime written;
                    using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        long len = input.Length;
                        data = new byte[len];
                        int read = 0;
                        while (read < len)
                        {
                            int n = input.Read(data, read, (int)(len - read));
                            if (n <= 0)
                            {
                                break;
                            }
                            read += n;
                        }
                        if (read != len)
                        {
                            throw new IOException("file changed while it was being read: " + src);
                        }
                    }
                    written = File.GetLastWriteTimeUtc(src);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.WriteAllBytes(dst, data);
                    File.SetAttributes(dst, FileAttributes.Normal);
                    File.SetLastWriteTimeUtc(dst, written);
                    return true;
                }
                catch (FileNotFoundException)
                {
                    return false;
                }
                catch (DirectoryNotFoundException) when (!File.Exists(src))
                {
                    return false;
                }
                catch (IOException) when (retry && attempt < 4)
                {
                    Thread.Sleep(150);
                }
            }
        }

        /// <summary>Antivirus or the search indexer can briefly hold new files open, making a rename fail.</summary>
        private static void MoveWithRetry(string from, string to)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Move(from, to);
                    return;
                }
                catch (Exception) when (attempt < 10)
                {
                    Thread.Sleep(250);
                }
            }
        }

        private static List<Existing> ListBackups(string root)
        {
            var list = new List<Existing>();
            if (!Directory.Exists(root))
            {
                return list;
            }
            foreach (string dir in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(dir);
                if (name.EndsWith(PartialSuffix, StringComparison.Ordinal) || !kNamePattern.IsMatch(name) || IsLink(dir))
                {
                    continue;
                }
                string info = Path.Combine(dir, InfoFileName);
                if (!File.Exists(info))
                {
                    continue;
                }
                var e = new Existing { Path = dir, Name = name };
                bool nameMatches = false;
                try
                {
                    string[] lines = File.ReadAllLines(info);
                    if (lines.Length == 0 || lines[0] != kInfoHeader)
                    {
                        continue;
                    }
                    foreach (string line in lines)
                    {
                        if (line.StartsWith("Fingerprint: ", StringComparison.Ordinal))
                        {
                            e.Fingerprint = line.Substring(13).Trim();
                        }
                        else if (line == "Keep: yes")
                        {
                            e.Keep = true;
                        }
                        else if (line.StartsWith("Folder: ", StringComparison.Ordinal))
                        {
                            nameMatches = line.Substring(8) == name;
                        }
                        else if (line.StartsWith("Utc: ", StringComparison.Ordinal))
                        {
                            long.TryParse(line.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out e.Utc);
                        }
                    }
                }
                catch (Exception)
                {
                    continue;
                }
                // A copy or renamed folder made by the player carries an info file naming a different
                // folder: it isn't ours to manage.
                if (nameMatches)
                {
                    list.Add(e);
                }
            }
            list.Sort((a, b) => a.Utc != b.Utc ? a.Utc.CompareTo(b.Utc) : string.CompareOrdinal(a.Name, b.Name));
            return list;
        }

        /// <summary>Deletes the oldest of our own backups beyond the limit, plus stale partial folders.</summary>
        private static int Prune(string root, List<Existing> backups, int keep)
        {
            int removed = 0;
            keep = Math.Max(1, keep);
            var removable = backups.FindAll(b => !b.Keep);
            for (int i = 0; i < removable.Count - keep; i++)
            {
                if (TryDeleteOwnFolder(root, removable[i].Path, true))
                {
                    removed++;
                }
            }
            foreach (string dir in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(dir);
                if (name.EndsWith(PartialSuffix, StringComparison.Ordinal) && kNamePattern.IsMatch(name) &&
                    DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > TimeSpan.FromHours(1))
                {
                    TryDeleteOwnFolder(root, dir, false);
                }
            }
            return removed;
        }

        private static bool TryDeleteOwnFolder(string root, string dir, bool markFirst)
        {
            try
            {
                string full = Full(dir);
                string parent = Full(Path.GetDirectoryName(full));
                if (!string.Equals(parent, Full(root), StringComparison.OrdinalIgnoreCase) || !kNamePattern.IsMatch(Path.GetFileName(full)) || IsLink(full))
                {
                    return false;
                }
                if (markFirst && !full.EndsWith(PartialSuffix, StringComparison.Ordinal))
                {
                    // Rename first, so a deletion that stops halfway never leaves something that looks
                    // like a complete backup.
                    string doomed = full + PartialSuffix;
                    if (Directory.Exists(doomed))
                    {
                        return false;
                    }
                    Directory.Move(full, doomed);
                    full = doomed;
                }
                ClearReadOnly(full);
                Directory.Delete(full, true);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ClearReadOnly(string dir)
        {
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                FileAttributes a = File.GetAttributes(f);
                if ((a & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                }
            }
        }

        private static bool IsLink(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return true; // can't tell: treat as unsafe
            }
        }

        private static string Fingerprint(string saves, List<string> files)
        {
            ulong h = 14695981039346656037UL;
            foreach (string f in files)
            {
                var fi = new FileInfo(f);
                string s = Relative(saves, f) + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "\n";
                foreach (char c in s)
                {
                    h ^= c;
                    h *= 1099511628211UL;
                }
            }
            return h.ToString("x16") + "-" + files.Count;
        }

        private static string InfoText(string saves, string folder, string label, DateTime now, int files, long bytes, string fingerprint, bool keep)
        {
            var sb = new StringBuilder();
            sb.AppendLine(kInfoHeader);
            sb.AppendLine("Folder: " + folder);
            sb.AppendLine("Reason: " + label);
            sb.AppendLine("Made: " + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("Utc: " + now.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("Copied from: " + saves);
            sb.AppendLine("Files: " + files + " (" + bytes + " bytes)");
            sb.AppendLine("Fingerprint: " + fingerprint);
            sb.AppendLine("Keep: " + (keep ? "yes" : "no"));
            sb.AppendLine();
            sb.AppendLine("TO RESTORE: quit the game, then copy the Profiles, Ships and Meta folders from");
            sb.AppendLine("this backup into the folder above, replacing the files there.");
            return sb.ToString();
        }

        private static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? string.Empty)
            {
                sb.Append(char.IsLetterOrDigit(c) && c < 128 || c == ' ' || c == '-' || c == '(' || c == ')' ? c : '-');
            }
            string r = sb.ToString().Trim();
            return r.Length == 0 ? "backup" : r.Length > 40 ? r.Substring(0, 40).Trim() : r;
        }

        private static string Full(string p)
        {
            return Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsSameOrInside(string child, string parent)
        {
            if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string Relative(string root, string file)
        {
            string full = Path.GetFullPath(file);
            return full.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
