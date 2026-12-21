using Bunit;
using Lineup.App.Web.Components.Pages;
using Lineup.App.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using System.Text.Json;
using Xunit;

namespace Lineup.App.Web.Tests.Components.Pages;

/// <summary>Verifies channel searching, filtering, and sorting.</summary>
public sealed class ChannelsTests
{
    /// <summary>Verifies disabled devices hide their channels without losing identity, grouping, or manual guide bindings.</summary>
    [Fact]
    public async Task PhysicalDeviceEnablement_HidesUnavailableChannelsAndRestoresSavedState()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var (topology, news, movies) = await PrepareGrouping(fixture);
        var token = Xunit.TestContext.Current.CancellationToken;
        var group = Guid.NewGuid();
        await topology.SetIdentityAsync(news, "2.1", "Local News", group, token);
        await topology.SetIdentityAsync(movies, "2.1", null, group, token);
        await fixture.GuideStore.SetBindingAsync(news, fixture.FirstGuideId, token);
        var settings = fixture.Context.Services.GetRequiredService<ILineupSettingsService>();
        var configuration = settings.Settings.Streaming;
        var adapters = fixture.Context.Services.GetRequiredService<IStreamingAdapterRegistry>();
        var routes = new StreamingRouteResolver(settings, Substitute.For<IPhysicalDeviceCatalog>(), Substitute.For<IPhysicalLineupService>(), topology, adapters);
        var guides = new GuideQueryService(topology, fixture.GuideStore, adapters);
        var guideReader = new LineupGuideReader(guides, settings);
        var virtualDevice = configuration.VirtualDevices.Single(device => device.Name == "All devices");
        var guideOutput = new GuideOutputDefinition { Id = GuideOutputId.New(), Name = "Guide", Adapter = virtualDevice.Adapter };

