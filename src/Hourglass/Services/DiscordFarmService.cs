using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Hourglass.Models;
using Hourglass.Services.Interfaces;
using Hourglass.Utilities;

namespace Hourglass.Services;

public enum DiscordFarmState
{
    Idle,
    Running,
    CoolingDown
}

/// <summary>Where a run is right now. A new one is published for every change.</summary>
public sealed record DiscordFarmProgress(
    DiscordFarmState State,
    bool IsHoursFarm,
    int Done,
    int Total,
    int Failed,
    IReadOnlyList<string> ActiveGames,
    TimeSpan Elapsed,
    TimeSpan? Remaining,
    string? Outcome)
{
    public static DiscordFarmProgress Idle { get; } = new(
        DiscordFarmState.Idle, false, 0, 0, 0, Array.Empty<string>(), TimeSpan.Zero, null, null);
}

/// <summary>
/// Makes the Discord desktop app believe games are running.
///
/// Discord learns what you play by looking through the running processes for file names
/// from its list, so a small do-nothing program under the right name is enough — no
/// token, nothing injected, Discord itself left untouched. Two things are built on that:
/// walking through the list a few games at a time for the Game Variety badge, and
/// keeping a fixed handful running for the Game Time badge. Games with no Windows file
/// are announced over Discord's local pipe instead.
///
/// The idea and the working numbers come from mimic by Timon2306 (MIT).
/// </summary>
public sealed class DiscordFarmService : IDisposable
{
    public const int MaxGamesAtOnce = 20;

    private const string StubResource = "stub.exe";

    /// <summary>A pause after this many batches keeps Discord from rate limiting the run.</summary>
    private const int BatchesBetweenCooldowns = 25;

    /// <summary>Enough to explain what went wrong without filling the journal.</summary>
    private const int MostFailuresWorthLogging = 10;

    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LaunchSpacing = TimeSpan.FromMilliseconds(40);

    /// <summary>Lets Discord's own process scan notice the batch has gone.</summary>
    private static readonly TimeSpan BetweenBatches = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private static readonly string[] DiscordProcessNames =
    {
        "Discord", "DiscordCanary", "DiscordPTB", "DiscordDevelopment"
    };

