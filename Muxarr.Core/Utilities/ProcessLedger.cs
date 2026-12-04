using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Muxarr.Core.Utilities;

// The processes this install started, so stopping them never touches someone else's ffmpeg.
// Kept on disk too: after a crash the next start still knows which ones were its own.
public static class ProcessLedger
{
    private sealed record Entry(string Name, DateTime StartedUtc);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<int, Entry> Entries = new();
    private static string? _file;

    // Beside the database, where only this install writes. Without a database file, a temp file named after the install.
    public static string FileFor(string? databaseFile, string installKey)
    {
        if (File.Exists(databaseFile))
        {
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databaseFile))!, "muxarr.pids");
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installKey)))[..16];
        return Path.Combine(Path.GetTempPath(), $"muxarr-{hash}.pids");
    }

    // Takes over what an earlier run wrote there and keeps the file current from here on.
    public static void Open(string file)
    {
        lock (Gate)
        {
            _file = file;
            foreach (var (pid, entry) in Read(file))
            {
                Entries.TryAdd(pid, entry);
            }
        }
    }

    public static void Add(Process process)
    {
        try
        {
            var entry = new Entry(process.ProcessName, process.StartTime.ToUniversalTime());
            lock (Gate)
            {
                Entries[process.Id] = entry;
                Save();
            }
        }
        catch (Exception)
        {
            // Already gone, or the system will not say when it started. Nothing to remember then.
        }
    }

    public static void Remove(int pid)
    {
        lock (Gate)
        {
            if (Entries.Remove(pid))
            {
                Save();
            }
        }
    }

    // Kills what is in the ledger under one of these names and is still that same process.
    public static void Kill(params string[] names)
    {
        List<KeyValuePair<int, Entry>> entries;
        lock (Gate)
        {
            entries = Entries.Where(e => names.Contains(e.Value.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        foreach (var (pid, entry) in entries)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (IsSame(process, entry))
                {
                    process.Kill();
                }
            }
            catch (Exception)
            {
                // No such process any more, or not ours to look at.
            }

            lock (Gate)
            {
                // Only this entry: the id may already belong to something started since.
                if (((ICollection<KeyValuePair<int, Entry>>)Entries).Remove(new(pid, entry)))
                {
                    Save();
                }
            }
        }
    }

    // A process id gets handed out again, so the name and the start time have to match as well.
    private static bool IsSame(Process process, Entry entry)
    {
        return string.Equals(process.ProcessName, entry.Name, StringComparison.OrdinalIgnoreCase)
               && Math.Abs((process.StartTime.ToUniversalTime() - entry.StartedUtc).TotalSeconds) < 2;
    }

    private static void Save()
    {
        if (_file == null)
        {
            return;
        }

        try
        {
            if (Entries.Count == 0)
            {
                File.Delete(_file);
                return;
            }

            // Written beside it and moved over, so a crash halfway leaves the old list and not an empty file.
            File.WriteAllLines(_file + ".new", Entries.Select(e =>
                string.Create(CultureInfo.InvariantCulture, $"{e.Key}|{e.Value.StartedUtc.Ticks}|{e.Value.Name}")));
            File.Move(_file + ".new", _file, true);
        }
        catch (Exception)
        {
            // The ledger is a safety net for the next start. Running the tools does not depend on it.
        }
    }

    private static Dictionary<int, Entry> Read(string file)
    {
        var result = new Dictionary<int, Entry>();
        try
        {
            foreach (var line in File.Exists(file) ? File.ReadAllLines(file) : [])
            {
                var parts = line.Split('|', 3);
                if (parts.Length == 3
                    && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                {
                    result[pid] = new Entry(parts[2], new DateTime(ticks, DateTimeKind.Utc));
                }
            }
        }
        catch (Exception)
        {
            // An unreadable ledger means nothing is known about an earlier run.
        }

        return result;
    }
}
