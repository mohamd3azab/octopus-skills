using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RevitProjectBrain;

/// <summary>
/// Where Octopus keeps its files on this computer, for this Windows account: %LOCALAPPDATA%\Octopus. Versions before
/// 2026-11-24 used %LOCALAPPDATA%\RevitProjectBrain (<see cref="Legacy"/>); <see cref="OctopusDataMigration"/> moves
/// it once. No Revit types: this file is linked into OctopusMcp, the installer and the checks, so every program uses
/// the same places. Only the folder name changed; the add-in identity (RevitProjectBrain.dll, AddInId) did not.
/// </summary>
public static class OctopusPaths
{
    public const string FolderName = "Octopus";
    public const string LegacyFolderName = "RevitProjectBrain";
    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    /// <summary>%LOCALAPPDATA%\Octopus: every file Octopus writes on this computer goes here.</summary>
#if DEBUG
    // A developer's build can be tried with data of its own, away from the person's: set OCTOPUS_DATA to a folder. Never in a shipped build.
    private static string? Own => Environment.GetEnvironmentVariable("OCTOPUS_DATA") is { Length: > 0 } own ? own : null;
    public static string Data => Own ?? Path.Combine(Local, FolderName);
#else
    public static string Data => Path.Combine(Local, FolderName);
#endif
    /// <summary>%LOCALAPPDATA%\RevitProjectBrain: the old place. Read only by the migration; never deleted.</summary>
#if DEBUG
    // With data of its own there is no old place either: the migration would move the person's real old folder into it.
    public static string Legacy => Own is { } own ? own + "-" + LegacyFolderName : Path.Combine(Local, LegacyFolderName);
#else
    public static string Legacy => Path.Combine(Local, LegacyFolderName);
#endif
    /// <summary>Documents\Octopus: what the person may open by themselves: results, scenes and the homes of projects (docs/PROJECTS.md).</summary>
#if DEBUG
    // A developer's build with data of its own has documents of its own too, so it never writes a project into the person's.
    public static string Documents => Own is { } own ? own + "-Documents" : OwnDocuments;
    public static string Projects => Own is { } own ? own + "-Projects" : OwnProjects;
#else
    public static string Documents => OwnDocuments;
    /// <summary>%USERPROFILE%\Octopus: what Octopus suggests for projects when Documents is in OneDrive. Nothing is there until the person says so.</summary>
    public static string Projects => OwnProjects;
#endif
    private static string OwnProjects => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), FolderName);
    private static string OwnDocuments => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), FolderName);
    /// <summary>A path inside <see cref="Data"/>, for example In("skills") or In("mcp", "enabled").</summary>
    public static string In(params string[] parts) => Path.Combine([Data, .. parts]);
    /// <summary>The MCP folder at the old place, kept so AI apps registered before the move keep working.</summary>
    public static string LegacyMcp => Path.Combine(Legacy, "mcp");
    /// <summary>The launcher AI apps were registered with before the move.</summary>
    public static string LegacyLauncherExe => Path.Combine(LegacyMcp, "launcher", "OctopusMcp.exe");

    /// <summary>
    /// A file to read: the one in <see cref="Data"/>, or the one at the old place while the migration could not copy it
    /// yet (it was in use). Write to <see cref="In"/>, never to the returned path.
    /// </summary>
    public static string Existing(params string[] parts)
    {
        var relative = Path.Combine(parts);
        return OctopusDataMigration.Resolve(Data, Legacy, relative, OctopusDataMigration.Missing(Data));
    }
}

/// <summary>What the migration left behind: how the folder came over and what could not be copied yet.</summary>
public sealed record OctopusMigrationRecord(string From, string Method, DateTimeOffset At, List<string> Missing);

public enum OctopusMigrationOutcome { Nothing, AlreadyDone, Moved, Copied, StillMissing, Busy, Failed }

public sealed record OctopusMigrationResult(OctopusMigrationOutcome Outcome, IReadOnlyList<string> Missing, string Message);

