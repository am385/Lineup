using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Lineup.Core.Common.Configuration;
using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using TestDirectory = Lineup.Plugin.UniFiProtect.Tests.ProtectTests.TestDirectory;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Verifies read-only Live View discovery, geometry, stable numbering and explicitly authorized stream creation.</summary>
public sealed class LiveViewTests
{
    private static readonly UniFiProtectConfiguration _configuration = new() { BaseUrl = "https://protect.test", ApiKey = "test-key" };

    /// <summary>Verifies the enabled feature requires a valid, distinct major, while disabled settings preserve their retained value.</summary>
    [Theory]
    [InlineData(true, null, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1000, false)]
    [InlineData(true, 1000000, false)]
    [InlineData(true, 999999, true)]
    [InlineData(false, null, true)]
    [InlineData(false, 1000, true)]
    public void Configuration_LiveViewMajor_IsRequiredOnlyWhenEnabled(bool enabled, int? major, bool valid)
    {
        // Arrange
        var configuration = _configuration with { EnableLiveViews = enabled, LiveViewMajorChannelNumber = major };

        // Act
        var errors = configuration.Validate();

        // Assert
        Assert.Equal(valid, errors.Count == 0);
    }

    /// <summary>Verifies all declared presets partition the output exactly, without overlapping or dropping a slot.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    public void Layout_PartitionsWholeCanvas(int layout)
    {
        // Arrange
        const double tolerance = 0.000001;

        // Act
        var tiles = ProtectGridLayouts.Get(layout);

        // Assert
        Assert.Equal(layout, tiles.Count);
        Assert.InRange(Math.Abs(tiles.Sum(tile => tile.Width * tile.Height) - 1), 0, tolerance);
        foreach (var tile in tiles)
        {
            Assert.InRange(tile.X, 0, 1 - tolerance);
            Assert.InRange(tile.Y, 0, 1 - tolerance);
            Assert.InRange(tile.Width, tolerance, 1);
            Assert.InRange(tile.Height, tolerance, 1);
            Assert.True(tile.X + tile.Width <= 1 + tolerance && tile.Y + tile.Height <= 1 + tolerance);
            foreach (var other in tiles.Where(other => !ReferenceEquals(tile, other)))
            {
                var width = Math.Min(tile.X + tile.Width, other.X + other.Width) - Math.Max(tile.X, other.X);
                var height = Math.Min(tile.Y + tile.Height, other.Y + other.Height) - Math.Max(tile.Y, other.Y);
                Assert.True(width < tolerance || height < tolerance, $"Layout {layout} overlaps two slots.");
            }
        }
    }

    /// <summary>Verifies layout seven has three large tiles and four small tiles, not a uniform grid.</summary>
    [Fact]
    public void LayoutSeven_PreservesLargeAndSmallQuadrants()
    {
        // Arrange
        var expected = new[] { (0d, 0d, .5, .5), (.5, 0d, .5, .5), (0d, .5, .5, .5),
            (.5, .5, .25, .25), (.75, .5, .25, .25), (.5, .75, .25, .25), (.75, .75, .25, .25) };

        // Act
        var actual = ProtectGridLayouts.Get(7);

        // Assert
        Assert.Equal(expected, actual.Select(tile => (tile.X, tile.Y, tile.Width, tile.Height)));
    }

