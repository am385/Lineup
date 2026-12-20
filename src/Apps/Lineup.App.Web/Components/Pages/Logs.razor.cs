using Lineup.App.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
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
    private static readonly TimeSpan _refreshInterval = TimeSpan.FromSeconds(2);
    private static readonly LogEventLevel[] _displayLevels = [LogEventLevel.Verbose, LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Fatal];
    private static readonly int[] _pageSizes = [50, 100, 250, 500];
    private ITimer? _timer;
    private LogEventLevel _minimumLevel = LogEventLevel.Information;
    private string _category = "";
    private string _search = "";
    private int _pageSize = 100;
    private bool _autoRefresh = true;
    private bool _preferencesLoaded;
    private bool _disposed;
    private bool _canCaptureMinimumLevel;
    private bool _filesEnabled;
    private IReadOnlyList<LineupLogEvent> _events = [];
    private IReadOnlyList<LineupLogEvent> _refreshEvents = [];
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

    [Inject]
    private TimeProvider Clock { get; set; } = default!;

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        Refresh();
        _timer = Clock.CreateTimer(OnTimer, null, _refreshInterval, _refreshInterval);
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
        _ = InvokeAsync(() =>
        {
            if (!_disposed && _autoRefresh && UpdateSnapshot(automatic: true))
            {
                StateHasChanged();
            }
        });
    }

    private void ToggleAutoRefresh()
    {
        _autoRefresh = !_autoRefresh;
        if (_autoRefresh)
        {
            Refresh();
        }
    }

    private void Refresh() => UpdateSnapshot(automatic: false);

    private bool UpdateSnapshot(bool automatic)
    {
        var refreshEvents = EventStore.GetEvents(_minimumLevel, _category, _search, _pageSize, CanTriggerRefresh);
        var canCaptureMinimumLevel = RuntimeState.ActiveApplicationFilter.CanCaptureLevel(_minimumLevel);
        var filesEnabled = RuntimeState.FileSettings.Enabled;
        var files = filesEnabled ? LogFiles.GetFiles() : [];
        // A redraw can append diagnostics to both the event store and the current file.
        if (automatic && _canCaptureMinimumLevel == canCaptureMinimumLevel && _filesEnabled == filesEnabled &&
            _refreshEvents.SequenceEqual(refreshEvents) &&
            _files.Select(file => file.Name).ToHashSet(StringComparer.Ordinal).SetEquals(files.Select(file => file.Name)))
        {
            return false;
        }

        _events = _minimumLevel > LogEventLevel.Debug ? refreshEvents : EventStore.GetEvents(_minimumLevel, _category, _search, _pageSize);
        _refreshEvents = refreshEvents;
        _files = files;
        _canCaptureMinimumLevel = canCaptureMinimumLevel;
        _filesEnabled = filesEnabled;
        return true;
    }

    private static bool CanTriggerRefresh(LineupLogEvent entry) =>
        entry.Level > LogEventLevel.Debug ||
        (entry.Category != typeof(Renderer).FullName && entry.Category != "Microsoft.AspNetCore.Components.Server.Circuits.RemoteRenderer");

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
        _timer?.Dispose();
    }

    private sealed record DisplayPreferences(LogEventLevel? MinimumLevel, int? PageSize);
}