/// <summary>
/// Moves %LOCALAPPDATA%\RevitProjectBrain to %LOCALAPPDATA%\Octopus once, safely, with nothing lost:
/// <list type="bullet">
/// <item>When the new folder does not exist, the old one is renamed (one step on the same drive, nothing copied).</item>
/// <item>When that fails (a file is open: an AI app running the launcher, another Revit) or the new folder already
/// exists (a log was written first), each top-level folder and file is renamed on its own; one that is in use, or
/// that the new place has already, is copied file by file and stays at the old place as it was. A file Octopus already
/// wrote at the new place wins. What could not be copied is listed in the record and tried again at the next start;
/// until then <see cref="OctopusPaths.Existing"/> reads it from the old place.</item>
/// <item>The old folder itself is never deleted. A launcher, its pointer and a note are put back there, so AI apps
/// registered with the old path keep working until Octopus registers them again.</item>
/// </list>
/// One process at a time (a named mutex per folder), so two Revit windows or Revit and OctopusMcp starting together
/// are safe. Every run is written to Logs\data-folder.log. Never throws.
/// </summary>
public static class OctopusDataMigration
{
    public const string RecordName = "moved-from-RevitProjectBrain.json";
    private static readonly object gate = new();
    private static OctopusMigrationResult? once;
    private static (string Data, IReadOnlyCollection<string> Missing)? missingCache;

    /// <summary>Runs the migration for this Windows account once per process and returns what happened.</summary>
    public static OctopusMigrationResult EnsureMoved()
    {
        lock (gate)
        {
            once ??= Run(OctopusPaths.Legacy, OctopusPaths.Data);
            missingCache = (OctopusPaths.Data, once.Missing);
            return once;
        }
    }

    /// <summary>Files the migration could not copy yet, as paths relative to the folder.</summary>
    public static IReadOnlyCollection<string> Missing(string data)
    {
        lock (gate)
        {
            if (missingCache is { } cached && string.Equals(cached.Data, data, StringComparison.OrdinalIgnoreCase)) return cached.Missing;
            var missing = ReadRecord(data)?.Missing ?? [];
            missingCache = (data, missing);
            return missing;
        }
    }

