using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using Hourglass.Models;
using Hourglass.Services;
using Hourglass.Services.Interfaces;
using Hourglass.Utilities;

namespace Hourglass.ViewModels;

/// <summary>
/// The Discord window. It lives as long as the program, not the window, so a run keeps
/// its picture when the window is closed and opened again.
/// </summary>
public sealed class DiscordViewModel : ViewModelBase
{
    /// <summary>The list holds 25 000 names; nobody scrolls that far, they search.</summary>
    private const int MostSearchResults = 100;

    private const int ShortestHoldSeconds = 3;
    private const int LongestHoldSeconds = 3600;

    /// <summary>A year: far past any real use, and well inside what a timer can hold.</summary>
    private const int LongestFarmMinutes = 525_600;

    private readonly DiscordGameCatalog _catalog;
    private readonly DiscordFarmService _farm;
    private readonly DiscordHistory _history;
    private readonly IConfigStore _store;
    private readonly IDialogService _dialogs;

    private IReadOnlyList<DiscordGame> _games = Array.Empty<DiscordGame>();
    private bool _isLoading;
    private bool _isVarietyTab = true;
    private bool _isDiscordOpen;
    private string _batchSizeText;
    private string _holdSecondsText;
    private string _limitText;
    private string _farmHoursText = "";
    private string _farmMinutesText = "";
    private string _search = "";
    private string _status = "";
    private bool _isStatusBad;
    private DiscordGameScope _scope;

    public DiscordViewModel(
        DiscordGameCatalog catalog,
        DiscordFarmService farm,
        DiscordHistory history,
        IConfigStore store,
        IDialogService dialogs)
    {
        _catalog = catalog;
        _farm = farm;
        _history = history;
        _store = store;
        _dialogs = dialogs;

        var config = store.Config.Discord;
        _batchSizeText = config.BatchSize.ToString(CultureInfo.InvariantCulture);
        _holdSecondsText = config.HoldSeconds.ToString(CultureInfo.InvariantCulture);
        _limitText = config.GameLimit?.ToString(CultureInfo.InvariantCulture) ?? "";
        ShowFarmTime(config.FarmMinutes);
        _scope = config.Scope;

        StartCommand = new AsyncRelayCommand(_ => StartAsync(), _ => CanStart);
        StopCommand = new AsyncRelayCommand(_ => _farm.StopAsync(), _ => IsRunning);
        RefreshCommand = new AsyncRelayCommand(_ => LoadAsync(forceRefresh: true), _ => !IsLoading && !IsRunning);
        ResetHistoryCommand = new RelayCommand(_ => ResetHistory(), _ => CanEdit && _history.Count > 0);
        PickGameCommand = new RelayCommand(game => Pick((DiscordGame)game!), _ => CanEdit);
        UnpickGameCommand = new RelayCommand(game => Unpick((DiscordGame)game!), _ => CanEdit);

        _farm.ProgressChanged += OnFarmProgress;
        ShowProgress();
    }

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ResetHistoryCommand { get; }
    public ICommand PickGameCommand { get; }
    public ICommand UnpickGameCommand { get; }

    public ObservableCollection<string> ActiveGames { get; } = new();
    public ObservableCollection<DiscordGame> SearchResults { get; } = new();
    public ObservableCollection<DiscordGame> PickedGames { get; } = new();

    // Only a tab being switched on means anything. A radio button also reports being
    // switched off as a side effect of its neighbour, and treating that as a choice lets
    // two buttons keep flipping each other until the stack runs out.
    public bool IsVarietyTab
    {
        get => _isVarietyTab;
        set
        {
            if (value)
                ShowTab(isVariety: true);
        }
    }

    public bool IsHoursTab
    {
        get => !_isVarietyTab;
        set
        {
            if (value)
                ShowTab(isVariety: false);
        }
    }

    public bool IsFilesScope
    {
        get => _scope == DiscordGameScope.Files;
        set => SetScope(value, DiscordGameScope.Files);
    }

    public bool IsEverythingScope
    {
        get => _scope == DiscordGameScope.Everything;
        set => SetScope(value, DiscordGameScope.Everything);
    }

    public bool IsRpcScope
    {
        get => _scope == DiscordGameScope.RpcOnly;
        set => SetScope(value, DiscordGameScope.RpcOnly);
    }

    public string BatchSizeText
    {
        get => _batchSizeText;
        set
        {
            if (SetProperty(ref _batchSizeText, value))
                OnPropertyChanged(nameof(PlanText));
        }
    }

