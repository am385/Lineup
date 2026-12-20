using AngleSharp.Html.Dom;
using Bunit;
using Lineup.App.Web.Components.Pages;
using Lineup.App.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Serilog;
using Serilog.Events;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>
/// Verifies the Web log viewer.
/// </summary>
public class LogsTests
{
    private const string DisplayPreferencesStorageKey = "lineup-logs-display-v1";

    /// <summary>
    /// Verifies the category and search filters initially display their placeholders without literal backing-field names.
    /// </summary>
    [Fact]
    public async Task Render_InitialFilters_AreEmpty()
    {
        // Arrange
        await using var context = CreateContext();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(store);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));

        // Act
        var component = context.Render<Logs>();

        // Assert
        Assert.Equal(string.Empty, component.Find("#logCategory").GetAttribute("value"));
        Assert.Equal(string.Empty, component.Find("#logSearch").GetAttribute("value"));
    }

    /// <summary>
    /// Verifies changes to both dropdowns are restored and applied on a fresh page visit.
    /// </summary>
    [Fact]
    public async Task ChangeDisplayPreferences_Revisit_RestoresSelectionsAndFiltersEvents()
    {
        // Arrange
        await using var context = CreateContext();
        await using var revisitedContext = new BunitContext();
        revisitedContext.Services.AddScoped<IBrowserDataStore, BrowserDataStore>();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        using var logger = new LoggerConfiguration().WriteTo.Sink(store).CreateLogger();
        for (var index = 0; index < 60; index++)
        {
            logger.Warning("Visible warning {Index}", index);
        }
        logger.Information("Hidden information");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        foreach (var testContext in new[] { context, revisitedContext })
        {
            testContext.Services.AddSingleton<ILogEventStore>(store);
            testContext.Services.AddSingleton(runtime);
            testContext.Services.AddSingleton(new LogFileService(runtime));
        }
        var component = context.Render<Logs>();

        // Act
        await component.Find("#minimumLogLevel").ChangeAsync("Warning");
        await component.Find("#logPageSize").ChangeAsync("50");
        var writes = context.JSInterop.Invocations.Where(invocation => invocation.Identifier == "localStorage.setItem").ToArray();
        var saved = Assert.IsType<string>(writes.Last().Arguments[1]);
        revisitedContext.JSInterop.Setup<string?>("localStorage.getItem", DisplayPreferencesStorageKey).SetResult(saved);
        var revisited = revisitedContext.Render<Logs>();

        // Assert
        Assert.Equal(2, writes.Length);
        Assert.All(writes, write => Assert.Equal(DisplayPreferencesStorageKey, write.Arguments[0]));
        Assert.Equal("Warning", Assert.IsAssignableFrom<IHtmlSelectElement>(revisited.Find("#minimumLogLevel")).Value);
        Assert.Equal("50", Assert.IsAssignableFrom<IHtmlSelectElement>(revisited.Find("#logPageSize")).Value);
        Assert.Equal(50, revisited.FindAll("tbody > tr").Count);
        Assert.DoesNotContain("Hidden information", revisited.Markup);
        Assert.DoesNotContain(revisitedContext.JSInterop.Invocations, invocation => invocation.Identifier == "localStorage.setItem");
    }

    /// <summary>
    /// Verifies a stale or malformed browser entry leaves both dropdowns at their defaults.
    /// </summary>
    [Theory]
    [InlineData("""{"MinimumLevel":999,"PageSize":1000}""")]
    [InlineData("{invalid")]
    public async Task Render_InvalidDisplayPreferences_UsesDefaults(string saved)
    {
        // Arrange
        await using var context = CreateContext(saved);
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(new InMemoryLogEventStore());
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));

        // Act
        var component = context.Render<Logs>();

        // Assert
        Assert.Equal("Information", Assert.IsAssignableFrom<IHtmlSelectElement>(component.Find("#minimumLogLevel")).Value);
        Assert.Equal("100", Assert.IsAssignableFrom<IHtmlSelectElement>(component.Find("#logPageSize")).Value);
        Assert.False(component.Find("#logPageSize").HasAttribute("disabled"));
    }

    /// <summary>
    /// Verifies a browser disconnect during either storage operation leaves the filters usable.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisplayPreferences_BrowserDisconnect_KeepsFiltersUsable(bool disconnectOnRead)
    {
        // Arrange
        await using var context = new LineupWebBunitContext();
        context.Services.AddScoped<IBrowserDataStore, BrowserDataStore>();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(new InMemoryLogEventStore());
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));
        var read = context.JSInterop.Setup<string?>("localStorage.getItem", DisplayPreferencesStorageKey);
        var write = context.JSInterop.SetupVoid("localStorage.setItem", invocation => Equals(invocation.Arguments[0], DisplayPreferencesStorageKey));
        if (disconnectOnRead)
        {
            read.SetException(new JSDisconnectedException("Browser disconnected during restore."));
            write.SetVoidResult();
        }
        else
        {
            read.SetResult(null);
            write.SetException(new JSDisconnectedException("Browser disconnected during save."));
        }

        // Act
        var component = context.Render<Logs>();
        var minimumLevel = component.Find("#minimumLogLevel");
        var initialLevel = Assert.IsAssignableFrom<IHtmlSelectElement>(minimumLevel).Value;
        var wasEnabled = !minimumLevel.HasAttribute("disabled");
        await minimumLevel.ChangeAsync("Warning");

        // Assert
        Assert.True(wasEnabled);
        Assert.Equal("Information", initialLevel);
        Assert.Equal("Warning", Assert.IsAssignableFrom<IHtmlSelectElement>(component.Find("#minimumLogLevel")).Value);
    }

    /// <summary>
    /// Verifies the capture notice follows active logging settings without hiding history.
    /// </summary>
    [Fact]
    public async Task ChangeMinimumLevel_BelowActiveCapture_ShowsNoticeAndKeepsHistory()
    {
        // Arrange
        await using var context = CreateContext();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        using var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(store).CreateLogger();
        logger.Verbose("Previously captured trace");
        logger.Information("Current information");
        var filter = ApplicationLogFilter.FromConfiguration(new ConfigurationManager());
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(true, LogEventLevel.Debug, 7, 50), [], applicationFilter: filter);
        context.Services.AddSingleton<ILogEventStore>(store);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));

        var component = context.Render<Logs>();

        // Act
        var noticeAtDefaultLevel = component.FindAll("#logCaptureNotice").Count;
        await component.Find("#minimumLogLevel").ChangeAsync("Verbose");
        var noticeAtTraceLevel = component.Find("#logCaptureNotice").TextContent;
        var traceWasVisible = component.Markup.Contains("Previously captured trace", StringComparison.Ordinal);
        runtime.ApplyApplicationFilter(new WebSettings
        {
            OverrideLoggingDefaults = true,
            ApplicationLogLevel = "None",
            LogCategoryOverrides = [new WebLogCategoryLevelSetting { Category = "Lineup.Tests", Level = "Trace" }]
        });
        await component.Find("#refreshLogs").ClickAsync(new());

        // Assert
        Assert.Equal(0, noticeAtDefaultLevel);
        Assert.Contains("do not capture new events at Trace level in any category", noticeAtTraceLevel);
        Assert.True(traceWasVisible);
        Assert.Contains("Current information", component.Markup);
        Assert.Empty(component.FindAll("#logCaptureNotice"));
    }

    /// <summary>
    /// Verifies that recent events render with their redacted structured details.
    /// </summary>
    [Fact]
    public async Task Render_WithCurrentEvents_DisplaysSafeLogDetails()
    {
        // Arrange
        await using var context = CreateContext();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        using var logger = new LoggerConfiguration().WriteTo.Sink(store).CreateLogger();
        logger.ForContext("SourceContext", "Lineup.Tests").ForContext("ApiKey", "hidden").Warning("Viewer event");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(store);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));

        // Act
        var component = context.Render<Logs>();

        // Assert
        Assert.Contains("Viewer event", component.Markup);
        Assert.Contains("Lineup.Tests", component.Markup);
        Assert.Contains("[REDACTED]", component.Markup);
        Assert.DoesNotContain("hidden", component.Markup);
        Assert.Contains("File logging is disabled", component.Markup);
    }

    /// <summary>
    /// Verifies that the viewer presents a clear empty state.
    /// </summary>
    [Fact]
    public async Task Render_WithoutEvents_DisplaysEmptyState()
    {
        // Arrange
        await using var context = CreateContext();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(store);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));

        // Act
        var component = context.Render<Logs>();

        // Assert
        Assert.Equal("No log events match the current filters.", component.Find("#emptyLogs").TextContent);
    }

    /// <summary>
    /// Verifies that clearing the viewer removes all retained in-memory events.
    /// </summary>
    [Fact]
    public async Task Clear_WithCurrentEvents_RemovesInMemoryHistory()
    {
        // Arrange
        await using var context = CreateContext();
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var store = new InMemoryLogEventStore();
        using var logger = new LoggerConfiguration().WriteTo.Sink(store).CreateLogger();
        logger.Information("Clear this event");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), []);
        context.Services.AddSingleton<ILogEventStore>(store);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));
        var component = context.Render<Logs>();

        // Act
        await component.Find("#clearLogs").ClickAsync(new());

        // Assert
        Assert.Equal("No log events match the current filters.", component.Find("#emptyLogs").TextContent);
        Assert.Empty(store.GetEvents(LogEventLevel.Debug, null, null, 500));
    }

    private static BunitContext CreateContext(string? saved = null)
    {
        var context = new BunitContext();
        context.Services.AddScoped<IBrowserDataStore, BrowserDataStore>();
        context.JSInterop.Setup<string?>("localStorage.getItem", DisplayPreferencesStorageKey).SetResult(saved);
        context.JSInterop.SetupVoid("localStorage.setItem", invocation => Equals(invocation.Arguments[0], DisplayPreferencesStorageKey)).SetVoidResult();
        return context;
    }
}