    /// <summary>The file in <paramref name="data"/>, or the old one while it is listed as not copied yet.</summary>
    public static string Resolve(string data, string legacy, string relative, IReadOnlyCollection<string> missing)
    {
        var current = Path.Combine(data, relative);
        if (File.Exists(current)) return current;
        var old = Path.Combine(legacy, relative);
        var listed = missing.Any(m => Same(m, relative) || relative.StartsWith(m.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return listed && File.Exists(old) ? old : current;
    }

    /// <summary>
    /// The migration for explicit folders (checks use temporary ones). <paramref name="rename"/> replaces
    /// Directory.Move, so a check can make it fail as an open file would.
    /// </summary>
    public static OctopusMigrationResult Run(string legacy, string data, TimeSpan? wait = null, Action<string, string>? rename = null)
    {
        legacy = Path.GetFullPath(legacy); data = Path.GetFullPath(data);
        var log = new List<string>();
        OctopusMigrationResult result;
        try
        {
            if (!Directory.Exists(legacy)) return new(OctopusMigrationOutcome.Nothing, [], "No old folder.");
            if (ReadRecord(data) is { Missing.Count: 0 }) return new(OctopusMigrationOutcome.AlreadyDone, [], "Already moved.");
            using var mutex = new Mutex(false, MutexName(data));
            var owned = false;
            try
            {
                try { owned = mutex.WaitOne(wait ?? TimeSpan.FromMinutes(2)); }
                catch (AbandonedMutexException) { owned = true; } // The other process ended mid-way; the steps below are safe to repeat.
                if (!owned)
                {
                    result = new(OctopusMigrationOutcome.Busy, [], "Another Octopus program is still moving the folder; it is read where it is for now.");
                    log.Add(result.Message);
                    return result;
                }
                result = RunLocked(legacy, data, rename ?? Rename, log);
            }
            finally { if (owned) mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // Start-up of Revit and of AI apps must never fail here.
        {
            result = new(OctopusMigrationOutcome.Failed, [], "The folder could not be moved: " + ex.Message);
            log.Add(result.Message);
        }
        finally { if (log.Count > 0) WriteLog(data, legacy, log); }
        return result;
    }

    private static OctopusMigrationResult RunLocked(string legacy, string data, Action<string, string> rename, List<string> log)
    {
        // Another process may have finished while this one waited.
        var record = ReadRecord(data);
        if (record is { Missing.Count: 0 }) return new(OctopusMigrationOutcome.AlreadyDone, [], "Already moved.");
        if (record is not null)
        {
            // An earlier start copied the folder but some files were in use: try those again.
            var still = new List<string>();
            foreach (var relative in record.Missing)
            {
                var from = Path.Combine(legacy, relative); var to = Path.Combine(data, relative);
                if (Directory.Exists(from)) CopyTree(from, to, legacy, still);
                else if (File.Exists(from) && !File.Exists(to) && !CopyFile(from, to)) still.Add(relative);
            }
            WriteRecord(data, record with { Missing = still });
            var outcome = still.Count == 0 ? OctopusMigrationOutcome.Copied : OctopusMigrationOutcome.StillMissing;
            log.Add(still.Count == 0 ? $"The {record.Missing.Count} files that were in use are now copied." : $"Still in use, read from {legacy} for now: {string.Join(", ", still)}");
            return new(outcome, still, log[^1]);
        }

        var parent = Path.GetDirectoryName(data);
        if (parent is not null) Directory.CreateDirectory(parent);
        if (!Directory.Exists(data))
        {
            try
            {
                rename(legacy, data);
                WriteRecord(data, new(legacy, "moved", DateTimeOffset.Now, []));
                log.Add($"Moved {legacy} to {data}.");
                FinishMcp(legacy, data, log);
                return new(OctopusMigrationOutcome.Moved, [], log[0]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Add("Could not rename the folder (" + ex.Message.Trim() + "); moving its parts one by one instead.");
            }
        }
        // Part by part: each top-level folder or file is renamed when the new place has none (fast, nothing doubled);
        // one that is in use, or that the new place has already (a log written first), is copied and stays at the old
        // place as it was.
        var missing = new List<string>(); var movedParts = new List<string>(); var copiedParts = new List<string>();
        Directory.CreateDirectory(data);
        foreach (var entry in new DirectoryInfo(legacy).GetFileSystemInfos()) // A list first: entries move out while looping.
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.Name == NoteName) continue;
            var target = Path.Combine(data, entry.Name);
            var folder = entry is DirectoryInfo;
            if (!Directory.Exists(target) && !File.Exists(target))
                try { rename(entry.FullName, target); movedParts.Add(entry.Name); continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (folder) CopyTree(entry.FullName, target, legacy, missing);
            else if (!File.Exists(target) && !CopyFile(entry.FullName, target)) missing.Add(entry.Name);
            copiedParts.Add(entry.Name);
        }
        var method = copiedParts.Count == 0 ? "moved" : movedParts.Count == 0 ? "copied" : "moved and copied";
        WriteRecord(data, new(legacy, method, DateTimeOffset.Now, missing));
        log.Add($"Moved to {data}: {(movedParts.Count == 0 ? "nothing" : string.Join(", ", movedParts))}. Copied, the old ones kept as they were: "
            + (copiedParts.Count == 0 ? "nothing" : string.Join(", ", copiedParts)) + "."
            + (missing.Count == 0 ? "" : $" In use, read from the old folder until a later start copies them: {string.Join(", ", missing)}"));
        FinishMcp(legacy, data, log);
        var result = missing.Count > 0 ? OctopusMigrationOutcome.StillMissing : copiedParts.Count == 0 ? OctopusMigrationOutcome.Moved : OctopusMigrationOutcome.Copied;
        return new(result, missing, log.First(l => l.StartsWith("Moved to ", StringComparison.Ordinal)));
    }

    private const string NoteName = "README-Octopus.txt";

    /// <summary>Renames a folder or a file on the same drive; never replaces anything at the destination.</summary>
    private static void Rename(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to, overwrite: false);
    }

    /// <summary>
    /// The MCP pointer names a full path; after the move it must name the program at the new place. At the old place a
    /// launcher, its pointer and a note stay, so AI apps registered with the old path keep starting Octopus.
    /// </summary>
    private static void FinishMcp(string legacy, string data, List<string> log)
    {
        try
        {
            var pointer = Path.Combine(data, "mcp", "current.txt");
            if (File.Exists(pointer))
            {
                var target = File.ReadAllText(pointer).Trim();
                var prefix = legacy.TrimEnd('\\') + Path.DirectorySeparatorChar;
                if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var moved = Path.Combine(data, target[prefix.Length..]);
                    if (File.Exists(moved)) { WriteText(pointer, moved); log.Add("MCP version now: " + moved); }
                }
            }
            var launcher = Path.Combine(data, "mcp", "launcher");
            if (Directory.Exists(launcher))
            {
                var oldLauncher = Path.Combine(legacy, "mcp", "launcher");
                Directory.CreateDirectory(oldLauncher);
                foreach (var file in Directory.EnumerateFiles(launcher))
                {
                    if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    var to = Path.Combine(oldLauncher, Path.GetFileName(file));
                    if (!File.Exists(to)) CopyFile(file, to);
                }
                if (File.Exists(pointer)) WriteText(Path.Combine(legacy, "mcp", "current.txt"), File.ReadAllText(pointer).Trim());
                log.Add("Kept a launcher at " + oldLauncher + " for AI apps registered before the move.");
            }
            var note = Path.Combine(legacy, NoteName);
            if (!File.Exists(note))
                WriteText(note, $"Octopus now keeps its files in {data}.{Environment.NewLine}This folder is kept so nothing is lost and AI apps " +
                    $"registered before the move keep working. Octopus never deletes it.{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Add("MCP launcher at the old place: " + ex.Message); }
    }

    /// <summary>Copies every file that is not at the destination yet. Links are not followed. Failures are listed, relative to <paramref name="root"/>.</summary>
    private static void CopyTree(string from, string to, string root, List<string> missing)
    {
        DirectoryInfo source;
        try
        {
            source = new DirectoryInfo(from);
            Directory.CreateDirectory(to);
            foreach (var file in source.EnumerateFiles())
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var target = Path.Combine(to, file.Name);
                if (File.Exists(target)) continue; // Written at the new place already: the newer one wins.
                if (!CopyFile(file.FullName, target)) missing.Add(Path.GetRelativePath(root, file.FullName));
            }
            foreach (var folder in source.EnumerateDirectories())
            {
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                CopyTree(folder.FullName, Path.Combine(to, folder.Name), root, missing);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { missing.Add(Path.GetRelativePath(root, from)); return; }
        // MCP versions are ordered by creation time: keep the old times so the newest stays the newest.
        try { Directory.SetCreationTimeUtc(to, source.CreationTimeUtc); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Copies through a temporary name, so a half-copied file is never taken for a complete one.</summary>
    private static bool CopyFile(string from, string to)
    {
        var temporary = to + "." + Guid.NewGuid().ToString("N") + ".moving";
        try
        {
            File.Copy(from, temporary);
            File.SetCreationTimeUtc(temporary, File.GetCreationTimeUtc(from));
            File.Move(temporary, to, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return File.Exists(to); }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public static OctopusMigrationRecord? ReadRecord(string data)
    {
        try
        {
            var path = Path.Combine(data, RecordName);
            return File.Exists(path) ? JsonSerializer.Deserialize<OctopusMigrationRecord>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void WriteRecord(string data, OctopusMigrationRecord record) =>
        WriteText(Path.Combine(data, RecordName), JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));

    private static void WriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }

    private static void WriteLog(string data, string legacy, List<string> lines)
    {
        foreach (var folder in new[] { data, legacy })
            try
            {
                var logs = Path.Combine(folder, "Logs");
                if (!Directory.Exists(folder)) continue;
                Directory.CreateDirectory(logs);
                File.AppendAllLines(Path.Combine(logs, "data-folder.log"), lines.Select(l => $"{DateTimeOffset.Now:O} [{Environment.ProcessId} {Path.GetFileName(Environment.ProcessPath)}] {l}"));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string MutexName(string data) =>
        @"Local\Octopus.DataFolder." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToUpperInvariant())))[..16];

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
