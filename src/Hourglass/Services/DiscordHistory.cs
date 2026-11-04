using System.IO;

namespace Hourglass.Services;

/// <summary>
/// Remembers which games Discord has already been shown, so a run stopped halfway picks
/// up where it left off. Several thousand long ids would bloat the settings file, and
/// they only ever grow, so they get an append-only file of their own.
/// </summary>
public sealed class DiscordHistory
{
    private static readonly string FilePath = Path.Combine(AppPaths.DataDirectory, "discord-history.txt");

    private readonly object _gate = new();
    private HashSet<string>? _played;

    public int Count
    {
        get
        {
            lock (_gate)
                return Played.Count;
        }
    }

    public bool Contains(string id)
    {
        lock (_gate)
            return Played.Contains(id);
    }

    public void Add(IEnumerable<string> ids)
    {
        lock (_gate)
        {
            var fresh = ids.Where(Played.Add).ToList();
            if (fresh.Count == 0)
                return;

            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.AppendAllLines(FilePath, fresh);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _played = new HashSet<string>();
            File.Delete(FilePath);
        }
    }

    private HashSet<string> Played => _played ??= File.Exists(FilePath)
        ? new HashSet<string>(File.ReadAllLines(FilePath).Where(line => line.Length > 0))
        : new HashSet<string>();
}