        var backupOnly = fixture.Context.Render<Channels>();
        await backupOnly.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(backupOnly).Count), LineupWebBunitContext.WaitTimeout);
        await backupOnly.Find("#channelDeviceFilter").ChangeAsync(news.PhysicalDeviceId.ToString());
        var alphaOnly = configuration.VirtualDevices.Single(device => device.Name == "Alpha only");
        var now = DateTimeOffset.UtcNow;

        // Act
        EnableOnly(movies.PhysicalDeviceId);

        // Assert
        backupOnly.WaitForAssertion(() => Assert.Equal(["movies"], ProviderKeys(backupOnly)), timeout: LineupWebBunitContext.WaitTimeout);
        Assert.DoesNotContain(backupOnly.FindAll("#channelDeviceFilter option"), option => option.GetAttribute("value") == news.PhysicalDeviceId.ToString());
        var backup = Assert.Single(await routes.GetVirtualLineupAsync(virtualDevice.Id, token));
        Assert.Equal("2.1", backup.Number);
        Assert.Equal(movies, Assert.Single(backup.Sources));
        Assert.Equal("2.1", Assert.Single(await guideReader.GetChannelDirectoryAsync(token)).GuideNumber);
        Assert.Empty(await guideReader.GetVirtualChannelsAsync(settings.Settings.Streaming, alphaOnly.Id, now, now.AddHours(1), token));
        Assert.Equal("2.1", Assert.Single((await guides.BuildOutputSnapshotAsync(settings.Settings.Streaming, guideOutput, cancellationToken: token)).Channels).Number);

        // Act
        EnableOnly(null);

        // Assert
        backupOnly.WaitForAssertion(() =>
        {
            Assert.Contains("No saved tuner lineup", backupOnly.Markup, StringComparison.Ordinal);
            Assert.Empty(ChannelRows(backupOnly));
            Assert.Empty(backupOnly.FindAll("#channelDeviceFilter"));
        }, timeout: LineupWebBunitContext.WaitTimeout);
        Assert.Empty(await routes.GetVirtualLineupAsync(virtualDevice.Id, token));
        Assert.Empty(await guideReader.GetChannelDirectoryAsync(token));
        Assert.Empty((await guides.BuildOutputSnapshotAsync(settings.Settings.Streaming, guideOutput, cancellationToken: token)).Channels);

        // Act
        EnableOnly(news.PhysicalDeviceId);

        // Assert
        backupOnly.WaitForAssertion(() => Assert.Equal(["news", "sports"], ProviderKeys(backupOnly)), timeout: LineupWebBunitContext.WaitTimeout);
        var restoredGuide = (await guideReader.GetChannelDirectoryAsync(token)).Single(channel => channel.GuideNumber == "2.1");
        Assert.Equal("Local News", restoredGuide.GuideName);
        var scopedChannels = await guideReader.GetVirtualChannelsAsync(settings.Settings.Streaming, alphaOnly.Id, now, now.AddHours(1), token);
        Assert.Equal("Local News", scopedChannels.Single(channel => channel.GuideNumber == "2.1").GuideName);
        var channel = (await topology.ReadActiveAsync(token)).Single(identity => identity.Source.Id == news);
        Assert.Equal(group, channel.EquivalenceGroupId);
        var binding = (await fixture.GuideStore.ReadBindingStatesAsync(token)).Single(state => state.SourceChannelId == news);
        Assert.Equal(GuideBindingState.Manual, binding.State);
        Assert.Equal(fixture.FirstGuideId, binding.SelectedGuideChannelId);

        void EnableOnly(PhysicalDeviceId? id)
        {
            settings.Settings.Streaming = configuration with
            {
                PhysicalDevices = configuration.PhysicalDevices.Select(device => device with { Enabled = device.Id == id }).ToArray()
            };
            settings.OnSettingsChanged += Raise.Event<Action>();
        }
    }

    /// <summary>Verifies search and channel filters narrow the displayed physical sources.</summary>
    [Fact]
    public async Task Filters_SearchDeviceStateAndFlags_NarrowRows()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));

        // Act
        component.Find("#channelSearch").Input("sports");

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["sports"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);

        // Act
        await component.Find("#clearChannelFilters").ClickAsync(new());
        await component.Find("#channelDeviceFilter").ChangeAsync(fixture.BetaDeviceId.ToString());

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["movies"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);

        // Act
        await component.Find("#clearChannelFilters").ClickAsync(new());
        await component.Find("#channelStateFilter").ChangeAsync("Disabled");

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["movies"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);

        // Act
        await component.Find("#clearChannelFilters").ClickAsync(new());
        await component.Find("#channelFlagFilter").ChangeAsync("Favorite");

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["sports"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);
    }

    /// <summary>Verifies sortable headers toggle ascending and descending column order.</summary>
    [Fact]
    public async Task Sort_GlobalNumberHeader_TogglesNumericDirection()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
        var globalNumber = component.FindAll("thead button").Single(button => button.TextContent.Contains("Global number", StringComparison.Ordinal));

        // Act
        await globalNumber.ClickAsync(new());

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["news", "movies", "sports"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);
        Assert.Equal("ascending", FindGlobalNumberHeader(component).ParentElement!.GetAttribute("aria-sort"));

        // Act
        await FindGlobalNumberHeader(component).ClickAsync(new());

        // Assert
        component.WaitForAssertion(() => Assert.Equal(["sports", "movies", "news"], ProviderKeys(component)), timeout: LineupWebBunitContext.WaitTimeout);
        Assert.Equal("descending", FindGlobalNumberHeader(component).ParentElement!.GetAttribute("aria-sort"));
    }

    /// <summary>Verifies the sortable header inherits the active light or dark theme.</summary>
    [Fact]
    public async Task Render_SortableHeader_DoesNotForceLightTheme()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();

        // Act
        var component = fixture.Context.Render<Channels>();

        // Assert
        component.WaitForAssertion(() => Assert.DoesNotContain("table-light", component.Find("thead").ClassList), timeout: LineupWebBunitContext.WaitTimeout);
        Assert.All(component.FindAll("thead button"), button => Assert.Contains("text-body", button.ClassList));
    }

    /// <summary>Verifies guide selections use the complete guide-source identity when provider keys collide.</summary>
    [Fact]
    public async Task GuideBinding_DuplicateProviderKeys_SelectsRequestedGuideSource()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var component = fixture.Context.Render<Channels>();
        component.WaitForAssertion(() => Assert.Contains("Multiple eligible guide channels match", component.Markup, StringComparison.Ordinal), timeout: LineupWebBunitContext.WaitTimeout);
        var select = component.Find("tr[data-provider-key='news'] select.guide-binding");
        var firstValue = $"{fixture.FirstGuideId.GuideSourceId.Value:D}|{fixture.FirstGuideId.ProviderKey}";
        var secondValue = $"{fixture.SecondGuideId.GuideSourceId.Value:D}|{fixture.SecondGuideId.ProviderKey}";

        // Act
        await select.ChangeAsync(secondValue);

        // Assert
        component.WaitForAssertion(() => Assert.Contains("Manual override.", component.Markup, StringComparison.Ordinal), timeout: LineupWebBunitContext.WaitTimeout);
        var binding = (await fixture.GuideStore.ReadBindingStatesAsync(Xunit.TestContext.Current.CancellationToken))
            .Single(state => state.SourceChannelId.ProviderKey == "news");
        Assert.NotEqual(firstValue, secondValue);
        Assert.Equal(GuideBindingState.Manual, binding.State);
        Assert.Equal(fixture.SecondGuideId, binding.SelectedGuideChannelId);

        // Act
        await component.Find("tr[data-provider-key='news'] select.guide-binding").ChangeAsync(string.Empty);

        // Assert
        component.WaitForAssertion(() => Assert.Contains("Multiple eligible guide channels match", component.Markup, StringComparison.Ordinal), timeout: LineupWebBunitContext.WaitTimeout);
        var restored = (await fixture.GuideStore.ReadBindingStatesAsync(Xunit.TestContext.Current.CancellationToken))
            .Single(state => state.SourceChannelId.ProviderKey == "news");
        Assert.Equal(GuideBindingState.NeedsGuideSelection, restored.State);
        Assert.Null(restored.SelectedGuideChannelId);
    }

    /// <summary>Verifies channels without an automatic match can still select any eligible guide channel manually.</summary>
    [Fact]
    public async Task GuideBinding_NoAutomaticMatch_AllowsManualSelection()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var component = fixture.Context.Render<Channels>();
        component.WaitForAssertion(() =>
            Assert.Contains("No provider identity or number matched automatically", component.Markup, StringComparison.Ordinal), timeout: LineupWebBunitContext.WaitTimeout);
        var select = component.Find("tr[data-provider-key='sports'] select.guide-binding");
        var selectedValue = $"{fixture.FirstGuideId.GuideSourceId.Value:D}|{fixture.FirstGuideId.ProviderKey}";

        // Act
        await select.ChangeAsync(selectedValue);

        // Assert
        component.WaitForAssertion(() =>
            Assert.Contains("Manual override.", component.Find("tr[data-provider-key='sports']").TextContent, StringComparison.Ordinal), timeout: LineupWebBunitContext.WaitTimeout);
        var binding = (await fixture.GuideStore.ReadBindingStatesAsync(Xunit.TestContext.Current.CancellationToken))
            .Single(state => state.SourceChannelId.ProviderKey == "sports");
        Assert.Equal(GuideBindingState.Manual, binding.State);
        Assert.Equal(fixture.FirstGuideId, binding.SelectedGuideChannelId);
    }

    /// <summary>Verifies a pending guide read cannot publish new channels without their matching edit state.</summary>
    [Fact]
    public async Task Refresh_PendingGuideRead_PreservesCoherentRenderedSnapshot()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
        var topology = fixture.Context.Services.GetRequiredService<StreamingTopologyStore>();
        var channels = await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken);
        var backup = new PhysicalSourceChannel
        {
            Id = new SourceChannelId(fixture.BetaDeviceId, "backup"),
            ProviderNumber = "2.1",
            ProviderName = "News backup"
        };
        await topology.ReconcileAsync(fixture.BetaDeviceId,
            [channels.Single(channel => channel.Source.Id.ProviderKey == "movies").Source, backup], Xunit.TestContext.Current.CancellationToken);
        var guideReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGuideRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.GuideContexts.BeforeCreateAsync = async token =>
        {
            guideReadEntered.TrySetResult();
            await releaseGuideRead.Task.WaitAsync(token);
        };

        // Act
        var observed = Record.ExceptionAsync(async () => await component.Find("button.btn-primary").ClickAsync(new())).AsTask();
        try
        {
            await guideReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);
            await component.InvokeAsync(() => component.Render());

            // Assert
            Assert.Equal(3, ChannelRows(component).Count);
            Assert.DoesNotContain("backup", ProviderKeys(component));
            Assert.False(observed.IsCompleted);
            releaseGuideRead.TrySetResult();
            Assert.Null(await observed.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken));
            await component.WaitForAssertionAsync(() => Assert.Equal(4, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
            Assert.Contains("backup", ProviderKeys(component));
        }
        finally
        {
            releaseGuideRead.TrySetResult();
            await observed.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Verifies explicit same-content confirmation, group additions, and removal preserve guide choices and global identity.</summary>
    [Fact]
    public async Task Grouping_CreateAddRemove_RequiresConfirmationAndPreservesBindings()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var (topology, news, movies) = await PrepareGrouping(fixture);
        await fixture.GuideStore.SetBindingAsync(news, fixture.FirstGuideId, Xunit.TestContext.Current.CancellationToken);
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));

        // Act
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        await component.Find(".group-candidate[data-provider-key='movies'] input").ChangeAsync(true);

        // Assert
        Assert.Empty(component.FindAll(".channel-equivalence-group"));
        Assert.True(component.Find(".save-channel-group").HasAttribute("disabled"));
        Assert.All(await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken), channel => Assert.Null(channel.EquivalenceGroupId));
        var preview = component.Find("[data-output-name='All devices']");
        Assert.Single(preview.QuerySelectorAll(".group-projection")[0].QuerySelectorAll(".group-source-priority li"));
        Assert.Equal(2, preview.QuerySelectorAll(".group-projection")[1].QuerySelectorAll(".group-source-priority li").Length);
        Assert.Contains("First guide", preview.TextContent, StringComparison.Ordinal);

        // Act
        await component.Find(".confirm-channel-content").ChangeAsync(true);
        await component.Find(".save-channel-group").ClickAsync(new());
        var created = await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken);
        var group = created.Single(channel => channel.Source.Id == news).EquivalenceGroupId;
        var backup = new PhysicalSourceChannel
        {
            Id = new SourceChannelId(fixture.BetaDeviceId, "backup"),
            ProviderNumber = "2.1",
            ProviderName = "News backup"
        };
        await topology.ReconcileAsync(fixture.BetaDeviceId, [created.Single(channel => channel.Source.Id == movies).Source, backup], Xunit.TestContext.Current.CancellationToken);
        var sports = created.Single(channel => channel.Source.Id.ProviderKey == "sports").Source.Id;
        await topology.SetIdentityAsync(sports, "2.1", null, Guid.NewGuid(), Xunit.TestContext.Current.CancellationToken);
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        Assert.True(component.Find(".group-candidate[data-provider-key='sports'] input").HasAttribute("disabled"));
        await component.Find(".group-candidate[data-provider-key='backup'] input").ChangeAsync(true);
        await component.Find(".confirm-channel-content").ChangeAsync(true);
        await component.Find(".save-channel-group").ClickAsync(new());
        var added = await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken);
        await component.Find("tr[data-provider-key='movies'] .manage-channel-group").ClickAsync(new());
        await component.Find(".change-group-mode").ClickAsync(new());
        Assert.True(component.Find(".save-channel-group").HasAttribute("disabled"));
        await component.Find(".confirm-channel-content").ChangeAsync(true);
        await component.Find(".save-channel-group").ClickAsync(new());

        // Assert
        Assert.NotNull(group);
        Assert.Equal(group, created.Single(channel => channel.Source.Id == movies).EquivalenceGroupId);
        Assert.Equal(group, added.Single(channel => channel.Source.Id == backup.Id).EquivalenceGroupId);
        var removed = await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken);
        Assert.Null(removed.Single(channel => channel.Source.Id == movies).EquivalenceGroupId);
        Assert.Equal(group, removed.Single(channel => channel.Source.Id == news).EquivalenceGroupId);
        Assert.Equal("2.1", removed.Single(channel => channel.Source.Id == movies).NumberOverride);
        var binding = (await fixture.GuideStore.ReadBindingStatesAsync(Xunit.TestContext.Current.CancellationToken)).Single(binding => binding.SourceChannelId == news);
        Assert.Equal(fixture.FirstGuideId, binding.SelectedGuideChannelId);
        Assert.Empty(component.FindAll(".channel-equivalence-editor"));
    }

    /// <summary>Verifies changed saved topology, guide choices, and configuration invalidate a confirmed preview.</summary>
    [Theory]
    [InlineData("topology")]
    [InlineData("guide")]
    [InlineData("configuration")]
    [InlineData("subscription")]
    public async Task Grouping_StalePreview_RejectsSave(string changed)
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var (topology, news, movies) = await PrepareGrouping(fixture);
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        await component.Find(".group-candidate[data-provider-key='movies'] input").ChangeAsync(true);
        await component.Find(".confirm-channel-content").ChangeAsync(true);
        if (changed == "topology")
        {
            await topology.SetEnabledAsync(movies, false, Xunit.TestContext.Current.CancellationToken);
        }
        else if (changed == "guide")
        {
            await fixture.GuideStore.SetBindingAsync(news, fixture.FirstGuideId, Xunit.TestContext.Current.CancellationToken);
        }
        else if (changed == "configuration")
        {
            var settings = fixture.Context.Services.GetRequiredService<ILineupSettingsService>();
            settings.Settings.Streaming = settings.Settings.Streaming with { KeepWarmPeriodSeconds = 10 };
        }
        else
        {
            var settings = fixture.Context.Services.GetRequiredService<ILineupSettingsService>();
            var selected = settings.Settings.Streaming.VirtualDevices[1].Subscription.SelectedDeviceIds;
            selected.Clear();
            selected.Add(fixture.BetaDeviceId);
        }

        // Act
        await component.Find(".save-channel-group").ClickAsync(new());

        // Assert
        Assert.All(await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken), channel => Assert.Null(channel.EquivalenceGroupId));
        Assert.Single(component.FindAll(".channel-equivalence-editor"));
        Assert.Contains(fixture.Context.Services.GetRequiredService<IStatusNotificationService>().Notifications,
            notification => notification.IsError && notification.Message.Contains("Reopen", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Verifies a failed publication does not masquerade as rollback or lose the committed group.</summary>
    [Fact]
    public async Task Grouping_PublicationFails_RetainsCommittedGroupAndReportsFailure()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        var (topology, news, _) = await PrepareGrouping(fixture);
        var publications = fixture.Context.Services.GetRequiredService<ITopologyGuideService>();
        publications.ApplyChannelChangeAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
            IReadOnlyList<GuideOutputPublicationResult> results =
            [
                new() { OutputId = GuideOutputId.New(), Name = "XMLTV", Succeeded = false, Error = "Output is read-only." }
            ];
            return results;
        });
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        await component.Find(".group-candidate[data-provider-key='movies'] input").ChangeAsync(true);
        await component.Find(".confirm-channel-content").ChangeAsync(true);

        // Act
        await component.Find(".save-channel-group").ClickAsync(new());

        // Assert
        Assert.NotNull((await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken)).Single(channel => channel.Source.Id == news).EquivalenceGroupId);
        Assert.Empty(component.FindAll(".channel-equivalence-editor"));
        Assert.Contains(fixture.Context.Services.GetRequiredService<IStatusNotificationService>().Notifications,
            notification => notification.IsError && notification.Message.Contains("Output is read-only.", StringComparison.Ordinal));
    }

    /// <summary>Verifies subscription, adapter compatibility, and source enablement constrain the actual output preview.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Grouping_OutputPreview_UsesEligibleOrderedSources(bool incompatible, bool disabled)
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        await PrepareGrouping(fixture, !disabled);
        if (incompatible)
        {
            var settings = fixture.Context.Services.GetRequiredService<ILineupSettingsService>();
            var streaming = settings.Settings.Streaming;
            settings.Settings.Streaming = streaming with
            {
                PhysicalDevices = streaming.PhysicalDevices.Select(device => device.Id == fixture.BetaDeviceId
                    ? device with { Adapter = new AdapterConfiguration("unsupported", JsonSerializer.SerializeToElement(new { })) } : device).ToArray()
            };
        }
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));

        // Act
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        await component.Find(".group-candidate[data-provider-key='movies'] input").ChangeAsync(true);

        // Assert
        var all = component.Find("[data-output-name='All devices'] .group-projection:last-child .group-source-priority");
        Assert.Equal(incompatible || disabled ? 1 : 2, all.QuerySelectorAll("li").Length);
        Assert.Contains("Alpha", all.QuerySelector("li")!.TextContent, StringComparison.Ordinal);
        Assert.Single(component.FindAll("[data-output-name='Alpha only'] .group-projection:last-child .group-source-priority li"));
    }

    /// <summary>Verifies publication remains single-flight after the atomic membership commit.</summary>
    [Fact]
    public async Task Grouping_PendingPublication_DisablesDuplicateSaveAndClose()
    {
        // Arrange
        await using var fixture = await ChannelFixture.CreateAsync();
        await PrepareGrouping(fixture);
        var completion = new TaskCompletionSource<IReadOnlyList<GuideOutputPublicationResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publications = fixture.Context.Services.GetRequiredService<ITopologyGuideService>();
        publications.ApplyChannelChangeAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
            return await completion.Task;
        });
        var component = fixture.Context.Render<Channels>();
        await component.WaitForAssertionAsync(() => Assert.Equal(3, ChannelRows(component).Count), TimeSpan.FromSeconds(30));
        await component.Find("tr[data-provider-key='news'] .manage-channel-group").ClickAsync(new());
        await component.Find(".group-candidate[data-provider-key='movies'] input").ChangeAsync(true);
        await component.Find(".confirm-channel-content").ChangeAsync(true);

        // Act
        var saving = component.Find(".save-channel-group").ClickAsync(new());
        component.WaitForAssertion(() =>
        {
            Assert.True(component.Find(".save-channel-group").HasAttribute("disabled"));
            Assert.True(component.Find(".channel-equivalence-editor .btn-close").HasAttribute("disabled"));
        }, timeout: LineupWebBunitContext.WaitTimeout);
        completion.SetResult([]);
        await saving;

        // Assert
        await publications.Received(1).ApplyChannelChangeAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        Assert.Empty(component.FindAll(".channel-equivalence-editor"));
    }

    private static async Task<(StreamingTopologyStore Store, SourceChannelId News, SourceChannelId Movies)> PrepareGrouping(ChannelFixture fixture, bool enabled = true)
    {
        var topology = fixture.Context.Services.GetRequiredService<StreamingTopologyStore>();
        var channels = await topology.ReadActiveAsync(Xunit.TestContext.Current.CancellationToken);
        var news = channels.Single(channel => channel.Source.Id.ProviderKey == "news").Source.Id;
        var movies = channels.Single(channel => channel.Source.Id.ProviderKey == "movies").Source.Id;
        await topology.SetIdentityAsync(movies, "2.1", null, null, Xunit.TestContext.Current.CancellationToken);
        await topology.SetEnabledAsync(movies, enabled, Xunit.TestContext.Current.CancellationToken);
        return (topology, news, movies);
    }

    private static IReadOnlyList<AngleSharp.Dom.IElement> ChannelRows(IRenderedComponent<Channels> component) =>
        component.FindAll("tr.topology-channel");

    private static string[] ProviderKeys(IRenderedComponent<Channels> component) =>
        ChannelRows(component).Select(row => row.GetAttribute("data-provider-key")!).ToArray();

    private static AngleSharp.Dom.IElement FindGlobalNumberHeader(IRenderedComponent<Channels> component) =>
        component.FindAll("thead button").Single(button => button.TextContent.Contains("Global number", StringComparison.Ordinal));

    private sealed class ChannelFixture : IAsyncDisposable
    {
        private readonly string _databasePath;

        private ChannelFixture(
            BunitContext context,
            string databasePath,
            TestDbContextFactory guideContexts,
            PhysicalDeviceId betaDeviceId,
            DeviceGuideStore guideStore,
            GuideChannelId firstGuideId,
            GuideChannelId secondGuideId
        )
        {
            Context = context;
            _databasePath = databasePath;
            GuideContexts = guideContexts;
            BetaDeviceId = betaDeviceId;
            GuideStore = guideStore;
            FirstGuideId = firstGuideId;
            SecondGuideId = secondGuideId;
        }

        /// <summary>Gets the context.</summary>
        public BunitContext Context { get; }

        /// <summary>Gets the guide-store context factory for controlled read ordering.</summary>
        internal TestDbContextFactory GuideContexts { get; }

        /// <summary>Gets the beta device ID.</summary>
        public PhysicalDeviceId BetaDeviceId { get; }

        /// <summary>Gets the guide store.</summary>
        public DeviceGuideStore GuideStore { get; }

        /// <summary>Gets the first guide ID.</summary>
        public GuideChannelId FirstGuideId { get; }

        /// <summary>Gets the second guide ID.</summary>
        public GuideChannelId SecondGuideId { get; }

        /// <summary>Creates the channel fixture asynchronously.</summary>
        /// <returns>The operation's result.</returns>
        public static async Task<ChannelFixture> CreateAsync()
        {
            var databasePath = Path.Combine(Path.GetTempPath(), $"lineup-channels-{Guid.NewGuid():N}.db");
            var options = new DbContextOptionsBuilder<EpgDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
            var contexts = new TestDbContextFactory(options);
            var topology = new StreamingTopologyStore(contexts);
            var guideContexts = new TestDbContextFactory(options);
            var guides = new DeviceGuideStore(guideContexts);
            var alpha = PhysicalDeviceId.New();
            var beta = PhysicalDeviceId.New();
            await topology.ReconcileAsync(
                alpha,
                [
                    Channel(alpha, "sports", "10.1", "Sports", favorite: true, videoCodec: "h264", signalStrength: 80),
                    Channel(alpha, "news", "2.1", "News", hd: true, videoCodec: "mpeg2video", signalStrength: 90)
                ],
                Xunit.TestContext.Current.CancellationToken);
            await topology.ReconcileAsync(
                beta,
                [Channel(beta, "movies", "7.1", "Movies", drm: true, videoCodec: "hevc", signalStrength: 70)],
                Xunit.TestContext.Current.CancellationToken);
            await topology.SetEnabledAsync(new SourceChannelId(beta, "movies"), false, Xunit.TestContext.Current.CancellationToken);
            var firstGuideId = new GuideChannelId(GuideSourceId.New(), "shared");
            var secondGuideId = new GuideChannelId(GuideSourceId.New(), "shared");
            await guides.ImportAsync(GuideImport(firstGuideId, "First guide"), Xunit.TestContext.Current.CancellationToken);
            await guides.ImportAsync(GuideImport(secondGuideId, "Second guide"), Xunit.TestContext.Current.CancellationToken);

            var settings = Substitute.For<ILineupSettingsService>();
            settings.Settings.Returns(new LineupSettings
            {
                IsSetupComplete = true,
                Streaming = new StreamingConfiguration
                {
                    PhysicalDevices =
                    [
                        Physical(alpha, "Alpha"),
                        Physical(beta, "Beta")
                    ],
                    VirtualDevices =
                    [
                        new VirtualDeviceDefinition
                        {
                            Id = VirtualDeviceId.New(), Name = "All devices",
                            Adapter = new AdapterConfiguration("test-output", JsonSerializer.SerializeToElement(new { }))
                        },
                        new VirtualDeviceDefinition
                        {
                            Id = VirtualDeviceId.New(), Name = "Alpha only",
                            Adapter = new AdapterConfiguration("test-output", JsonSerializer.SerializeToElement(new { })),
                            Subscription = new PhysicalDeviceSubscription { Mode = PhysicalDeviceSubscriptionMode.Selected, SelectedDeviceIds = [alpha] }
                        }
                    ],
                    GuideSources =
                    [
                        GuideSource(firstGuideId.GuideSourceId, "First Source", alpha),
                        GuideSource(secondGuideId.GuideSourceId, "Second Source", alpha)
                    ]
                }
            });
            var guideDriver = Substitute.For<IGuideSourceDriver>();
            guideDriver.Kind.Returns("test-guide");
            guideDriver.SupportsPhysicalAdapter("test").Returns(true);
            var outputDriver = Substitute.For<IVirtualTunerDriver>();
            outputDriver.Kind.Returns("test-output");
            outputDriver.SupportsPhysicalAdapter("test").Returns(true);
            var adapters = new StreamingAdapterRegistry([], [outputDriver], [guideDriver]);
            var timeZone = Substitute.For<ITimeZoneService>();
            timeZone.ConvertFromUtc(Arg.Any<DateTime>()).Returns(call => call.Arg<DateTime>());
            var refresh = Substitute.For<IPhysicalLineupService>();
            refresh.RefreshAsync(Arg.Any<StreamingConfiguration>(), Arg.Any<CancellationToken>()).Returns([]);
            var context = new BunitContext();
            context.Services.AddSingleton(topology);
            context.Services.AddSingleton(guides);
            context.Services.AddSingleton<IStreamingAdapterRegistry>(adapters);
            context.Services.AddSingleton(refresh);
            var topologyGuides = Substitute.For<ITopologyGuideService>();
            topologyGuides.ApplyChannelChangeAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
                IReadOnlyList<GuideOutputPublicationResult> results = [];
                return results;
            });
            context.Services.AddSingleton(topologyGuides);
            context.Services.AddSingleton(settings);
            context.Services.AddSingleton<IXmltvPublicationStore, XmltvPublicationStore>();
            context.Services.AddSingleton(timeZone);
            return new ChannelFixture(context, databasePath, guideContexts, beta, guides, firstGuideId, secondGuideId);
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            File.Delete(_databasePath);
        }

        private static PhysicalSourceChannel Channel(
            PhysicalDeviceId deviceId,
            string providerKey,
            string number,
            string name,
            bool favorite = false,
            bool drm = false,
            bool hd = false,
            string? videoCodec = null,
            int? signalStrength = null
        )
        {
            var metadata = new Dictionary<string, string>();
            if (favorite)
            {
                metadata["favorite"] = bool.TrueString;
            }
            if (drm)
            {
                metadata["drm"] = bool.TrueString;
            }
            if (hd)
            {
                metadata["hd"] = bool.TrueString;
            }
            if (videoCodec is not null)
            {
                metadata["videoCodec"] = videoCodec;
            }
            if (signalStrength.HasValue)
            {
                metadata["signalStrength"] = signalStrength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return new PhysicalSourceChannel
            {
                Id = new SourceChannelId(deviceId, providerKey),
                ProviderNumber = number,
                ProviderName = name,
                Metadata = metadata
            };
        }

        private static PhysicalDeviceDefinition Physical(PhysicalDeviceId id, string name) =>
            new()
            {
                Id = id,
                Name = name,
                Order = name == "Alpha" ? 0 : 1,
                Adapter = new AdapterConfiguration("test", JsonSerializer.SerializeToElement(new { }))
            };

        private static GuideSourceDefinition GuideSource(GuideSourceId id, string name, PhysicalDeviceId physicalDeviceId) =>
            new()
            {
                Id = id,
                Name = name,
                Adapter = new AdapterConfiguration("test-guide", JsonSerializer.SerializeToElement(new { })),
                Subscription = new PhysicalDeviceSubscription
                {
                    Mode = PhysicalDeviceSubscriptionMode.Selected,
                    SelectedDeviceIds = [physicalDeviceId]
                }
            };

        private static GuideImport GuideImport(GuideChannelId channelId, string name)
        {
            var start = DateTimeOffset.Parse("2026-10-02T12:00:00Z");
            return new GuideImport
            {
                SourceId = channelId.GuideSourceId,
                Channels = [new GuideChannel { Id = channelId, Number = "2.1", Name = name }],
                Programs = [],
                CoverageStartUtc = start,
                CoverageEndUtc = start.AddDays(1)
            };
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<EpgDbContext> options) : IDbContextFactory<EpgDbContext>
    {
        /// <summary>Gets or sets the asynchronous context-creation barrier.</summary>
        internal Func<CancellationToken, Task>? BeforeCreateAsync { get; set; }

        /// <summary>Creates db context.</summary>
        /// <returns>The operation's result.</returns>
        public EpgDbContext CreateDbContext() => new(options);

        /// <summary>Creates db context asynchronously.</summary>
        /// <param name="cancellationToken">Token used to cancel the operation.</param>
        /// <returns>The operation's result.</returns>
        public async Task<EpgDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (BeforeCreateAsync is { } beforeCreate)
            {
                await beforeCreate(cancellationToken);
            }
            return CreateDbContext();
        }
    }
}