    public string HoldSecondsText
    {
        get => _holdSecondsText;
        set
        {
            if (SetProperty(ref _holdSecondsText, value))
                OnPropertyChanged(nameof(PlanText));
        }
    }

    public string LimitText
    {
        get => _limitText;
        set
        {
            if (SetProperty(ref _limitText, value))
                OnPropertyChanged(nameof(PlanText));
        }
    }

    public string FarmHoursText
    {
        get => _farmHoursText;
        set => SetProperty(ref _farmHoursText, value);
    }

    public string FarmMinutesText
    {
        get => _farmMinutesText;
        set => SetProperty(ref _farmMinutesText, value);
    }

    public string Search
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value))
                RefreshSearch();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                Requery();
        }
    }

    public bool IsRunning => _farm.IsRunning;

    public bool CanEdit => !IsRunning;

    public bool CanStart => !IsRunning && !IsLoading && _games.Count > 0;

    public string StartButtonText => IsVarietyTab ? "Запустить прогон" : "Запустить фарм";

    public bool IsDiscordOpen
    {
        get => _isDiscordOpen;
        private set
        {
            if (SetProperty(ref _isDiscordOpen, value))
                OnPropertyChanged(nameof(DiscordStateText));
        }
    }

    public string DiscordStateText => IsDiscordOpen ? "Discord запущен" : "Discord не запущен";

    public string CatalogText
    {
        get
        {
            if (_games.Count == 0)
                return IsLoading ? "Загружаем список игр…" : "Список игр не загружен";

            var withFile = _games.Count(game => game.HasFile);
            return $"В базе Discord {_games.Count:N0}, из них с файлом для Windows {withFile:N0}";
        }
    }

    public string HistoryText => _history.Count == 0
        ? "Истории пока нет — прогон начнётся с начала списка."
        : $"Уже показано Discord: {_history.Count:N0} {Plural.Of(_history.Count, "игра", "игры", "игр")}. Они пропускаются.";

    /// <summary>What pressing the button will do, worked out before anyone presses it.</summary>
    public string PlanText
    {
        get
        {
            if (_games.Count == 0)
                return "";

            var count = SelectForRun().Count;
            if (count == 0)
                return "Все игры этого набора уже показаны. Сбросьте историю, чтобы пройти их заново.";

            var batch = ParseInt(BatchSizeText, 8, 1, DiscordFarmService.MaxGamesAtOnce);
            var hold = ParseInt(HoldSecondsText, 15, ShortestHoldSeconds, LongestHoldSeconds);
            var batches = (int)Math.Ceiling(count / (double)batch);
            var estimate = TimeSpan.FromSeconds(batches * (hold + 0.5) + batches / 25 * 30);

            return $"В этот прогон войдёт {count:N0} {Plural.Of(count, "игра", "игры", "игр")}, примерно {TimeFormat.Compact(estimate)}.";
        }
    }

    public string PickedText => $"Выбрано {PickedGames.Count} из {DiscordFarmService.MaxGamesAtOnce}";

    public string Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
                OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => Status.Length > 0;

    public bool IsStatusBad
    {
        get => _isStatusBad;
        private set => SetProperty(ref _isStatusBad, value);
    }

    public string ProgressHeadline
    {
        get
        {
            var progress = _farm.Progress;

            return progress.State switch
            {
                DiscordFarmState.Idle => "Сейчас ничего не запущено",
                DiscordFarmState.CoolingDown => "Пауза, чтобы Discord не ограничил запросы",
                _ when progress.IsHoursFarm => $"Идёт фарм: {TimeFormat.Clock(progress.Elapsed)}",
                _ => $"Пройдено {progress.Done:N0} из {progress.Total:N0}"
            };
        }
    }

    public string ProgressDetail
    {
        get
        {
            var progress = _farm.Progress;

            if (progress.State == DiscordFarmState.Idle)
                return "";

            var failed = progress.Failed > 0 ? $" · не запустилось {progress.Failed}" : "";

            return progress.Remaining is { } remaining
                ? $"Осталось {TimeFormat.Compact(remaining)}{failed}. Окно можно закрыть, работа продолжится."
                : progress.IsHoursFarm
                    ? $"Пока не остановите{failed}. Окно можно закрыть, работа продолжится."
                    : $"Считаем, сколько осталось{failed}";
        }
    }

    public double ProgressValue
    {
        get
        {
            var progress = _farm.Progress;

            if (progress.State == DiscordFarmState.Idle || progress.Total == 0 || progress.IsHoursFarm)
                return 0;

            return progress.Done / (double)progress.Total;
        }
    }

    /// <summary>The window calls this as it opens, and then every few seconds.</summary>
    public void RefreshDiscordState() => IsDiscordOpen = DiscordFarmService.IsDiscordRunning();

    public Task EnsureLoadedAsync() => _games.Count > 0 || IsLoading
        ? Task.CompletedTask
        : LoadAsync(forceRefresh: false);

    private async Task LoadAsync(bool forceRefresh)
    {
        IsLoading = true;
        OnPropertyChanged(nameof(CatalogText));

        try
        {
            _games = await _catalog.LoadAsync(forceRefresh, CancellationToken.None).ConfigureAwait(true);
            SetStatus("", isBad: false);

            RestorePicks();
            RefreshSearch();
        }
        catch (DiscordCatalogException ex)
        {
            SetStatus(ex.Message, isBad: true);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(CatalogText));
            OnPropertyChanged(nameof(PlanText));
            OnPropertyChanged(nameof(HistoryText));
        }
    }

    private async Task StartAsync()
    {
        RefreshDiscordState();

        if (!IsDiscordOpen)
        {
            SetStatus("Сначала запустите приложение Discord: браузерная версия игры не видит.", isBad: true);
            return;
        }

        if (IsVarietyTab)
            StartVariety();
        else
            StartHours();

        await Task.CompletedTask.ConfigureAwait(true);
    }

    private void StartVariety()
    {
        var games = SelectForRun();
        if (games.Count == 0)
        {
            SetStatus("Запускать нечего: все игры этого набора уже показаны.", isBad: true);
            return;
        }

        var batch = ParseInt(BatchSizeText, 8, 1, DiscordFarmService.MaxGamesAtOnce);
        var hold = ParseInt(HoldSecondsText, 15, ShortestHoldSeconds, LongestHoldSeconds);

        BatchSizeText = batch.ToString(CultureInfo.InvariantCulture);
        HoldSecondsText = hold.ToString(CultureInfo.InvariantCulture);

        SaveSettings();
        SetStatus("", isBad: false);
        _farm.StartVariety(games, batch, TimeSpan.FromSeconds(hold));
    }

    private void StartHours()
    {
        if (PickedGames.Count == 0)
        {
            SetStatus("Выберите хотя бы одну игру в списке слева.", isBad: true);
            return;
        }

        var minutes = ParseFarmMinutes(FarmHoursText, FarmMinutesText);
        ShowFarmTime(minutes);

        SaveSettings();
        SetStatus("", isBad: false);
        _farm.StartHours(PickedGames.ToList(), minutes is { } value ? TimeSpan.FromMinutes(value) : null);
    }

    /// <summary>Games the run would go through, in Discord's order, history left out.</summary>
    private IReadOnlyList<DiscordGame> SelectForRun()
    {
        IEnumerable<DiscordGame> games = _scope switch
        {
            DiscordGameScope.Files => _games.Where(game => game.HasFile),
            DiscordGameScope.RpcOnly => _games.Where(game => !game.HasFile),
            _ => _games
        };

        games = games.Where(game => !_history.Contains(game.Id));

        return int.TryParse(LimitText, out var limit) && limit > 0
            ? games.Take(limit).ToList()
            : games.ToList();
    }

    private void SaveSettings()
    {
        var config = _store.Config.Discord;

        config.BatchSize = ParseInt(BatchSizeText, 8, 1, DiscordFarmService.MaxGamesAtOnce);
        config.HoldSeconds = ParseInt(HoldSecondsText, 15, ShortestHoldSeconds, LongestHoldSeconds);
        config.GameLimit = int.TryParse(LimitText, out var limit) && limit > 0 ? limit : null;
        config.Scope = _scope;
        config.FarmMinutes = ParseFarmMinutes(FarmHoursText, FarmMinutesText);
        config.FarmGameIds = PickedGames.Select(game => game.Id).ToList();

        _store.Save();
    }

    private void ShowTab(bool isVariety)
    {
        if (!SetProperty(ref _isVarietyTab, isVariety, nameof(IsVarietyTab)))
            return;

        OnPropertyChanged(nameof(IsHoursTab));
        OnPropertyChanged(nameof(StartButtonText));
    }

    private void SetScope(bool isOn, DiscordGameScope scope)
    {
        if (!isOn || _scope == scope)
            return;

        _scope = scope;

        OnPropertyChanged(nameof(IsFilesScope));
        OnPropertyChanged(nameof(IsEverythingScope));
        OnPropertyChanged(nameof(IsRpcScope));
        OnPropertyChanged(nameof(PlanText));
    }

    private void ResetHistory()
    {
        if (!_dialogs.Confirm(
                "Сбросить историю",
                "Следующий прогон пойдёт с начала списка, включая игры, которые Discord уже видел. Значки это не затронет."))
        {
            return;
        }

        _history.Clear();

        OnPropertyChanged(nameof(HistoryText));
        OnPropertyChanged(nameof(PlanText));
    }

    private void Pick(DiscordGame game)
    {
        if (PickedGames.Contains(game))
            return;

        if (PickedGames.Count >= DiscordFarmService.MaxGamesAtOnce)
        {
            SetStatus($"Больше {DiscordFarmService.MaxGamesAtOnce} игр одновременно запустить нельзя.", isBad: true);
            return;
        }

        // Two games wanting one file name cannot run side by side.
        var fileName = System.IO.Path.GetFileName(game.RelativePath ?? "");
        var clash = fileName.Length > 0
            ? PickedGames.FirstOrDefault(other =>
                string.Equals(System.IO.Path.GetFileName(other.RelativePath ?? ""), fileName, StringComparison.OrdinalIgnoreCase))
            : null;

        if (clash is not null)
        {
            SetStatus($"«{game.Name}» и «{clash.Name}» используют один файл {fileName}, вместе они не запустятся.", isBad: true);
            return;
        }

        PickedGames.Add(game);
        SetStatus("", isBad: false);
        OnPropertyChanged(nameof(PickedText));
        SaveSettings();
    }

    private void Unpick(DiscordGame game)
    {
        PickedGames.Remove(game);
        OnPropertyChanged(nameof(PickedText));
        SaveSettings();
    }

    private void RestorePicks()
    {
        PickedGames.Clear();

        var byId = _games.ToDictionary(game => game.Id);
        foreach (var id in _store.Config.Discord.FarmGameIds)
        {
            if (byId.TryGetValue(id, out var game))
                PickedGames.Add(game);
        }

        OnPropertyChanged(nameof(PickedText));
    }

    private void RefreshSearch()
    {
        SearchResults.Clear();

        var query = Search.Trim();

        // Games with a real file first: Discord may not count the others.
        var matches = _games
            .Where(game => query.Length == 0 || game.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(game => !game.HasFile)
            .Take(MostSearchResults);

        foreach (var game in matches)
            SearchResults.Add(game);
    }

    private void OnFarmProgress(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;

        dispatcher.BeginInvoke(ShowProgress);
    }

    private void ShowProgress()
    {
        var progress = _farm.Progress;

        ActiveGames.Clear();
        foreach (var name in progress.ActiveGames)
            ActiveGames.Add(name);

        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(ProgressHeadline));
        OnPropertyChanged(nameof(ProgressDetail));
        OnPropertyChanged(nameof(ProgressValue));

        if (progress.State == DiscordFarmState.Idle)
        {
            OnPropertyChanged(nameof(HistoryText));
            OnPropertyChanged(nameof(PlanText));

            if (progress.Outcome is { } outcome)
                SetStatus(outcome, isBad: false);
        }

        Requery();
    }

    private void SetStatus(string text, bool isBad)
    {
        Status = text;
        IsStatusBad = isBad;
    }

    private static int ParseInt(string text, int fallback, int minimum, int maximum) =>
        Math.Clamp(int.TryParse(text, out var value) ? value : fallback, minimum, maximum);

    /// <summary>
    /// Adds the two fields up. Both empty means no time limit, which is why anything
    /// that is not a positive number counts as nothing rather than as an error.
    /// </summary>
    private static int? ParseFarmMinutes(string hours, string minutes)
    {
        var total = Math.Round(ParseAmount(hours) * 60 + ParseAmount(minutes));

        return total > 0 ? (int)Math.Min(total, LongestFarmMinutes) : null;
    }

    /// <summary>Takes "1,5" and "1.5" alike.</summary>
    private static double ParseAmount(string text) =>
        double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount > 0
            ? amount
            : 0;

    /// <summary>Spreads a total back over the fields, so 90 minutes reads as 1 and 30.</summary>
    private void ShowFarmTime(int? minutes)
    {
        FarmHoursText = minutes >= 60 ? (minutes / 60).ToString()! : "";
        FarmMinutesText = minutes % 60 > 0 ? (minutes % 60).ToString()! : "";
    }

    private static void Requery() => CommandManager.InvalidateRequerySuggested();
}
