using Lineup.Plugin.LineupLink.Protocol;
using Lineup.Plugin.LineupLink.Virtual;
using Lineup.Core.Common.Configuration;
using Lineup.Plugin.GuideOutputs.Json.Plugin;
using Lineup.App.Web.Services;
using Lineup.Plugin.GuideOutputs.Xmltv.Plugin;
using System.Text.Json;
using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>
/// Verifies provider-neutral topology editing behavior.
/// </summary>
public sealed class TopologySettingsEditorTests
{
    /// <summary>Verifies saved experimental compensation settings retain inheritance and explicit disable for both processing stages.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void Ac4TimestampCompensation_JsonRoundTrip_PreservesDefaultsAndSparseOverrides(bool? compensate)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        model.PhysicalDefaults.Ac4TimestampCompensation = true;
        model.VirtualDefaults.Ac4TimestampCompensation = true;
        var physical = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        var virtualDevice = editor.AddVirtualDevice(model, new HdHomeRunVirtualTunerDriver());
        physical.OverrideAc4TimestampCompensation = compensate.HasValue;
        virtualDevice.OverrideAc4TimestampCompensation = compensate.HasValue;
        physical.Ac4TimestampCompensation = compensate ?? true;
        virtualDevice.Ac4TimestampCompensation = compensate ?? true;

        // Act
        var errors = editor.TryBuild(model, out var configuration);
        var persisted = JsonSerializer.Deserialize<StreamingConfiguration>(JsonSerializer.Serialize(configuration))!;
        var reloaded = editor.Edit(persisted);
        var savedPhysical = Assert.Single(persisted.PhysicalDevices);
        var savedVirtual = persisted.VirtualDevices.Single(device => device.Id == virtualDevice.Id);