    /// <summary>
    /// The temp folder is where this has been proven to work, and Discord matches on the
    /// tail of a path, so nothing about the location shows.
    /// </summary>
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "hourglass-discord");

    private static readonly string BaseStub = Path.Combine(Root, "stand-in.bin");

    private readonly IAppLogger _logger;
    private readonly DiscordHistory _history;
    private readonly List<RunningGame> _active = new();

    private IntPtr _job;
    private CancellationTokenSource? _stop;
    private Task? _run;
    private int _failuresLogged;
    private volatile DiscordFarmProgress _progress = DiscordFarmProgress.Idle;

    public DiscordFarmService(IAppLogger logger, DiscordHistory history)
    {
        _logger = logger;
        _history = history;
    }

    /// <summary>Raised on a worker thread.</summary>
    public event EventHandler? ProgressChanged;

    public DiscordFarmProgress Progress => _progress;

    public bool IsRunning => _progress.State != DiscordFarmState.Idle;

    public static bool IsDiscordRunning()
    {
        foreach (var name in DiscordProcessNames)
        {
            var processes = Process.GetProcessesByName(name);
            var found = processes.Length > 0;

            foreach (var process in processes)
                process.Dispose();

            if (found)
                return true;
        }

        return false;
    }

    /// <summary>Walks through the games a batch at a time, remembering each finished one.</summary>
    public void StartVariety(IReadOnlyList<DiscordGame> games, int batchSize, TimeSpan hold)
    {
        var pool = games.ToList();
        var size = Math.Clamp(batchSize, 1, MaxGamesAtOnce);

        Begin(
            new DiscordFarmProgress(DiscordFarmState.Running, false, 0, pool.Count, 0, Array.Empty<string>(), TimeSpan.Zero, null, null),
            $"Discord: прогон «Универсал», игр {pool.Count}, по {size} на {hold.TotalSeconds:0} с",
            token => RunVarietyAsync(pool, size, hold, token));
    }

    /// <summary>Keeps the games running until told to stop or until the time is up.</summary>
    public void StartHours(IReadOnlyList<DiscordGame> games, TimeSpan? duration)
    {
        var set = TakeBatch(games.ToList(), MaxGamesAtOnce);

        Begin(
            new DiscordFarmProgress(DiscordFarmState.Running, true, 0, set.Count, 0, Array.Empty<string>(), TimeSpan.Zero, duration, null),
            $"Discord: фарм часов, игр {set.Count}",
            token => RunHoursAsync(set, duration, token));
    }

    public async Task StopAsync()
    {
        _stop?.Cancel();

        if (_run is { } run)
            await run.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop?.Cancel();
        SafeExec.Try(() => _run?.Wait(StopWait));

        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    private void Begin(DiscordFarmProgress first, string announcement, Func<CancellationToken, Task<string>> work)
    {
        if (IsRunning)
            throw new InvalidOperationException("Прогон уже идёт");

        _stop?.Dispose();
        _stop = new CancellationTokenSource();
        _failuresLogged = 0;

        Publish(first);
        _logger.Info(AppLogScopes.App, announcement);

        var token = _stop.Token;
        _run = Task.Run(() => RunAsync(work, token), CancellationToken.None);
    }

    /// <summary>
    /// Everything ends here, however it ended: the stand-ins go, the folder goes, and
    /// the outcome is left on show until the next run.
    /// </summary>
    private async Task RunAsync(Func<CancellationToken, Task<string>> work, CancellationToken token)
    {
        string outcome;

        try
        {
            PrepareFolder();
            outcome = await work(token).ConfigureAwait(false);
            _logger.Success(AppLogScopes.App, $"Discord: {outcome}");
        }
        catch (OperationCanceledException)
        {
            outcome = "Остановлено. Законченные партии сохранены, можно продолжить позже.";
            _logger.Info(AppLogScopes.App, "Discord: остановлено");
        }
        catch (DiscordClosedException ex)
        {
            outcome = ex.Message;
            _logger.Warn(AppLogScopes.App, $"Discord: {ex.Message}");
        }
        catch (Exception ex)
        {
            outcome = $"Прогон оборвался: {ex.Message}";
            _logger.Error(AppLogScopes.App, "Discord: прогон оборвался", ex);
        }

        ReleaseAll();
        RemoveFolder();

        Publish(_progress with
        {
            State = DiscordFarmState.Idle,
            ActiveGames = Array.Empty<string>(),
            Remaining = null,
            Outcome = outcome
        });
    }

    private async Task<string> RunVarietyAsync(List<DiscordGame> pool, int batchSize, TimeSpan hold, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var total = pool.Count;
        var done = 0;
        var failed = 0;
        var batches = 0;

        while (pool.Count > 0)
        {
            token.ThrowIfCancellationRequested();

            if (batches > 0 && batches % BatchesBetweenCooldowns == 0)
            {
                Publish(_progress with { State = DiscordFarmState.CoolingDown, ActiveGames = Array.Empty<string>() });
                await Task.Delay(Cooldown, token).ConfigureAwait(false);
            }

            EnsureDiscordIsOpen();

            var batch = TakeBatch(pool, batchSize);
            batches++;

            await LaunchAsync(batch, token).ConfigureAwait(false);
            var started = _active.Select(game => game.Game.Id).ToList();
            failed += batch.Count - started.Count;

            Publish(new DiscordFarmProgress(
                DiscordFarmState.Running, false, done, total, failed,
                _active.Select(game => game.Game.Name).ToList(),
                clock.Elapsed, Estimate(clock.Elapsed, done, total, batchSize, hold), null));

            await Task.Delay(hold, token).ConfigureAwait(false);

            // A batch Discord was not there to see has not happened, so it stays unrecorded.
            EnsureDiscordIsOpen();

            ReleaseAll();
            _history.Add(started);
            done += batch.Count;

            Publish(_progress with { Done = done, Elapsed = clock.Elapsed, ActiveGames = Array.Empty<string>() });

            if (pool.Count > 0)
                await Task.Delay(BetweenBatches, token).ConfigureAwait(false);
        }

        return failed == 0
            ? $"Готово: Discord показали {Plural.Games(done)}. Значок обновляется раз в 1–2 дня."
            : $"Готово: Discord показали {Plural.Games(done - failed)}, не запустилось {failed}. Значок обновляется раз в 1–2 дня.";
    }

    private async Task<string> RunHoursAsync(List<DiscordGame> set, TimeSpan? duration, CancellationToken token)
    {
        EnsureDiscordIsOpen();

        await LaunchAsync(set, token).ConfigureAwait(false);

        if (_active.Count == 0)
            throw new InvalidOperationException("ни одна игра не запустилась");

        var clock = Stopwatch.StartNew();
        var failed = set.Count - _active.Count;

        while (duration is null || clock.Elapsed < duration)
        {
            Publish(new DiscordFarmProgress(
                DiscordFarmState.Running, true, _active.Count, set.Count, failed,
                _active.Select(game => game.Game.Name).ToList(),
                clock.Elapsed, duration - clock.Elapsed, null));

            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);

            EnsureDiscordIsOpen();
            DropTheDead();

            if (_active.Count == 0)
                throw new InvalidOperationException("все игры завершились сами");
        }

        return $"Готово: фарм длился {TimeFormat.Compact(clock.Elapsed)}, игр в работе: {_active.Count}.";
    }

    /// <summary>
    /// Takes up to <paramref name="size"/> games out of the pool. Two games wanting the
    /// same file name cannot run side by side, so the later one simply waits its turn.
    /// </summary>
    private static List<DiscordGame> TakeBatch(List<DiscordGame> pool, int size)
    {
        var batch = new List<DiscordGame>(size);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in pool)
        {
            if (batch.Count == size)
                break;

            if (game.RelativePath is null || names.Add(Path.GetFileName(game.RelativePath)))
                batch.Add(game);
        }

        var taken = new HashSet<DiscordGame>(batch);
        pool.RemoveAll(taken.Contains);

        return batch;
    }

    private static TimeSpan? Estimate(TimeSpan elapsed, int done, int total, int batchSize, TimeSpan hold)
    {
        if (done > 0)
            return elapsed / done * (total - done);

        var batches = (int)Math.Ceiling(total / (double)batchSize);
        return (hold + BetweenBatches) * batches + Cooldown * (batches / BatchesBetweenCooldowns);
    }

    private static void EnsureDiscordIsOpen()
    {
        if (!IsDiscordRunning())
            throw new DiscordClosedException();
    }

    private async Task LaunchAsync(IEnumerable<DiscordGame> games, CancellationToken token)
    {
        var startedAt = DateTimeOffset.UtcNow;

        foreach (var game in games)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                _active.Add(game.RelativePath is { } path
                    ? StartStandIn(game, path)
                    : new RunningGame(game, null, null, await OpenPipeAsync(game, startedAt, token).ConfigureAwait(false)));
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
            {
                if (_failuresLogged++ < MostFailuresWorthLogging)
                    _logger.Warn(AppLogScopes.App, $"Discord: «{game.Name}» не запустилась — {ex.Message}");
            }

            await Task.Delay(LaunchSpacing, token).ConfigureAwait(false);
        }
    }

    private static async Task<DiscordIpcSession> OpenPipeAsync(DiscordGame game, DateTimeOffset startedAt, CancellationToken token)
    {
        var session = await DiscordIpcSession.OpenAsync(game.Id, token).ConfigureAwait(false);

        try
        {
            await session.SetActivityAsync(startedAt, token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private RunningGame StartStandIn(DiscordGame game, string relativePath)
    {
        var file = Path.GetFullPath(Path.Combine(Root, relativePath));

        if (!file.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Путь выходит за пределы рабочей папки");

        var folder = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(folder);

        // A hard link costs no disk space; the copy is for drives that cannot do it.
        if (!File.Exists(file) && !CreateHardLink(file, BaseStub, IntPtr.Zero))
            File.Copy(BaseStub, file);

        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder
        };

        start.ArgumentList.Add(game.Name);

        // Discord tells a few games apart by their command line.
        foreach (var argument in (game.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            start.ArgumentList.Add(argument);

        var process = Process.Start(start) ?? throw new IOException("Процесс не создан");

        if (_job != IntPtr.Zero)
            AssignProcessToJobObject(_job, process.Handle);

        SafeExec.Try(() => process.PriorityClass = ProcessPriorityClass.BelowNormal);

        return new RunningGame(game, process, file, null);
    }

    private void DropTheDead()
    {
        foreach (var game in _active.Where(game => game.Process is { HasExited: true }).ToList())
        {
            _logger.Warn(AppLogScopes.App, $"Discord: «{game.Game.Name}» завершилась, часы по ней не идут");
            Release(game);
            _active.Remove(game);
        }
    }

    private void ReleaseAll()
    {
        foreach (var game in _active)
            Release(game);

        _active.Clear();
    }

    private static void Release(RunningGame game)
    {
        game.Pipe?.Dispose();

        if (game.Process is { } process)
        {
            SafeExec.Try(() =>
            {
                process.Kill();
                process.WaitForExit(2000);
            });

            process.Dispose();
        }

        if (game.File is { } file)
            RemoveFileAndEmptyFolders(file);
    }

    private static void RemoveFileAndEmptyFolders(string file)
    {
        SafeExec.Try(() =>
        {
            File.Delete(file);

            for (var folder = Path.GetDirectoryName(file);
                 folder is not null && !folder.Equals(Root, StringComparison.OrdinalIgnoreCase);
                 folder = Path.GetDirectoryName(folder))
            {
                if (Directory.EnumerateFileSystemEntries(folder).Any())
                    return;

                Directory.Delete(folder);
            }
        });
    }

    private void PrepareFolder()
    {
        EnsureJob();
        RemoveFolder();
        Directory.CreateDirectory(Root);

        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(StubResource)
                             ?? throw new InvalidOperationException("в сборке нет заглушки");
        using var output = File.Create(BaseStub);
        resource.CopyTo(output);
    }

    private static void RemoveFolder() => SafeExec.Try(() =>
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    });

    /// <summary>
    /// Ties the stand-ins' lifetime to ours: when Hourglass goes, however it goes, Windows
    /// closes the job and takes them along instead of leaving games "running" for ever.
    /// </summary>
    private void EnsureJob()
    {
        if (_job != IntPtr.Zero)
            return;

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return;

        var limits = new ExtendedLimits
        {
            Basic = new BasicLimits { Flags = KillOnJobClose }
        };

        if (SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            _job = job;
        else
            CloseHandle(job);
    }

    private void Publish(DiscordFarmProgress progress)
    {
        _progress = progress;
        ProgressChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed record RunningGame(DiscordGame Game, Process? Process, string? File, DiscordIpcSession? Pipe);

    private sealed class DiscordClosedException : Exception
    {
        public DiscordClosedException()
            : base("Discord закрылся — прогон остановлен. Откройте его и запустите снова, пройденные игры не потеряются.")
        {
        }
    }

    private const uint KillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint Flags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW", SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr attributes);
}