    /// <summary>Verifies the feature gate controls inventory calls and discovery never enables or opens media.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_IsReadOnly_AndUsesSeparateMajors(bool enabled)
    {
        // Arrange
        using var directory = new TestDirectory();
        var liveViewCalls = 0;
        using var client = new UniFiProtectClient(_configuration, new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(request.RequestUri!.AbsolutePath.EndsWith("/liveviews", StringComparison.Ordinal)
                ? ReadViews() : """[{"id":"a","name":"Front","state":"CONNECTED"}]""");
        }));
        using var device = new UniFiProtectDevice(PhysicalDeviceId.New(), "Test", _configuration with
        {
            EnableLiveViews = enabled,
            LiveViewMajorChannelNumber = 2000
        }, "7.4.112", client, new ProtectChannelNumbers(directory.Path), new RtspStreamAcquisition(new RejectMedia()));
        string ReadViews()
        {
            liveViewCalls++;
            return $"[{View("view", "Wall", ["a"])}]";
        }

        // Act
        var channels = await device.RefreshLineupAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(enabled ? 1 : 0, liveViewCalls);
        Assert.Equal("1000.1", Assert.Single(channels, channel => channel.Id.ProviderKey == "a").ProviderNumber);
        if (enabled)
        {
            var wall = Assert.Single(channels, channel => channel.Id.ProviderKey == "liveview:view");
            Assert.Equal("2000.1", wall.ProviderNumber);
            Assert.Equal("Wall", wall.ProviderName);
        }
        Assert.Equal(enabled ? 2 : 1, channels.Count);
    }

    /// <summary>Verifies separate allocation pools retain removed members and never renumber cameras when views are enabled.</summary>
    [Fact]
    public async Task Numbers_IndependentPools_PreserveReservationsAcrossReloads()
    {
        // Arrange
        using var directory = new TestDirectory();
        var id = PhysicalDeviceId.New();
        var numbers = new ProtectChannelNumbers(directory.Path);
        var camera = await numbers.AssignAsync(id, ["camera"], 1000, TestContext.Current.CancellationToken);
        var first = await numbers.AssignAsync(id, ["z", "a"], 2000, TestContext.Current.CancellationToken, liveViews: true);

        // Act
        var added = await new ProtectChannelNumbers(directory.Path).AssignAsync(id, ["new", "z"], 3000, TestContext.Current.CancellationToken, liveViews: true);
        var restored = await numbers.AssignAsync(id, ["a", "new"], 4000, TestContext.Current.CancellationToken, liveViews: true);
        var unchanged = await numbers.AssignAsync(id, ["camera"], 1000, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("2000.1", first["a"]);
        Assert.Equal("3000.3", added["new"]);
        Assert.Equal("4000.1", restored["a"]);
        Assert.Equal(camera["camera"], unchanged["camera"]);
    }

    /// <summary>Verifies names and availability do not change media identity, while layout membership changes do.</summary>
    [Fact]
    public void Composition_IdentityUsesMembership_NotNamesOrAvailability()
    {
        // Arrange
        var id = PhysicalDeviceId.New();
        var original = Parse(View("view", "Wall", ["a"], ["a"], []));
        var renamed = Parse(View("view", "Renamed", ["a"], ["a"], []));
        var edited = Parse(View("view", "Renamed", ["b"], ["a"], []));

        // Act
        var first = original.Compose(id, [new("a", "Front", "CONNECTED")]);
        var same = renamed.Compose(id, [new("a", "Renamed camera", "DISCONNECTED")]);
        var changed = edited.Compose(id, [new("a", "Front", "CONNECTED")]);

        // Assert
        Assert.Equal(first.Revision, same.Revision);
        Assert.NotEqual(first.Revision, changed.Revision);
        Assert.Single(first.Inputs);
        Assert.True(first.Inputs[0].Available);
        Assert.False(same.Inputs[0].Available);
        Assert.Null(first.Tiles[2].SourceKey);
    }

    /// <summary>Verifies multi-camera cycling is rejected rather than silently selecting or flattening cameras.</summary>
    [Fact]
    public void Composition_RotatingSlot_IsExplicitlyUnsupported()
    {
        // Arrange
        var view = Parse(View("view", "Wall", ["a", "b"]));

        // Act
        var exception = Record.Exception(() => view.Compose(PhysicalDeviceId.New(), []));

        // Assert
        Assert.IsType<NotSupportedException>(exception);
        Assert.Contains("rotating", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Verifies selected views are reauthorized and refreshed before a new composition is planned.</summary>
    [Fact]
    public async Task Resolve_RefreshesSelectedView_AndRejectsUnsupportedDefinition()
    {
        // Arrange
        using var directory = new TestDirectory();
        var definition = View("view", "Wall", ["a"]);
        var selectedReads = 0;
        using var client = new UniFiProtectClient(_configuration, new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/liveviews/view", StringComparison.Ordinal))
            {
                selectedReads++;
                return Json(definition);
            }
            return Json("""[{"id":"a","name":"Front","state":"CONNECTED"}]""");
        }));
        var id = PhysicalDeviceId.New();
        using var device = new UniFiProtectDevice(id, "Test", _configuration with { EnableLiveViews = true, LiveViewMajorChannelNumber = 2000 },
            "7.4.112", client, new ProtectChannelNumbers(directory.Path), new RtspStreamAcquisition(new RejectMedia()));
        var request = new PhysicalStreamRequest { ChannelId = new(id, "liveview:view") };

        // Act
        var original = await device.ResolveCompositionAsync(request, TestContext.Current.CancellationToken);
        definition = View("view", "Changed", ["a", "b"]);
        var failure = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(() => device.ResolveCompositionAsync(request, TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(original);
        Assert.Equal(2, selectedReads);
        Assert.Equal("protect_liveview_configuration", failure.Code);
        Assert.False(failure.Retryable);
    }

    /// <summary>Verifies opt-in creation sends exactly the requested quality and uses the returned tokenized URL.</summary>
    [Fact]
    public async Task MissingStream_ExplicitOptIn_CreatesOnceAndUsesResponse()
    {
        // Arrange
        var created = false;
        var posts = 0;
        using var client = new UniFiProtectClient(_configuration with { CreateRtspsStreamsIfMissing = true }, new Handler(request =>
        {
            Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("X-API-KEY")));
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                using var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Equal(["high"], payload.RootElement.GetProperty("qualities").EnumerateArray().Select(value => value.GetString()));
                created = true;
                return Json("""{"high":"rtsps://protect.test:7441/created-token?enableSrtp"}""");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(created ? """{"high":"rtsps://protect.test:7441/created-token?enableSrtp"}""" : """{"high":null}""");
        }));

        // Act
        var streams = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.GetStreamAsync("camera", TestContext.Current.CancellationToken)));

        // Assert
        Assert.Equal(1, posts);
        Assert.All(streams, stream => Assert.Equal("rtsps://protect.test:7441/created-token?enableSrtp", stream.AbsoluteUri));
    }

    /// <summary>Verifies failed or invalid GET responses never authorize a mutation, even when automatic creation is enabled.</summary>
    [Theory]
    [InlineData(401, "{}")]
    [InlineData(500, "{}")]
    [InlineData(200, "not-json")]
    [InlineData(200, "[]")]
    [InlineData(200, "{}")]
    [InlineData(200, """{"high":42}""")]
    [InlineData(200, """{"high":null,"low":42}""")]
    [InlineData(200, """{"high":"rtsp://protect.test/private"}""")]
    public async Task Stream_ReadFailure_NeverFallsBackToCreation(int status, string body)
    {
        // Arrange
        var posts = 0;
        using var client = new UniFiProtectClient(_configuration with { CreateRtspsStreamsIfMissing = true }, new Handler(request =>
        {
            posts += request.Method == HttpMethod.Post ? 1 : 0;
            return new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));

        // Act
        var exception = await Record.ExceptionAsync(() => client.GetStreamAsync("camera", TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(exception);
        Assert.Equal(0, posts);
        Assert.DoesNotContain("private", exception.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Verifies reads honor a shared server cooldown and never release queued requests as a concurrent burst.</summary>
    [Theory]
    [InlineData("seconds", 2)]
    [InlineData("date", 2)]
    [InlineData("missing", 1)]
    public async Task Api_RateLimit_SharesCooldownAndRetriesReadOnce(string header, int seconds)
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var calls = new List<DateTimeOffset>();
        var initial = clock.GetUtcNow();
        using var client = new UniFiProtectClient(_configuration, new Handler(request =>
        {
            calls.Add(clock.GetUtcNow());
            if (calls.Count == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (header != "missing")
                {
                    response.Headers.RetryAfter = header == "date"
                        ? new(initial + TimeSpan.FromSeconds(seconds)) : new(TimeSpan.FromSeconds(seconds));
                }
                return response;
            }
            return Json(request.RequestUri!.AbsolutePath.EndsWith("nvrs", StringComparison.Ordinal)
                ? """{"name":"Console"}""" : """{"applicationVersion":"7.4.112"}""");
        }), clock);
        var version = client.GetVersionAsync(TestContext.Current.CancellationToken);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);
        var name = client.GetConsoleNameAsync(TestContext.Current.CancellationToken);

        // Act
        Assert.False(version.IsCompleted);
        Assert.False(name.IsCompleted);
        Assert.Single(calls);
        clock.Advance(TimeSpan.FromSeconds(seconds));
        await Task.WhenAll(new Task[] { version, name });

        // Assert
        Assert.Equal("7.4.112", await version);
        Assert.Equal("Console", await name);
        Assert.Equal(3, calls.Count);
        Assert.All(calls.Skip(1), sent => Assert.True(sent >= initial + TimeSpan.FromSeconds(seconds)));
    }

    /// <summary>Verifies repeated throttling remains a bounded, explicit failure and never creates streams.</summary>
    [Fact]
    public async Task Api_RepeatedRateLimit_StopsAfterOneReadRetry()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var requests = 0;
        using var client = new UniFiProtectClient(_configuration with { CreateRtspsStreamsIfMissing = true }, new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            requests++;
            return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("test-key and private-token") };
        }), clock);
        var pending = client.GetStreamAsync("camera", TestContext.Current.CancellationToken);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => pending);

        // Assert
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Contains("rate limited", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, requests);
    }

    /// <summary>Verifies throttled creation is never replayed, since mutations require a fresh authorized lookup.</summary>
    [Fact]
    public async Task Api_RateLimitedCreation_IsNotRetried()
    {
        // Arrange
        var posts = 0;
        using var client = new UniFiProtectClient(_configuration with { CreateRtspsStreamsIfMissing = true }, new Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                return new(HttpStatusCode.TooManyRequests);
            }
            return Json("""{"high":null}""");
        }));

        // Act
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStreamAsync("camera", TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(1, posts);
    }

    /// <summary>Verifies a server cooldown cannot bypass cancellation or the bounded API admission deadline.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Api_LongCooldown_IsBoundedAndCancelable(bool cancelCaller)
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        var requests = 0;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var client = new UniFiProtectClient(_configuration, new Handler(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromHours(1));
            return response;
        }), clock);
        var pending = client.GetVersionAsync(cancellation.Token);
        await clock.WaitForTimerAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken);

        // Act
        if (cancelCaller)
        {
            cancellation.Cancel();
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(15));
        }
        var error = await Record.ExceptionAsync(() => pending);

        // Assert
        if (cancelCaller)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        else
        {
            Assert.IsType<TimeoutException>(error);
        }
        Assert.Equal(1, requests);
    }

    /// <summary>Verifies canceling an admission waiter neither sends its request nor interrupts the request already using the API.</summary>
    [Fact]
    public async Task Api_CanceledWaiter_DoesNotSendOrCancelOwner()
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var client = new UniFiProtectClient(_configuration, new AsyncHandler(async (_, token) =>
        {
            Interlocked.Increment(ref requests);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Json("""{"applicationVersion":"7.4.112"}""");
        }));
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var owner = client.GetVersionAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var waiter = client.GetConsoleNameAsync(canceled.Token);
        try
        {
            // Act
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            release.TrySetResult();

            // Assert
            Assert.Equal("7.4.112", await owner);
            Assert.Equal(1, requests);
        }
        finally
        {
            release.TrySetResult();
            await owner;
        }
    }

    /// <summary>Verifies an unusable wall retains API/configuration failures instead of inventing a missing camera signal.</summary>
    [Theory]
    [InlineData(PhysicalStreamFailureCategory.Unavailable, "protect_rate_limited", true)]
    [InlineData(PhysicalStreamFailureCategory.InvalidInput, "protect_authorization_failed", false)]
    [InlineData(PhysicalStreamFailureCategory.NoSignal, "source_no_signal", true)]
    public async Task Composition_AllInputsFail_PreservesStructuredCause(PhysicalStreamFailureCategory category, string code, bool retryable)
    {
        // Arrange
        var id = PhysicalDeviceId.New();
        var plan = Parse(View("view", "Wall", ["offline"], ["camera"])).Compose(id, [new("camera", "Camera", "CONNECTED")]);
        var compositor = new VideoGridCompositor(new RejectMedia(), NullLogger.Instance);
        ValueTask<IPhysicalStreamLease> Acquire(PhysicalStreamRequest request, CancellationToken token) =>
            throw (request.ChannelId.ProviderKey == "offline"
                ? new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.NoSignal, "source_no_signal", "Camera is offline.", true, id, request.ChannelId)
                : new PhysicalStreamAcquisitionException(category, code, "Safe input failure.", retryable, id, request.ChannelId));

        // Act
        var error = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(async () =>
            await compositor.OpenAsync(plan, Acquire, new(), (_, _) => { }, TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal(category, error.Category);
        Assert.Equal(code, error.Code);
        Assert.Equal(retryable, error.Retryable);
        Assert.Equal(plan.ChannelId, error.ChannelId);
    }

    /// <summary>Verifies one decoded camera starts a seven-input wall without waiting for stalled cameras, including after an earlier source failure.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    public async Task Composition_FirstDecodedCamera_StartsWhileOtherInputsArePending(int healthyIndex, bool offlineFirst)
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var clock = new ControlledTimeProvider();
        var id = PhysicalDeviceId.New();
        var inputs = Enumerable.Range(0, 7).Select(index => new PhysicalCompositionInput(
            new PhysicalStreamRequest { ChannelId = new(id, $"camera-{index}") }, true)).ToArray();
        var plan = new PhysicalStreamComposition
        {
            ChannelId = new(id, "liveview:wall"),
            Revision = "first-frame",
            Inputs = inputs,
            Tiles = inputs.Select((input, index) => new PhysicalCompositionTile(input.Request.ChannelId.ProviderKey, index * 2d / 1920, 0, 2d / 1920, 2d / 1080)).ToArray()
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHealthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var canceled = 0;
        var source = new Pipe();
        var factory = new GridMedia();
        var pending = new VideoGridCompositor(factory, NullLogger.Instance, clock).OpenAsync(plan, AcquireAsync, new(), (_, _) => { }, lifetime.Token).AsTask();
        var observed = Record.ExceptionAsync(async () => { await using var grid = await pending; }).AsTask();
        try
        {
            await entered.Task.WaitAsync(lifetime.Token);

            // Assert
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, factory.Count);

            // Act
            releaseHealthy.TrySetResult();
            await pending.WaitAsync(lifetime.Token);
            var failure = await observed.WaitAsync(lifetime.Token);

            // Assert
            Assert.Null(failure);
            Assert.False(blocked.Task.IsCompleted);
            Assert.Equal(2, factory.Count);
            Assert.Equal(offlineFirst ? 5 : 6, canceled);
        }
        finally
        {
            await lifetime.CancelAsync();
            releaseHealthy.TrySetResult();
            await observed;
            await source.Writer.CompleteAsync();
            await factory.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == inputs.Length)
            {
                entered.TrySetResult();
            }
            if (offlineFirst && request.ChannelId == inputs[0].Request.ChannelId)
            {
                throw new PhysicalStreamAcquisitionException(PhysicalStreamFailureCategory.NoSignal, "source_no_signal", "Camera is offline.", true, id, request.ChannelId);
            }
            if (request.ChannelId == inputs[healthyIndex].Request.ChannelId)
            {
                await releaseHealthy.Task.WaitAsync(token);
                return new GridInput(source.Reader.AsStream());
            }
            try
            {
                await blocked.Task.WaitAsync(token);
                throw new InvalidOperationException("The stalled camera must remain pending until the wall is disposed.");
            }
            finally
            {
                Interlocked.Increment(ref canceled);
            }
        }
    }

    /// <summary>Verifies an entirely pending wall never publishes an empty stream and cancellation releases every input attempt.</summary>
    [Fact]
    public async Task Composition_NoDecodedCamera_WaitsAndCancelsAllInputs()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var id = PhysicalDeviceId.New();
        var plan = Parse(View("view", "Wall", ["first"], ["second"])).Compose(id, [new("first", "First", "CONNECTED"), new("second", "Second", "CONNECTED")]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var canceled = 0;
        var pending = new VideoGridCompositor(new RejectMedia(), NullLogger.Instance, new ControlledTimeProvider())
            .OpenAsync(plan, AcquireAsync, new(), (_, _) => { }, lifetime.Token).AsTask();
        var observed = Record.ExceptionAsync(async () => { await using var grid = await pending; }).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);

            // Act
            await lifetime.CancelAsync();
            var failure = await observed;

            // Assert
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(2, canceled);
        }
        finally
        {
            await lifetime.CancelAsync();
            await observed;
        }

        async ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                entered.TrySetResult();
            }
            try
            {
                await blocked.Task.WaitAsync(token);
                throw new InvalidOperationException("No synthetic camera was released.");
            }
            finally
            {
                Interlocked.Increment(ref canceled);
            }
        }
    }

    /// <summary>Verifies a hardware failure after raw input consumption preserves complete canvas frames and camera ownership during software fallback.</summary>
    [Fact]
    public async Task Composition_SoftwareFallbackAfterPartialFrame_PreservesColorsAndTilePlacement()
    {
        // Arrange
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var clock = new ControlledTimeProvider();
        var cadence = TimeSpan.FromSeconds(1d / 15);
        var id = PhysicalDeviceId.New();
        var request = new PhysicalStreamRequest { ChannelId = new(id, "camera") };
        var plan = new PhysicalStreamComposition
        {
            ChannelId = new(id, "liveview:wall"),
            Revision = "frame-aligned-fallback",
            Inputs = [new(request, true)],
            Tiles = [new("camera", 0, 0, 2d / 1920, 2d / 1080)]
        };
        byte[] pixels = [255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 0];
        var expected = new byte[1920 * 1080 * 3];
        pixels.AsSpan(0, 6).CopyTo(expected);
        pixels.AsSpan(6, 6).CopyTo(expected.AsSpan(1920 * 3));
        var factory = new RawGridMedia(pixels);
        var source = new Pipe();
        var acquisitions = 0;
        var encoder = OperatingSystem.IsMacOS() ? HardwareVideoEncoder.VideoToolbox : HardwareVideoEncoder.Nvenc;
        var hardware = new HardwareEncodingSettings { Encoder = encoder, AllowSoftwareFallback = true };
        var pending = new VideoGridCompositor(factory, NullLogger.Instance, clock).OpenAsync(plan, AcquireAsync, hardware, (_, _) => { }, lifetime.Token).AsTask();
        IMediaStreamLease? grid = null;
        try
        {
            await factory.HardwareStarted.Task.WaitAsync(lifetime.Token);

            // Act
            clock.Advance(cadence);
            grid = await pending.WaitAsync(lifetime.Token);
            for (var index = 0; index < 2; index++)
            {
                clock.Advance(cadence);
                var actual = new byte[expected.Length];
                await grid.Stream.ReadExactlyAsync(actual, lifetime.Token);

                // Assert
                Assert.Equal(expected, actual);
            }
            Assert.Equal(new VideoEncodingSnapshot("libx264", encoder, true), grid.VideoEncoding);
            Assert.Equal(1, acquisitions);
        }
        finally
        {
            await lifetime.CancelAsync();
            if (grid is not null)
            {
                await grid.DisposeAsync();
            }
            else
            {
                await Record.ExceptionAsync(async () => { await using var abandoned = await pending; });
            }
            await source.Writer.CompleteAsync();
            await factory.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        ValueTask<IPhysicalStreamLease> AcquireAsync(PhysicalStreamRequest input, CancellationToken token)
        {
            Interlocked.Increment(ref acquisitions);
            return ValueTask.FromResult<IPhysicalStreamLease>(new GridInput(source.Reader.AsStream()));
        }
    }

    /// <summary>Verifies an exhausted console throttle is reported against the requested Live View, not as camera no-signal.</summary>
    [Fact]
    public async Task Resolve_RateLimited_IsExplicitlyUnavailable()
    {
        // Arrange
        var clock = new ControlledTimeProvider();
        using var directory = new TestDirectory();
        using var client = new UniFiProtectClient(_configuration, new Handler(_ => new(HttpStatusCode.TooManyRequests)), clock);
        var id = PhysicalDeviceId.New();
        using var device = new UniFiProtectDevice(id, "Test", _configuration with { EnableLiveViews = true, LiveViewMajorChannelNumber = 2000 },
            "7.4.112", client, new ProtectChannelNumbers(directory.Path), new RtspStreamAcquisition(new RejectMedia()));
        var request = new PhysicalStreamRequest { ChannelId = new(id, "liveview:view") };
        var pending = device.ResolveCompositionAsync(request, TestContext.Current.CancellationToken);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<PhysicalStreamAcquisitionException>(() => pending);

        // Assert
        Assert.Equal(PhysicalStreamFailureCategory.Unavailable, error.Category);
        Assert.Equal("protect_rate_limited", error.Code);
        Assert.True(error.Retryable);
        Assert.Equal(request.ChannelId, error.ChannelId);
    }

    /// <summary>Verifies Protect alone identifies retainable cameras and keeps policy queries local, excluding views, unknown sources and foreign devices.</summary>
    [Fact]
    public async Task Device_RetentionPolicy_OptsInOnlyKnownCameraSources()
    {
        // Arrange
        using var directory = new TestDirectory();
        var requests = 0;
        using var client = new UniFiProtectClient(_configuration, new Handler(request =>
        {
            requests++;
            return Json(request.RequestUri!.AbsolutePath.EndsWith("cameras", StringComparison.Ordinal)
                ? """[{"id":"camera","name":"Camera","state":"CONNECTED"},{"id":"offline","name":"Offline","state":"DISCONNECTED"}]"""
                : "[" + View("view", "Wall", ["camera"]) + "]");
        }));
        var id = PhysicalDeviceId.New();
        using var device = new UniFiProtectDevice(id, "Test", _configuration with { EnableLiveViews = true, LiveViewMajorChannelNumber = 2000 },
            "7.4.112", client, new ProtectChannelNumbers(directory.Path), new RtspStreamAcquisition(new RejectMedia()));
        await device.RefreshLineupAsync(TestContext.Current.CancellationToken);

        // Act
        var policy = Assert.IsAssignableFrom<IPhysicalStreamRetentionCapability>(device);
        var connected = policy.CanRetainSource(new(id, "camera"));
        var disconnected = policy.CanRetainSource(new(id, "offline"));
        var composed = policy.CanRetainSource(new(id, "liveview:view"));
        var unknown = policy.CanRetainSource(new(id, "unknown"));
        var foreign = policy.CanRetainSource(new(PhysicalDeviceId.New(), "camera"));

        // Assert
        Assert.True(connected);
        Assert.True(disconnected);
        Assert.False(composed);
        Assert.False(unknown);
        Assert.False(foreign);
        Assert.Equal(2, requests);
    }

    private static ProtectLiveView Parse(string json) => ProtectLiveView.Parse(JsonSerializer.Deserialize<JsonElement>(json));

    private static string View(string id, string name, params string[][] cameras) =>
        JsonSerializer.Serialize(new { id, name, layout = cameras.Length, slots = cameras.Select(members => new { cameras = members, cycleMode = "time", cycleInterval = 0 }) });

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

    private sealed class RejectMedia : IMediaProcessFactory
    {
        /// <inheritdoc />
        public System.Diagnostics.Process Start(MediaProcessRequest request) => throw new InvalidOperationException("Discovery must not start media.");
    }

    private sealed class GridInput(Stream stream) : IPhysicalStreamLease
    {
        /// <inheritdoc />
        public Stream Stream => stream;
        /// <inheritdoc />
        public string? ContentType => null;
        /// <inheritdoc />
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }

    private sealed class GridMedia : IMediaProcessFactory
    {
        private readonly ConcurrentBag<RtspStreamAcquisitionTests.CameraProcessFactory> _processes = [];

        /// <summary>Gets the number of decoder and encoder processes transferred to the compositor.</summary>
        public int Count => _processes.Count;

        /// <inheritdoc />
        public System.Diagnostics.Process Start(MediaProcessRequest request)
        {
            var factory = new RtspStreamAcquisitionTests.CameraProcessFactory(new byte[2 * 2 * 3]);
            var process = factory.Start(request);
            _processes.Add(factory);
            return process;
        }

        /// <summary>Verifies every test-owned decoder and encoder exits after compositor cleanup.</summary>
        public Task WaitForExitAsync(CancellationToken token) => Task.WhenAll(_processes.Select(process => process.Exited)).WaitAsync(TimeSpan.FromSeconds(30), token);
    }

    private sealed class RawGridMedia(byte[] pixels) : IMediaProcessFactory
    {
        private readonly ConcurrentBag<Task> _exits = [];

        /// <summary>Signals that the actual hardware attempt is ready to consume a controlled canvas tick.</summary>
        public TaskCompletionSource HardwareStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public System.Diagnostics.Process Start(MediaProcessRequest request)
        {
            var inventory = request.Arguments.Contains("-encoders");
            var probe = request.Arguments.Contains("lavfi");
            if (inventory || probe || !request.Arguments.Contains("-c:v:0"))
            {
                var payload = inventory ? Encoding.UTF8.GetBytes("V h264_nvenc\nV h264_videotoolbox\n") : probe ? [] : pixels;
                var factory = new RtspStreamAcquisitionTests.CameraProcessFactory(payload, hold: !inventory && !probe, owned: true);
                var camera = factory.Start(request);
                _exits.Add(factory.Exited);
                return camera;
            }
            var software = request.Arguments.Contains("libx264");
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Lineup.TestSupport.FakeFFmpeg", configuration, "Lineup.TestSupport.FakeFFmpeg.dll"));
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { executable, "raw-grid", software ? "echo" : "fail-after-frame-prefix" })
            {
                start.ArgumentList.Add(argument);
            }
            var process = OwnedMediaProcess.Start(start);
            _exits.Add(TestProcessSupport.ObserveExit(process));
            if (!software)
            {
                HardwareStarted.TrySetResult();
            }
            return process;
        }

        /// <summary>Awaits retained exit signals after the compositor releases every owned process.</summary>
        public Task WaitForExitAsync(CancellationToken token) => Task.WhenAll(_exits).WaitAsync(TimeSpan.FromSeconds(30), token);
    }
}
