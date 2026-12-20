using AngleSharp.Html.Dom;
using Bunit;
using Lineup.App.Web.Components.Logging;
using Lineup.App.Web.Components.Pages;
using Lineup.App.Web.Services;
using Lineup.TestSupport;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Serilog;
using Serilog.Events;
using System.Globalization;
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

    /// <summary>Verifies Debug refreshes settle without logging new lookups and still show new Debug events and missing keys.</summary>
    [Fact]
    public async Task AutoRefresh_DebugWithDetails_RendersOnlyWhenVisibleEventsChange()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var store = new InMemoryLogEventStore();
        var localizerCategory = typeof(ResourceManagerStringLocalizer).FullName;
        var configuration = new ConfigurationManager
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning"
        };
        var filter = ApplicationLogFilter.FromConfiguration(configuration);
        using var logger = new LoggerConfiguration().MinimumLevel.Debug().Filter.ByIncludingOnly(filter.IsEnabled).WriteTo.Sink(store).CreateLogger();
        await using var context = CreateContext("""{"MinimumLevel":1}""");
        context.Services.AddSingleton<TimeProvider>(clock);
        context.Services.AddLogging(logging => logging.AddSerilog(logger));
        context.Services.AddSingleton<ILogEventStore>(store);
        var root = Path.Combine(Path.GetTempPath(), $"lineup-logs-page-{Guid.NewGuid():N}");
        var runtime = new LoggingRuntimeState(root, new FileLoggingSettings(false, LogEventLevel.Information, 7, 50), [], applicationFilter: filter);
        context.Services.AddSingleton(runtime);
        context.Services.AddSingleton(new LogFileService(runtime));
        var applicationLogger = logger.ForContext("SourceContext", "Lineup.Tests");
        applicationLogger.Information("Initial event {Index}", 1);
        var component = context.Render<Logs>();
        var interval = TimeSpan.FromSeconds(2);
        await clock.WaitForTimerAsync(interval, Xunit.TestContext.Current.CancellationToken);
        await component.InvokeAsync(() => clock.Advance(interval));
        var settledRenders = component.RenderCount;
        var initialEvents = store.GetEvents(LogEventLevel.Debug, null, null, 500);
        var initialLookups = initialEvents.Where(entry => entry.Category == localizerCategory).ToArray();

        // Act
        await component.InvokeAsync(() => clock.Advance(interval * 3));
        var idleRenders = component.RenderCount;
        var idleEvents = store.GetEvents(LogEventLevel.Debug, null, null, 500);
        applicationLogger.Debug("New viewer event {Index}", 2);
        const string missing = "Logs_RegressionMissingResource";
        var missingResource = context.Services.GetRequiredService<IStringLocalizer<UiStrings>>()[missing];
        await component.InvokeAsync(() => clock.Advance(interval));
        var updatedRenders = component.RenderCount;
        await component.InvokeAsync(() => clock.Advance(interval));

        // Assert
        Assert.Equal("Debug", Assert.IsAssignableFrom<IHtmlSelectElement>(component.Find("#minimumLogLevel")).Value);
        Assert.Single(initialLookups, entry => entry.Message.Contains("Logs_Details", StringComparison.Ordinal));
        Assert.Empty(idleEvents.Except(initialEvents).Select(entry => $"{entry.Category}: {entry.Message}"));
        Assert.Equal(settledRenders, idleRenders);
        Assert.True(updatedRenders > settledRenders);
        Assert.Equal(updatedRenders, component.RenderCount);
        Assert.Contains("New viewer event 2", component.Markup, StringComparison.Ordinal);
        Assert.True(missingResource.ResourceNotFound);
        Assert.Contains(missing, component.Markup, StringComparison.Ordinal);
        Assert.Equal(initialLookups.Length + 1, store.GetEvents(LogEventLevel.Debug, localizerCategory, null, 500).Count);
    }

    /// <summary>Verifies renderer events and their rolling-file writes cannot keep the viewer refreshing itself.</summary>
    [Fact]
    public async Task AutoRefresh_RendererDebugAndFileLogging_SettlesWithoutHidingDiagnostics()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("lineup-logs-renderer-");
        try
        {
            var clock = new ControlledTimeProvider();
            var store = new InMemoryLogEventStore();
            var rendererCategory = typeof(Renderer).FullName!;
            var filter = ApplicationLogFilter.FromConfiguration(new ConfigurationManager());
            filter.ApplySettings(new WebSettings
            {
                OverrideLoggingDefaults = true,
                ApplicationLogLevel = "Debug",
                LogCategoryOverrides = [new() { Category = "Microsoft.AspNetCore", Level = "Warning" }, new() { Category = rendererCategory, Level = "Debug" }]
            });
            var data = new AppDataStore(root.FullName);
            var fileSettings = new FileLoggingSettings(true, LogEventLevel.Debug, 7, 50);
            using var fileSink = new FileLogManager(data.LogDirectoryPath, fileSettings, "{Message:lj}{NewLine}");
            using var logger = new LoggerConfiguration().MinimumLevel.Debug().Filter.ByIncludingOnly(filter.IsEnabled).WriteTo.Sink(store).WriteTo.Sink(fileSink).CreateLogger();
            await using var context = CreateContext("""{"MinimumLevel":1}""");
            context.Services.AddSingleton<TimeProvider>(clock);
            context.Services.AddLogging(logging => logging.AddSerilog(logger));
            context.Services.AddSingleton<ILogEventStore>(store);
            var runtime = new LoggingRuntimeState(data, fileSettings, [], fileSink, filter);
            var files = new LogFileService(runtime);
            context.Services.AddSingleton(runtime);
            context.Services.AddSingleton(files);
            var component = context.Render<Logs>();
            var interval = TimeSpan.FromSeconds(2);
            await clock.WaitForTimerAsync(interval, Xunit.TestContext.Current.CancellationToken);
            await component.InvokeAsync(() => clock.Advance(interval));
            var initialRenders = component.RenderCount;
            var initialFile = Assert.Single(files.GetFiles());
            Assert.Contains(store.GetEvents(LogEventLevel.Debug, rendererCategory, null, 500), entry => entry.Level == LogEventLevel.Debug);
            var renderer = logger.ForContext("SourceContext", rendererCategory);

            // Act
            renderer.Debug("Renderer-only diagnostic");
            await component.InvokeAsync(() => clock.Advance(interval * 3));
            var idleRenders = component.RenderCount;
            var updatedFile = Assert.Single(files.GetFiles());
            var automaticallyShown = component.Markup.Contains("Renderer-only diagnostic", StringComparison.Ordinal);
            await component.Find("#refreshLogs").ClickAsync(new());
            var manuallyShown = component.Markup.Contains("Renderer-only diagnostic", StringComparison.Ordinal);
            renderer.Warning("Renderer warning stays live");
            logger.ForContext("SourceContext", "Lineup.Tests").Debug("Application debug stays live");
            await component.InvokeAsync(() => clock.Advance(interval));
            var updatedRenders = component.RenderCount;
            await component.InvokeAsync(() => clock.Advance(interval * 3));

            // Assert
            Assert.Equal(initialRenders, idleRenders);
            Assert.True(updatedFile.Size > initialFile.Size);
            Assert.False(automaticallyShown);
            Assert.True(manuallyShown);
            Assert.Contains("Renderer warning stays live", component.Markup, StringComparison.Ordinal);
            Assert.Contains("Application debug stays live", component.Markup, StringComparison.Ordinal);
            Assert.Equal(updatedRenders, component.RenderCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Verifies the same component resolves labels again when its UI culture changes.</summary>
    [Fact]
    public async Task RollingFilesPanel_CultureChanges_UsesNewTranslations()
    {
        // Arrange
        await using var context = CreateContext();
        var originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        try
        {
            var component = context.Render<RollingLogFilesPanel>();
            var english = component.Find(".card-body p").TextContent;

            // Act
            await component.InvokeAsync(() =>
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es");
                component.Render();
            });

            // Assert
            Assert.StartsWith("File logging is disabled.", english);
            Assert.StartsWith("El registro de archivos est\u00e1 deshabilitado.", component.Find(".card-body p").TextContent);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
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
