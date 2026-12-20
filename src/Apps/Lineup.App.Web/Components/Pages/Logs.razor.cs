using Lineup.App.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Serilog.Events;
using System.Text.Json;

namespace Lineup.App.Web.Components.Pages;

/// <summary>
/// Displays recent in-memory events and retained application log files.
/// </summary>
public partial class Logs : IDisposable
{
    private const string DisplayPreferencesStorageKey = "lineup-logs-display-v1";
    private static readonly LogEventLevel[] _displayLevels = [LogEventLevel.Verbose, LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Fatal];
    private static readonly int[] _pageSizes = [50, 100, 250, 500];
    private readonly Timer _timer;
    private LogEventLevel _minimumLevel = LogEventLevel.Information;
    private string _category = "";
    private string _search = "";
    private int _pageSize = 100;
    private bool _autoRefresh = true;
    private bool _preferencesLoaded;
    private bool _disposed;
    private IReadOnlyList<LineupLogEvent> _events = [];
    private IReadOnlyList<LogFileInfo> _files = [];

    [Inject]
    private ILogEventStore EventStore { get; set; } = default!;

    [Inject]
    private LogFileService LogFiles { get; set; } = default!;

    [Inject]
    private LoggingRuntimeState RuntimeState { get; set; } = default!;

    [Inject]
    private IBrowserDataStore BrowserData { get; set; } = default!;

    [Inject]
    private ILogger<Logs> Logger { get; set; } = default!;

    /// <summary>
    /// Initializes the Logs page refresh timer.
    /// </summary>
    public Logs()
    {
        _timer = new Timer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        Refresh();
        _timer.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        DisplayPreferences? preferences = null;
        try
        {
            preferences = await BrowserData.ReadAsync<DisplayPreferences>(DisplayPreferencesStorageKey);
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "The browser disconnected while restoring log display preferences");
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException or JsonException)
        {
            Logger.LogWarning(ex, "Unable to restore log display preferences from browser storage");
        }

        if (_disposed)
        {
            return;
        }

        if (preferences?.MinimumLevel is { } level && _displayLevels.Contains(level))
        {
            _minimumLevel = level;
        }
        if (preferences?.PageSize is { } pageSize && _pageSizes.Contains(pageSize))
        {
            _pageSize = pageSize;
        }

        _preferencesLoaded = true;
        Refresh();
        StateHasChanged();
    }

    private void OnTimer(object? state)
    {
        if (_autoRefresh)
        {
            _ = InvokeAsync(() =>
            {
                Refresh();
                StateHasChanged();
            });
        }
    }

    private void ToggleAutoRefresh()
    {
        _autoRefresh = !_autoRefresh;
        if (_autoRefresh)
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        _events = EventStore.GetEvents(_minimumLevel, _category, _search, _pageSize);
        _files = LogFiles.GetFiles();
    }

    private void ClearLogs()
    {
        EventStore.Clear();
        Refresh();
    }

    private async Task ChangeMinimumLevelAsync(LogEventLevel level)
    {
        _minimumLevel = level;
        Refresh();
        await SaveDisplayPreferencesAsync();
    }

    private void ChangeCategory(string category)
    {
        _category = category;
        Refresh();
    }

    private void ChangeSearch(string search)
    {
        _search = search;
        Refresh();
    }

    private async Task ChangePageSizeAsync(int pageSize)
    {
        _pageSize = pageSize;
        Refresh();
        await SaveDisplayPreferencesAsync();
    }

    private async Task SaveDisplayPreferencesAsync()
    {
        try
        {
            await BrowserData.WriteAsync(DisplayPreferencesStorageKey, new DisplayPreferences(_minimumLevel, _pageSize));
        }
        catch (JSDisconnectedException ex)
        {
            Logger.LogDebug(ex, "The browser disconnected while saving log display preferences");
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogWarning(ex, "Unable to save log display preferences to browser storage");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }

    private sealed record DisplayPreferences(LogEventLevel? MinimumLevel, int? PageSize);
}
