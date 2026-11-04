using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hourglass.Models;
using Hourglass.Services.Interfaces;

namespace Hourglass.Services;

/// <summary>
/// Discord's public list of games it can recognise, boiled down to what a run needs.
/// The raw list is 13 MB and barely changes, so a copy is kept and refreshed twice a day;
/// when Discord cannot be reached the old copy is good enough.
/// </summary>
public sealed class DiscordGameCatalog
{
    private const string Url = "https://discord.com/api/v9/applications/detectable";
    private const int MaxAttempts = 3;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(12);

    /// <summary>Longer rate limits are not sat through: the saved copy is used instead.</summary>
    private static readonly TimeSpan LongestRetryWait = TimeSpan.FromSeconds(30);

    private static readonly string CacheFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppPaths.ProductName,
        "discord-games.json");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAppLogger _logger;

    public DiscordGameCatalog(IHttpClientFactory httpClientFactory, IAppLogger logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <exception cref="DiscordCatalogException">Nothing could be fetched and no copy is saved.</exception>
    public async Task<IReadOnlyList<DiscordGame>> LoadAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var saved = ReadCache();

        if (!forceRefresh && saved is not null &&
            DateTime.UtcNow - File.GetLastWriteTimeUtc(CacheFile) < CacheLifetime)
        {
            return saved;
        }

        try
        {
            var games = await FetchAsync(cancellationToken).ConfigureAwait(false);
            WriteCache(games);
            _logger.Info(AppLogScopes.App, $"Discord: база игр обновлена, всего {games.Count}");
            return games;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or DiscordCatalogException
                                       || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            if (saved is null)
                throw ex as DiscordCatalogException
                      ?? new DiscordCatalogException("Discord не отдал список игр. Проверьте, открывается ли он без VPN и с ним.", ex);

            _logger.Warn(AppLogScopes.App, $"Discord: базу обновить не удалось, используем сохранённую — {ex.Message}");
            return saved;
        }
    }

    /// <summary>
    /// Turns a name from Discord's list into a path that is safe to create under our own
    /// folder. The list is someone else's data, so nothing in it gets to climb out with
    /// "..", name a drive, or carry a character Windows refuses. Null when nothing is left.
    /// </summary>
    public static string? ToSafeRelativePath(string rawName)
    {
        // A leading ">" tells Discord to match the file name alone; it is not part of the name.
        var trimmed = rawName.Trim().TrimStart('>').Trim();
        var invalid = Path.GetInvalidFileNameChars();

        var parts = trimmed
            .Split('/', '\\')
            .Where(part => part is not ("." or ".."))
            .Select(part => new string(part.Where(character => !invalid.Contains(character)).ToArray()))
            .Select(part => part.TrimEnd('.', ' '))
            .Where(part => part.Length > 0)
            .ToList();

        if (parts.Count == 0)
            return null;

        var path = Path.Combine(parts.ToArray());
        return Path.HasExtension(path) ? path : path + ".exe";
    }

    /// <summary>
    /// A stand-in wearing one of these names would be taken for the real thing: Hourglass
    /// itself looks for Steam to stand aside and for Discord to know it can start.
    /// </summary>
    private static bool ImpersonatesWhatWeWatch(string relativePath)
    {
        var name = Path.GetFileNameWithoutExtension(relativePath);

        return name.StartsWith("discord", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("steam", StringComparison.OrdinalIgnoreCase)
               || name.Equals(AppPaths.ProductName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<DiscordGame>> FetchAsync(CancellationToken cancellationToken)
    {
        using var client = _httpClientFactory.CreateClient(HttpClients.Discord);

        for (var attempt = 1; ; attempt++)
        {
            using var response = await client
                .GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                if (attempt >= MaxAttempts || wait > LongestRetryWait)
                    throw new DiscordCatalogException($"Discord ограничил запросы. Попробуйте через {Math.Ceiling(wait.TotalSeconds)} с.");

                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                continue;
            }

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var apps = await JsonSerializer
                .DeserializeAsync<List<RawApp>>(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (apps is null || apps.Count == 0)
                throw new DiscordCatalogException("Discord прислал пустой список игр.");

            return apps.Select(ToGame).ToList();
        }
    }

    private static DiscordGame ToGame(RawApp app)
    {
        var windows = (app.Executables ?? new List<RawExecutable>())
            .Where(file => string.Equals(file.Os, "win32", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // The game itself rather than its launcher, when Discord knows both.
        var file = windows.FirstOrDefault(entry => entry.IsLauncher != true) ?? windows.FirstOrDefault();
        var path = file?.Name is { } name ? ToSafeRelativePath(name) : null;

        return path is null || ImpersonatesWhatWeWatch(path)
            ? new DiscordGame(app.Id, app.Name, null, null)
            : new DiscordGame(app.Id, app.Name, path, file?.Arguments);
    }

    private static List<DiscordGame>? ReadCache()
    {
        try
        {
            if (!File.Exists(CacheFile))
                return null;

            var games = JsonSerializer.Deserialize<List<DiscordGame>>(File.ReadAllText(CacheFile));
            return games is { Count: > 0 } ? games : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteCache(IReadOnlyList<DiscordGame> games)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);

            var draft = CacheFile + ".tmp";
            File.WriteAllText(draft, JsonSerializer.Serialize(games));
            File.Move(draft, CacheFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn(AppLogScopes.App, $"Discord: базу не удалось сохранить — {ex.Message}");
        }
    }

    private sealed class RawApp
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("executables")]
        public List<RawExecutable>? Executables { get; set; }
    }

    private sealed class RawExecutable
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("os")]
        public string? Os { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }

        [JsonPropertyName("is_launcher")]
        public bool? IsLauncher { get; set; }
    }
}

public sealed class DiscordCatalogException : Exception
{
    public DiscordCatalogException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