        // Assert
        Assert.Empty(errors);
        Assert.True(persisted.PhysicalDefaults.Ac4TimestampCompensation);
        Assert.True(persisted.VirtualDefaults.Ac4TimestampCompensation);
        Assert.Equal(compensate, savedPhysical.TranscodeOverrides.Ac4TimestampCompensation);
        Assert.Equal(compensate, savedVirtual.TranscodeOverrides.Ac4TimestampCompensation);
        Assert.Equal(compensate ?? true, savedPhysical.TranscodeOverrides.Apply(persisted.PhysicalDefaults).Ac4TimestampCompensation);
        Assert.Equal(compensate ?? true, savedVirtual.TranscodeOverrides.Apply(persisted.VirtualDefaults).Ac4TimestampCompensation);
        Assert.Equal(compensate.HasValue, reloaded.PhysicalDevices[0].OverrideAc4TimestampCompensation);
        Assert.Equal(compensate ?? true, reloaded.PhysicalDevices[0].Ac4TimestampCompensation);
        var reloadedVirtual = reloaded.VirtualDevices.Single(device => device.Id == virtualDevice.Id);
        Assert.Equal(compensate.HasValue, reloadedVirtual.OverrideAc4TimestampCompensation);
        Assert.Equal(compensate ?? true, reloadedVirtual.Ac4TimestampCompensation);
        Assert.True(reloaded.PhysicalDefaults.Ac4TimestampCompensation);
        Assert.True(reloaded.VirtualDefaults.Ac4TimestampCompensation);
    }

    /// <summary>Verifies the editor displays runtime priority rather than configuration array order, including deterministic ties.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Edit_PhysicalPriority_MatchesRuntimeOrder(bool tied)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver()).Address = "second.local";
        Assert.Empty(editor.TryBuild(model, out var original));
        var devices = original.PhysicalDevices.OrderBy(device => device.Id.Value).ToArray();
        var preferred = devices[0] with { Order = 0 };
        var other = devices[1] with { Order = tied ? 0 : 10 };
        var configuration = original with { PhysicalDevices = [other, preferred] };

        // Act
        var edited = editor.Edit(configuration);
        var errors = editor.TryBuild(edited, out var rebuilt);

        // Assert
        Assert.Empty(errors);
        Assert.Equal([preferred.Id, other.Id], edited.PhysicalDevices.Select(device => device.Id));
        Assert.Equal([preferred.Id, other.Id], rebuilt.PhysicalDevices.Select(device => device.Id));
        Assert.Equal([0, 1], rebuilt.PhysicalDevices.Select(device => device.Order));
    }

    /// <summary>Verifies moves preserve device settings and subscriptions, and additions/removals retain the remaining priority order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovePhysicalDevice_SaveReload_PreservesIdentityAndSettings(bool moveUp)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var first = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        var second = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        second.Address = "second.local";
        second.OverrideAudio = true;
        second.Audio = OutputAudioPolicy.Ac3;
        var player = Assert.Single(model.VirtualDevices);
        player.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        player.SelectedDeviceIds.UnionWith([first.Id, second.Id]);
        var guide = editor.AddGuideSource(model, new TestGuideSourceDriver());
        guide.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        guide.SelectedDeviceIds.Add(first.Id);
        Assert.Empty(editor.TryBuild(model, out var original));

        // Act
        editor.MovePhysicalDevice(model, moveUp ? second.Id : first.Id, moveUp);
        var errors = editor.TryBuild(model, out var saved);
        var reloaded = editor.Edit(saved);
        var added = editor.AddPhysicalDevice(reloaded, new TestPhysicalTunerDriver());
        editor.RemovePhysicalDevice(reloaded, first.Id);

        // Assert
        Assert.Empty(errors);
        Assert.Same(second, model.PhysicalDevices[0]);
        Assert.Same(first, model.PhysicalDevices[1]);
        Assert.Equal([first.Id, second.Id], original.PhysicalDevices.Select(device => device.Id));
        Assert.Equal([second.Id, first.Id], saved.PhysicalDevices.Select(device => device.Id));
        Assert.Equal("second.local", saved.PhysicalDevices[0].Adapter.Configuration.GetProperty("Address").GetString());
        Assert.Equal(OutputAudioPolicy.Ac3, saved.PhysicalDevices[0].TranscodeOverrides.Audio);
        Assert.Equal([0, 1], saved.PhysicalDevices.Select(device => device.Order));
        Assert.True(Assert.Single(saved.VirtualDevices).Subscription.SelectedDeviceIds.SetEquals([first.Id, second.Id]));
        Assert.Equal(first.Id, Assert.Single(Assert.Single(saved.GuideSources).Subscription.SelectedDeviceIds));
        Assert.Equal([second.Id, added.Id], reloaded.PhysicalDevices.Select(device => device.Id));
        Assert.Equal(second.Id, Assert.Single(Assert.Single(reloaded.VirtualDevices).SelectedDeviceIds));
        Assert.Empty(Assert.Single(reloaded.GuideSources).SelectedDeviceIds);
    }

    /// <summary>Verifies invalid moves fail explicitly without modifying the editable device order.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("first-up")]
    [InlineData("last-down")]
    public void MovePhysicalDevice_InvalidMove_PreservesOrder(string scenario)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());

        // Act
        var error = Record.Exception(() => editor.MovePhysicalDevice(model, scenario == "missing" ? PhysicalDeviceId.New() : device.Id, scenario != "last-down"));

        // Assert
        if (scenario == "missing")
        {
            Assert.IsType<ArgumentException>(error);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(error);
        }
        Assert.Same(device, Assert.Single(model.PhysicalDevices));
    }

    /// <summary>Verifies both stages retain forced encoding defaults and sparse inherited, enabled or disabled device overrides.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void ForcedVideo_RoundTrip_PreservesDefaultsAndSparseOverrides(bool? force)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        model.PhysicalDefaults.AlwaysTranscodeVideo = true;
        model.VirtualDefaults.AlwaysTranscodeVideo = true;
        var physical = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        var virtualDevice = Assert.Single(model.VirtualDevices);
        physical.OverrideAlwaysTranscodeVideo = force.HasValue;
        physical.AlwaysTranscodeVideo = force ?? true;
        virtualDevice.OverrideAlwaysTranscodeVideo = force.HasValue;
        virtualDevice.AlwaysTranscodeVideo = force ?? true;

        // Act
        var errors = editor.TryBuild(model, out var configuration);
        var roundTrip = editor.Edit(configuration);
        var physicalEffective = configuration.PhysicalDevices[0].TranscodeOverrides.Apply(configuration.PhysicalDefaults);
        var virtualEffective = configuration.VirtualDevices[0].TranscodeOverrides.Apply(configuration.VirtualDefaults);

        // Assert
        Assert.Empty(errors);
        Assert.True(configuration.PhysicalDefaults.AlwaysTranscodeVideo);
        Assert.True(configuration.VirtualDefaults.AlwaysTranscodeVideo);
        Assert.Equal(force, configuration.PhysicalDevices[0].TranscodeOverrides.AlwaysTranscodeVideo);
        Assert.Equal(force, configuration.VirtualDevices[0].TranscodeOverrides.AlwaysTranscodeVideo);
        Assert.Equal(force ?? true, physicalEffective.AlwaysTranscodeVideo);
        Assert.Equal(force ?? true, virtualEffective.AlwaysTranscodeVideo);
        Assert.Equal(force.HasValue, roundTrip.PhysicalDevices[0].OverrideAlwaysTranscodeVideo);
        Assert.Equal(force.HasValue, roundTrip.VirtualDevices[0].OverrideAlwaysTranscodeVideo);
        Assert.Equal(force ?? true, roundTrip.PhysicalDevices[0].AlwaysTranscodeVideo);
        Assert.Equal(force ?? true, roundTrip.VirtualDevices[0].AlwaysTranscodeVideo);
    }

    /// <summary>Verifies malformed editable host text cannot throw during preview or become a valid topology.</summary>
    [Theory]
    [InlineData("bad host")]
    [InlineData("http://192.0.2.1")]
    [InlineData("https://localhost/")]
    [InlineData("192.0.2.1:9600")]
    [InlineData("[::1")]
    [InlineData("")]
    [InlineData(" ")]
    public void AutomaticPublicBaseUri_InvalidAddress_ReturnsEmptyPreviewAndValidation(string address)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = Assert.Single(model.VirtualDevices);
        device.UseDedicatedListener = true;
        device.ListenerAddresses = address;
        device.ListenerPort = 9600;

        // Act
        var preview = device.AutomaticPublicBaseUri;
        var effective = device.EffectivePublicBaseUri;
        var errors = editor.TryBuild(model, out _);

        // Assert
        Assert.Empty(preview);
        Assert.Empty(effective);
        Assert.Equal(address, device.ListenerAddresses);
        Assert.NotEmpty(errors);
    }

    /// <summary>Verifies invalid intermediate listener ports leave URL previews empty without altering the editable value.</summary>
    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65_536)]
    [InlineData(int.MaxValue)]
    public void AutomaticPublicBaseUri_ListenerPortEditing_InvalidPort_ReturnsEmptyPreview(int port)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel { ListenerPort = port };

        // Act
        var automatic = device.AutomaticPublicBaseUri;
        var effective = device.EffectivePublicBaseUri;
        device.OverridePublicBaseUri = true;
        var overridden = device.EffectivePublicBaseUri;

        // Assert
        Assert.Empty(automatic);
        Assert.Empty(effective);
        Assert.Empty(overridden);
        Assert.Empty(device.PublicBaseUri);
        Assert.Equal(port, device.ListenerPort);
        Assert.Null(device.PublishedPort);
        Assert.True(device.OverridePublicBaseUri);
    }

    /// <summary>Verifies invalid listener-port previews do not discard an explicit public URL override.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(65_536)]
    public void EffectivePublicBaseUri_ListenerPortEditing_InvalidPort_PreservesManualOverride(int port)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            ListenerPort = port,
            PublicBaseUri = "https://public.example/output/",
            OverridePublicBaseUri = true
        };

        // Act
        var automatic = device.AutomaticPublicBaseUri;
        var effective = device.EffectivePublicBaseUri;

        // Assert
        Assert.Empty(automatic);
        Assert.Equal("https://public.example/output/", effective);
        Assert.Equal(effective, device.PublicBaseUri);
        Assert.Equal(port, device.ListenerPort);
        Assert.True(device.OverridePublicBaseUri);
    }

    /// <summary>Verifies valid derived ports preserve boundary values, transport, wildcard normalization, IPv6, and published-port precedence.</summary>
    [Theory]
    [InlineData(VirtualOutputTransport.Http, 1, "localhost", null, "http://localhost:1/")]
    [InlineData(VirtualOutputTransport.Https, 65_535, "192.0.2.10", null, "https://192.0.2.10:65535/")]
    [InlineData(VirtualOutputTransport.Http, 80, "*", null, "http://localhost/")]
    [InlineData(VirtualOutputTransport.Https, 443, "[::]", null, "https://localhost/")]
    [InlineData(VirtualOutputTransport.Http, 8600, "::1", 9600, "http://[::1]:9600/")]
    [InlineData(VirtualOutputTransport.Http, 65_536, "localhost", 9600, "http://localhost:9600/")]
    [InlineData(VirtualOutputTransport.Http, 9600, "0.0.0.0", null, "http://localhost:9600/")]
    [InlineData(VirtualOutputTransport.Http, 9600, "::", null, "http://localhost:9600/")]
    [InlineData(VirtualOutputTransport.Http, 9600, "192.0.2.10", null, "http://192.0.2.10:9600/")]
    [InlineData(VirtualOutputTransport.Http, 9600, "[::1]", null, "http://[::1]:9600/")]
    public void AutomaticPublicBaseUri_ListenerPortEditing_ValidDerivedPort_PreservesUrl(VirtualOutputTransport transport, int port, string addresses, int? publishedPort, string expected)
    {
        // Arrange
        var device = new VirtualDeviceSettingsModel
        {
            ListenerTransport = transport,
            ListenerPort = port,
            ListenerAddresses = addresses,
            PublishedPort = publishedPort
        };

        // Act
        var automatic = device.AutomaticPublicBaseUri;
        var effective = device.EffectivePublicBaseUri;

        // Assert
        Assert.Equal(expected, automatic);
        Assert.Equal(expected, effective);
        Assert.Equal(port, device.ListenerPort);
        Assert.Equal(publishedPort, device.PublishedPort);
        Assert.Equal(addresses, device.ListenerAddresses);
    }

    /// <summary>Verifies invalid listener ports return normal topology diagnostics even when a valid published port is provided.</summary>
    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, null)]
    [InlineData(65_536, null)]
    [InlineData(int.MinValue, null)]
    [InlineData(int.MaxValue, null)]
    [InlineData(65_536, 9600)]
    public void TryBuild_ListenerPortEditing_InvalidPort_ReturnsValidationError(int port, int? publishedPort)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.ListenerPort = port;
        device.PublishedPort = publishedPort;

        // Act
        var errors = editor.TryBuild(model, out var configuration, virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Contains($"Virtual device {device.Id} output binding port must be between 1 and 65535.", errors);
        var persisted = configuration.VirtualDevices.Single(candidate => candidate.Id == device.Id);
        Assert.Equal(port, Assert.Single(Assert.IsType<VirtualOutputHostingDefinition>(persisted.Hosting).Bindings).Port);
        Assert.Equal(port, device.ListenerPort);
        Assert.Equal(publishedPort, device.PublishedPort);
    }

    /// <summary>Verifies Lineup Link virtual forms persist only the token hash.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryBuild_LineupLinkVirtualDevice_DoesNotPersistRawToken(bool exposeUpstreamStatus)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        Assert.False(device.LinkExposeUpstreamStatus);
        device.LinkExposeUpstreamStatus = exposeUpstreamStatus;
        var mutation = LineupLinkAccessGrantManager.Create(
            new LineupLinkVirtualConfiguration { InstanceId = device.LinkInstanceId },
            "Test access",
            null,
            DateTime.UtcNow);
        var persistedGrant = Assert.Single(mutation.Configuration!.AccessGrants);
        var grant = LineupLinkAccessGrantSettingsModel.Create(persistedGrant, mutation.GeneratedToken);
        device.LinkAccessGrants.Add(grant);
        var rawToken = grant.RawToken;

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        var persistedDevice = configuration.VirtualDevices.Single(item => item.Id == device.Id);
        Assert.Null(persistedDevice.Hosting);
        var persisted = persistedDevice.Adapter.Configuration;
        Assert.DoesNotContain(rawToken, persisted.GetRawText(), StringComparison.Ordinal);
        var savedGrant = Assert.Single(persisted.GetProperty("AccessGrants").EnumerateArray());
        Assert.Equal(LineupLinkToken.Hash(rawToken), savedGrant.GetProperty("TokenHash").GetString());
        Assert.Equal(exposeUpstreamStatus, persisted.GetProperty("ExposeUpstreamStatus").GetBoolean());
        var reopened = editor.Edit(configuration).VirtualDevices.Single(item => item.Id == device.Id);
        Assert.Equal(exposeUpstreamStatus, reopened.LinkExposeUpstreamStatus);
    }

    /// <summary>Verifies a new Lineup Link virtual device persists with remote access disabled until a grant is created.</summary>
    [Fact]
    public void TryBuild_NewLineupLinkVirtualDevice_PersistsWithoutAccessGrants()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(device.LinkAccessGrants);
        var persisted = configuration.VirtualDevices.Single(item => item.Id == device.Id).Adapter.Configuration;
        Assert.Equal(string.Empty, persisted.GetProperty("PublicBaseUrl").GetString());
        Assert.Empty(persisted.GetProperty("AccessGrants").EnumerateArray());
    }

    /// <summary>Verifies dedicated listener and worker policies round-trip without remaining in adapter-owned settings.</summary>
    [Fact]
    public void TryBuild_DedicatedLineupLinkListener_PreservesHostOwnedPolicies()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.LinkRequireEncryption = true;
        device.LinkCertificateSha256 = new string('A', 64);
        device.ListenerTransport = VirtualOutputTransport.Http;
        device.ListenerAddresses = "127.0.0.1, ::1";
        device.ListenerPort = 8765;
        device.OverridePublicBaseUri = true;
        device.PublicBaseUri = "http://lineup.example:8765/";
        device.AllowedNetworks = "192.0.2.0/24";
        device.MaximumRestarts = 2;
        device.MaximumMemoryMib = 512;

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);
        var roundTrip = editor.Edit(configuration);

        // Assert
        Assert.Empty(errors);
        var persisted = configuration.VirtualDevices.Single(item => item.Id == device.Id);
        var hosting = Assert.IsType<VirtualOutputHostingDefinition>(persisted.Hosting);
        var binding = Assert.Single(hosting.Bindings);
        Assert.Equal(8765, binding.Port);
        Assert.Equal(["127.0.0.1", "::1"], binding.Addresses);
        var security = Assert.Single(
            configuration.VirtualOutputSecurityPolicies,
            policy => string.Equals(policy.Key, hosting.Bindings[0].SecurityPolicyKey, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["192.0.2.0/24"], security.AllowedNetworks);
        var worker = Assert.Single(
            configuration.VirtualOutputWorkerPolicies,
            policy => string.Equals(policy.Key, hosting.WorkerPolicyKey, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, worker.MaximumRestarts);
        Assert.Equal(512, worker.MaximumMemoryMib);
        Assert.False(persisted.Adapter.Configuration.GetProperty("RequireEncryption").GetBoolean());
        Assert.Equal(JsonValueKind.Null, persisted.Adapter.Configuration.GetProperty("CertificateSha256").ValueKind);
        var rebuilt = roundTrip.VirtualDevices.Single(item => item.Id == device.Id);
        Assert.True(rebuilt.UseDedicatedListener);
        Assert.Equal("http://lineup.example:8765/", rebuilt.PublicBaseUri);
    }

    /// <summary>Verifies a dedicated HTTPS listener makes Lineup Link require encryption independently of the management-host setting.</summary>
    [Fact]
    public void TryBuild_DedicatedHttpsLineupLinkListener_DerivesEncryptionRequirement()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.LinkRequireEncryption = false;
        device.ListenerTransport = VirtualOutputTransport.Https;
        device.ListenerAddresses = "192.0.2.10";
        device.ListenerPort = 8765;
        device.CertificateReference = "lineup-link.pfx";

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        var persisted = configuration.VirtualDevices.Single(item => item.Id == device.Id);
        Assert.True(persisted.Adapter.Configuration.GetProperty("RequireEncryption").GetBoolean());
        Assert.Equal("https://192.0.2.10:8765/", persisted.Adapter.Configuration.GetProperty("PublicBaseUrl").GetString());
    }

    /// <summary>Verifies reverse-proxy TLS termination keeps the listener on HTTP while requiring HTTPS from clients.</summary>
    [Fact]
    public void TryBuild_DedicatedHttpLineupLinkListenerWithHttpsPublicUri_RequiresEncryption()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.ListenerTransport = VirtualOutputTransport.Http;
        device.ListenerAddresses = "0.0.0.0";
        device.ListenerPort = 8765;
        device.OverridePublicBaseUri = true;
        device.PublicBaseUri = "https://lineup.example/";
        device.AllowForwardedHeaders = true;
        device.TrustedProxies = "192.0.2.20";

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        var persisted = configuration.VirtualDevices.Single(item => item.Id == device.Id);
        var binding = Assert.Single(Assert.IsType<VirtualOutputHostingDefinition>(persisted.Hosting).Bindings);
        Assert.Equal(VirtualOutputTransport.Http, binding.Transport);
        Assert.Equal("https://lineup.example/", binding.PublicBaseUri);
        Assert.True(persisted.Adapter.Configuration.GetProperty("RequireEncryption").GetBoolean());
        Assert.Equal("https://lineup.example/", persisted.Adapter.Configuration.GetProperty("PublicBaseUrl").GetString());
    }

    /// <summary>Verifies one virtual output can advertise a Docker-published port that differs from its internal listener.</summary>
    [Fact]
    public void TryBuild_DedicatedLineupLinkListener_PublishedPortOverridesPublicUriOnly()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.LinkRequireEncryption = false;
        device.ListenerTransport = VirtualOutputTransport.Http;
        device.ListenerAddresses = "192.0.2.10";
        var listenerPort = device.ListenerPort;
        device.PublishedPort = 9600;

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);
        var roundTrip = editor.Edit(configuration);

        // Assert
        Assert.Empty(errors);
        var persisted = configuration.VirtualDevices.Single(item => item.Id == device.Id);
        var binding = Assert.Single(Assert.IsType<VirtualOutputHostingDefinition>(persisted.Hosting).Bindings);
        Assert.Equal(listenerPort, binding.Port);
        Assert.Equal("http://192.0.2.10:9600/", binding.PublicBaseUri);
        Assert.Equal("http://192.0.2.10:9600/", persisted.Adapter.Configuration.GetProperty("PublicBaseUrl").GetString());
        var rebuilt = roundTrip.VirtualDevices.Single(item => item.Id == device.Id);
        Assert.Equal(listenerPort, rebuilt.ListenerPort);
        Assert.Equal(9600, rebuilt.PublishedPort);
        Assert.False(rebuilt.OverridePublicBaseUri);
    }

    /// <summary>Verifies a published-port override must be a valid TCP port.</summary>
    [Fact]
    public void TryBuild_DedicatedListener_InvalidPublishedPort_ReturnsValidationError()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var driver = new LineupLinkVirtualTunerDriver();
        var device = editor.AddVirtualDevice(model, driver);
        device.UseDedicatedListener = true;
        device.LinkRequireEncryption = false;
        device.ListenerPort = 8600;
        device.PublishedPort = 65_536;
        device.PublicBaseUri = "http://lineup.example:8600/";

        // Act
        var errors = editor.TryBuild(
            model,
            out _,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Contains(errors, error => error.Contains("published port must be between 1 and 65535", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies add/remove operations preserve the built-in player and clean selected subscriptions.
    /// </summary>
    [Fact]
    public void AddAndRemoveDevices_SelectedSubscription_RemovesStalePhysicalIdentity()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        editor.AddVirtualDevice(model, new HdHomeRunVirtualTunerDriver());
        editor.AddGuideSource(model, new TestGuideSourceDriver());
        var physicalId = model.PhysicalDevices[0].Id;
        var virtualDevice = model.VirtualDevices.Single(device => !device.IsWebPlayer);
        virtualDevice.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        virtualDevice.SelectedDeviceIds.Add(physicalId);
        var guideSource = Assert.Single(model.GuideSources);
        guideSource.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        guideSource.SelectedDeviceIds.Add(physicalId);

        // Act
        editor.RemovePhysicalDevice(model, physicalId);
        editor.RemoveVirtualDevice(model, virtualDevice.Id);
        editor.RemoveVirtualDevice(model, model.VirtualDevices.Single().Id);

        // Assert
        Assert.Empty(model.PhysicalDevices);
        Assert.Single(model.VirtualDevices);
        Assert.True(model.VirtualDevices[0].IsWebPlayer);
        Assert.Empty(virtualDevice.SelectedDeviceIds);
        Assert.Empty(guideSource.SelectedDeviceIds);
    }

    /// <summary>Verifies legacy Web configurations without an advertisement flag opt into discovery and persist the selection.</summary>
    [Fact]
    public void TryBuild_HdHomeRunWithoutAdvertisementFlag_EnablesAndPersistsAdvertisement()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var driver = new HdHomeRunVirtualTunerDriver();
        var virtualDeviceId = VirtualDeviceId.New();
        var configuration = TopologySettingsEditor.CreateDefault() with
        {
            VirtualDevices =
            [
                .. TopologySettingsEditor.CreateDefault().VirtualDevices,
                new VirtualDeviceDefinition
                {
                    Id = virtualDeviceId,
                    Name = "HDHomeRun",
                    Adapter = new AdapterConfiguration(
                        driver.Kind,
                        JsonSerializer.SerializeToElement(new
                        {
                            DeviceId = HdHomeRunProxyIdentity.CreateDeviceId(virtualDeviceId.Value.ToString("N")),
                            AdvertisedBaseUrl = "http://lineup.example:8080/"
                        }))
                }
            ]
        };
        var model = editor.Edit(configuration);
        var device = Assert.Single(model.VirtualDevices, candidate => candidate.Id == virtualDeviceId);

        // Act
        var errors = editor.TryBuild(
            model,
            out var rebuilt,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        Assert.True(device.EnableNetworkAdvertisement);
        var persisted = Assert.Single(rebuilt.VirtualDevices, candidate => candidate.Id == virtualDeviceId);
        Assert.True(persisted.Adapter.Configuration.GetProperty("EnableNetworkAdvertisement").GetBoolean());
    }

    /// <summary>Verifies disabling one virtual HDHomeRun advertisement survives a settings round trip.</summary>
    [Fact]
    public void TryBuild_HdHomeRunAdvertisementDisabled_PreservesSelection()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var driver = new HdHomeRunVirtualTunerDriver();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = editor.AddVirtualDevice(model, driver);
        device.EnableNetworkAdvertisement = false;

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            virtualTunerDrivers: [new WebPlayerVirtualTunerDriver(), driver]);
        var roundTrip = editor.Edit(configuration);

        // Assert
        Assert.Empty(errors);
        var persisted = Assert.Single(configuration.VirtualDevices, candidate => candidate.Id == device.Id);
        Assert.False(persisted.Adapter.Configuration.GetProperty("EnableNetworkAdvertisement").GetBoolean());
        Assert.False(Assert.Single(roundTrip.VirtualDevices, candidate => candidate.Id == device.Id).EnableNetworkAdvertisement);
    }

    /// <summary>
    /// Verifies guide sources round-trip independently with stable names and subscription scopes.
    /// </summary>
    [Fact]
    public void GuideSource_RoundTrip_PreservesIdentityAndSelectedDevices()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        editor.AddGuideSource(model, new TestGuideSourceDriver());
        var source = Assert.Single(model.GuideSources);
        source.Name = "Metro Guide";
        source.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        source.SelectedDeviceIds.Add(model.PhysicalDevices[0].Id);

        // Act
        var errors = editor.TryBuild(model, out var configuration, [new TestGuideSourceDriver()]);
        var roundTrip = editor.Edit(configuration);

        // Assert
        Assert.Empty(errors);
        var rebuilt = Assert.Single(roundTrip.GuideSources);
        Assert.Equal(source.Id, rebuilt.Id);
        Assert.Equal("Metro Guide", rebuilt.Name);
        Assert.Equal(PhysicalDeviceSubscriptionMode.Selected, rebuilt.SubscriptionMode);
        Assert.Equal(model.PhysicalDevices[0].Id, Assert.Single(rebuilt.SelectedDeviceIds));
    }

    /// <summary>
    /// Verifies physical and virtual sparse overrides retain inherited effective values.
    /// </summary>
    [Fact]
    public void Edit_SparseOverrides_DisplaysEffectiveInheritedDefaults()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        model.KeepWarmPeriodSeconds = 15;
        model.CapacityPressurePolicy = CapacityPressurePolicy.PreferAvailableCapacity;
        model.MaximumPluginConnections = 12;
        model.PhysicalDefaults.MaximumVideoBitRateMbps = 18;
        model.VirtualDefaults.Audio = OutputAudioPolicy.Eac3;
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        model.PhysicalDevices[0].Address = "tuner.local";

        // Act
        var errors = editor.TryBuild(model, out var configuration);
        var roundTrip = editor.Edit(configuration);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(15, roundTrip.KeepWarmPeriodSeconds);
        Assert.Equal(CapacityPressurePolicy.PreferAvailableCapacity, configuration.CapacityPressurePolicy);
        Assert.Equal(CapacityPressurePolicy.PreferAvailableCapacity, roundTrip.CapacityPressurePolicy);
        Assert.Equal(12, roundTrip.MaximumPluginConnections);
        Assert.False(roundTrip.PhysicalDevices[0].OverrideMaximumVideoBitRate);
        Assert.Equal(18, roundTrip.PhysicalDevices[0].MaximumVideoBitRateMbps);
        Assert.False(roundTrip.VirtualDevices[0].OverrideAudio);
        Assert.Equal(OutputAudioPolicy.Eac3, roundTrip.VirtualDevices[0].Audio);
    }

    /// <summary>
    /// Verifies a new physical device begins with the current global values while retaining sparse inheritance.
    /// </summary>
    [Fact]
    public void AddPhysicalDevice_GlobalSettings_InitializesInheritedValues()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        model.PhysicalDefaults.ConvertHevcToH264 = true;
        model.PhysicalDefaults.Audio = OutputAudioPolicy.Ac3;
        model.PhysicalDefaults.Ac4Audio = OutputAudioPolicy.Eac3;
        model.PhysicalDefaults.Deinterlace = SourceDeinterlacePolicy.SourceFieldRate;
        model.PhysicalDefaults.VideoPreset = VideoEncoderPreset.Fast;
        model.PhysicalDefaults.VideoQuality = 18;
        model.PhysicalDefaults.MaximumVideoBitRateMbps = 24;

        // Act
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());

        // Assert
        var device = Assert.Single(model.PhysicalDevices);
        Assert.False(device.OverrideConvertHevcToH264);
        Assert.True(device.ConvertHevcToH264);
        Assert.False(device.OverrideDeinterlace);
        Assert.Equal(SourceDeinterlacePolicy.SourceFieldRate, device.Deinterlace);
        Assert.False(device.OverrideAudio);
        Assert.Equal(OutputAudioPolicy.Ac3, device.Audio);
        Assert.False(device.OverrideAc4Audio);
        Assert.Equal(OutputAudioPolicy.Eac3, device.Ac4Audio);
        Assert.False(device.OverrideVideoPreset);
        Assert.Equal(VideoEncoderPreset.Fast, device.VideoPreset);
        Assert.False(device.OverrideVideoQuality);
        Assert.Equal(18, device.VideoQuality);
        Assert.False(device.OverrideMaximumVideoBitRate);
        Assert.Equal(24, device.MaximumVideoBitRateMbps);
    }

    /// <summary>
    /// Verifies the local HDHomeRun hostname is assigned only when another physical device does not already use it.
    /// </summary>
    [Fact]
    public void AddPhysicalDevice_DefaultAddress_AssignsLocalHostnameOnlyOnce()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());

        // Act
        var driver = new TestPhysicalTunerDriver();
        editor.AddPhysicalDevice(model, driver);
        editor.AddPhysicalDevice(model, driver);

        // Assert
        Assert.Equal("hdhomerun.local", model.PhysicalDevices[0].Address);
        Assert.Equal(string.Empty, model.PhysicalDevices[1].Address);
    }

    /// <summary>
    /// Verifies physical adapter configuration used for probing matches the configuration persisted by Save.
    /// </summary>
    [Fact]
    public void BuildPhysicalAdapter_CurrentFormValues_MatchesPersistedConfiguration()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var device = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        device.Address = "unsaved-device.local";
        device.TranscodeProfile = "internet540";

        // Act
        var probeConfiguration = editor.BuildPhysicalAdapter(device);
        var errors = editor.TryBuild(model, out var persisted);
        var savedConfiguration = Assert.Single(persisted.PhysicalDevices).Adapter;

        // Assert
        Assert.Empty(errors);
        Assert.Equal(savedConfiguration.Kind, probeConfiguration.Kind);
        Assert.Equal(savedConfiguration.Configuration.GetRawText(), probeConfiguration.Configuration.GetRawText());
        Assert.Equal("unsaved-device.local", probeConfiguration.Configuration.GetProperty("Address").GetString());
        Assert.Equal("internet540", probeConfiguration.Configuration.GetProperty("TranscodeProfile").GetString());
        Assert.Equal("internet540", Assert.Single(editor.Edit(persisted).PhysicalDevices).TranscodeProfile);
    }

    /// <summary>Verifies global hardware defaults and explicit per-device software settings survive Web editing and persisted JSON.</summary>
    [Fact]
    public void TryBuild_HardwareSettings_RoundTripsInheritanceAndExplicitSoftware()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        model.VirtualDefaults.HardwareEncoding = new() { Encoder = HardwareVideoEncoder.Nvenc, Device = "1", AllowSoftwareFallback = true, AdvancedArguments = "preset=p6" };
        var device = Assert.Single(model.VirtualDevices);
        device.OverrideHardwareEncoding = true;
        device.HardwareEncoding = new();

        // Act
        var errors = editor.TryBuild(model, out var saved);
        var restored = editor.Edit(JsonSerializer.Deserialize<StreamingConfiguration>(JsonSerializer.Serialize(saved))!);

        // Assert
        Assert.Empty(errors);
        Assert.Equal(model.VirtualDefaults.HardwareEncoding, restored.VirtualDefaults.HardwareEncoding);
        var restoredDevice = Assert.Single(restored.VirtualDevices);
        Assert.True(restoredDevice.OverrideHardwareEncoding);
        Assert.Equal(HardwareVideoEncoder.Software, restoredDevice.HardwareEncoding.Encoder);
        Assert.Equal(HardwareVideoEncoder.Software, Assert.Single(saved.VirtualDevices).TranscodeOverrides.Apply(saved.VirtualDefaults).HardwareEncoding.Encoder);
    }

    /// <summary>
    /// Verifies adapter-owned settings survive editing for future virtual tuner types.
    /// </summary>
    [Fact]
    public void TryBuild_ExtensibleVirtualDevice_PreservesAdapterConfiguration()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var m3uId = VirtualDeviceId.New();
        var configuration = TopologySettingsEditor.CreateDefault() with
        {
            VirtualDevices =
            [
                .. TopologySettingsEditor.CreateDefault().VirtualDevices,
                new VirtualDeviceDefinition
                {
                    Id = m3uId,
                    Name = "M3U Provider 1",
                    Adapter = new AdapterConfiguration("m3u", JsonSerializer.SerializeToElement(new { PlaylistName = "Lineup" }))
                }
            ]
        };
        var model = editor.Edit(configuration);

        // Act
        var errors = editor.TryBuild(model, out var rebuilt);

        // Assert
        Assert.Empty(errors);
        var device = Assert.Single(rebuilt.VirtualDevices, candidate => candidate.Id == m3uId);
        Assert.Equal("m3u", device.Adapter.Kind);
        Assert.Equal("Lineup", device.Adapter.Configuration.GetProperty("PlaylistName").GetString());
    }

    /// <summary>
    /// Verifies adapter-owned settings survive editing for future physical tuner types.
    /// </summary>
    [Fact]
    public void TryBuild_ExtensiblePhysicalDevice_PreservesAdapterConfiguration()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var m3uId = PhysicalDeviceId.New();
        var configuration = TopologySettingsEditor.CreateDefault() with
        {
            PhysicalDevices =
            [
                new PhysicalDeviceDefinition
                {
                    Id = m3uId,
                    Name = "M3U Source 1",
                    Adapter = new AdapterConfiguration("m3u", JsonSerializer.SerializeToElement(new { PlaylistUrl = "https://example.test/lineup.m3u" }))
                }
            ]
        };
        var model = editor.Edit(configuration);

        // Act
        var errors = editor.TryBuild(model, out var rebuilt);

        // Assert
        Assert.Empty(errors);
        var device = Assert.Single(rebuilt.PhysicalDevices);
        Assert.Equal("m3u", device.Adapter.Kind);
        Assert.Equal("https://example.test/lineup.m3u", device.Adapter.Configuration.GetProperty("PlaylistUrl").GetString());
    }

    /// <summary>Verifies portable settings for a non-XMLTV Guide Output are applied through its plugin.</summary>
    [Fact]
    public void TryBuild_JsonGuideOutput_AppliesPortableSettings()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var driver = new JsonGuideOutputDriver();
        var model = editor.Edit(
            TopologySettingsEditor.CreateDefault(),
            guideOutputDrivers: [new XmltvGuideOutputDriver(), driver]);
        var output = editor.AddGuideOutput(model, driver, Path.GetFullPath("guide-outputs"));
        var setting = Assert.Single(output.AdapterSettings);
        var changedDirectory = Path.GetFullPath("changed-guide-outputs");
        setting.Value = JsonSerializer.SerializeToElement(changedDirectory);
        setting.HasValue = true;
        setting.Action = AdapterSettingEditAction.Set;

        // Act
        var errors = editor.TryBuild(
            model,
            out var configuration,
            guideOutputDrivers: [new XmltvGuideOutputDriver(), driver]);

        // Assert
        Assert.Empty(errors);
        var persisted = configuration.GuideOutputs.Single(candidate => candidate.Id == output.Id);
        Assert.Equal(JsonGuideOutputDriver.AdapterKind, persisted.Adapter.Kind);
        Assert.Equal(
            Path.Combine(changedDirectory, "lineup-json_1.json"),
            driver.ResolveDestination(persisted.Adapter).Path);
    }

    /// <summary>Verifies unsaved physical subscription edits cannot mutate an earlier built configuration.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryBuild_PhysicalSubscriptions_IsolatesSelections(bool guideSourceSubscription)
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var firstDevice = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        var secondDevice = editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        secondDevice.Address = "second-tuner.local";
        var source = editor.AddGuideSource(model, new TestGuideSourceDriver());
        var player = Assert.Single(model.VirtualDevices);
        source.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        player.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        var selection = guideSourceSubscription ? source.SelectedDeviceIds : player.SelectedDeviceIds;
        selection.Add(firstDevice.Id);
        var errors = editor.TryBuild(model, out var firstConfiguration);
        var subscription = guideSourceSubscription
            ? Assert.Single(firstConfiguration.GuideSources).Subscription
            : Assert.Single(firstConfiguration.VirtualDevices).Subscription;

        // Act
        selection.Remove(firstDevice.Id);
        selection.Add(secondDevice.Id);
        var nextErrors = editor.TryBuild(model, out var nextConfiguration);
        var nextSubscription = guideSourceSubscription
            ? Assert.Single(nextConfiguration.GuideSources).Subscription
            : Assert.Single(nextConfiguration.VirtualDevices).Subscription;

        // Assert
        Assert.Empty(errors);
        Assert.Empty(nextErrors);
        Assert.Equal(firstDevice.Id, Assert.Single(subscription.SelectedDeviceIds));
        Assert.Equal(secondDevice.Id, Assert.Single(nextSubscription.SelectedDeviceIds));
        Assert.NotSame(selection, subscription.SelectedDeviceIds);
        Assert.NotSame(selection, nextSubscription.SelectedDeviceIds);
    }

    /// <summary>Verifies unsaved output virtual-device selections cannot mutate an earlier built configuration.</summary>
    [Fact]
    public void TryBuild_GuideOutputVirtualDevices_IsolatesSelections()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var player = Assert.Single(model.VirtualDevices);
        var secondDevice = editor.AddVirtualDevice(model, new HdHomeRunVirtualTunerDriver());
        var output = Assert.Single(model.GuideOutputs);
        output.VirtualDeviceSelectionMode = GuideOutputSelectionMode.Selected;
        output.SelectedVirtualDeviceIds.Add(player.Id);
        var errors = editor.TryBuild(model, out var firstConfiguration);

        // Act
        output.SelectedVirtualDeviceIds.Remove(player.Id);
        output.SelectedVirtualDeviceIds.Add(secondDevice.Id);
        var nextErrors = editor.TryBuild(model, out var nextConfiguration);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(nextErrors);
        var firstOutput = Assert.Single(firstConfiguration.GuideOutputs);
        var nextOutput = Assert.Single(nextConfiguration.GuideOutputs);
        Assert.Equal(player.Id, Assert.Single(firstOutput.SelectedVirtualDeviceIds));
        Assert.Equal(secondDevice.Id, Assert.Single(nextOutput.SelectedVirtualDeviceIds));
        Assert.NotSame(output.SelectedVirtualDeviceIds, firstOutput.SelectedVirtualDeviceIds);
        Assert.NotSame(output.SelectedVirtualDeviceIds, nextOutput.SelectedVirtualDeviceIds);
    }

    /// <summary>Verifies unsaved output guide-source selections cannot mutate an earlier built configuration.</summary>
    [Fact]
    public void TryBuild_GuideOutputGuideSources_IsolatesSelections()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var firstSource = editor.AddGuideSource(model, new TestGuideSourceDriver());
        var secondSource = editor.AddGuideSource(model, new TestGuideSourceDriver());
        var output = Assert.Single(model.GuideOutputs);
        output.GuideSourceSelectionMode = GuideOutputSelectionMode.Selected;
        output.SelectedGuideSourceIds.Add(firstSource.Id);
        var errors = editor.TryBuild(model, out var firstConfiguration);

        // Act
        output.SelectedGuideSourceIds.Remove(firstSource.Id);
        output.SelectedGuideSourceIds.Add(secondSource.Id);
        var nextErrors = editor.TryBuild(model, out var nextConfiguration);

        // Assert
        Assert.Empty(errors);
        Assert.Empty(nextErrors);
        var firstOutput = Assert.Single(firstConfiguration.GuideOutputs);
        var nextOutput = Assert.Single(nextConfiguration.GuideOutputs);
        Assert.Equal(firstSource.Id, Assert.Single(firstOutput.SelectedGuideSourceIds));
        Assert.Equal(secondSource.Id, Assert.Single(nextOutput.SelectedGuideSourceIds));
        Assert.NotSame(output.SelectedGuideSourceIds, firstOutput.SelectedGuideSourceIds);
        Assert.NotSame(output.SelectedGuideSourceIds, nextOutput.SelectedGuideSourceIds);
    }

    /// <summary>
    /// Verifies invalid updates and unknown selected physical devices are rejected together.
    /// </summary>
    [Fact]
    public void TryBuild_InvalidDeviceAndSubscription_ReturnsAllValidationErrors()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        editor.AddPhysicalDevice(model, new TestPhysicalTunerDriver());
        model.PhysicalDevices[0].Name = "";
        model.PhysicalDevices[0].Address = "";
        var player = model.VirtualDevices[0];
        player.SubscriptionMode = PhysicalDeviceSubscriptionMode.Selected;
        player.SelectedDeviceIds.Add(PhysicalDeviceId.New());

        // Act
        var errors = editor.TryBuild(model, out _);

        // Assert
        Assert.Contains(errors, error => error.Contains("requires a name", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("requires an address", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("unknown physical device", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies dedicated output listeners cannot reuse a management UI listener port.
    /// </summary>
    [Fact]
    public void TryBuild_ManagementListenerPortConflict_ReturnsValidationError()
    {
        // Arrange
        var editor = new TopologySettingsEditor();
        var model = editor.Edit(TopologySettingsEditor.CreateDefault());
        var player = Assert.Single(model.VirtualDevices);
        player.UseDedicatedListener = true;
        player.ListenerPort = 8080;

        // Act
        var errors = editor.TryBuild(model, out _, managementListenerPorts: [8080, 8443]);

        // Assert
        Assert.Contains(errors, error => error.Contains("port 8080 conflicts with a Lineup management UI listener", StringComparison.Ordinal));
    }

}
