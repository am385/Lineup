using System.Diagnostics;
using Lineup.Core.Streaming.FFmpeg;
using Lineup.TestSupport;
using Xunit;

namespace Lineup.Plugin.UniFiProtect.Tests;

/// <summary>Verifies copied camera video initializes late CMAF subscribers without live hardware or networking.</summary>
public sealed class NativeRtspMediaTests
{
    /// <summary>Verifies out-of-band parameter sets remain available between widely spaced keyframes under bounded input discovery.</summary>
    [Theory]
    [InlineData("libx264", "-x264-params", "repeat-headers=0:keyint=300:min-keyint=300:scenecut=0", "avc1")]
    [InlineData("libx265", "-x265-params", "repeat-headers=0:keyint=300:min-keyint=300:scenecut=0:pools=none:frame-threads=1", "hvc1")]
    public async Task NativeMedia_MidGopJoin_DiscoversAndDecodesCopiedVideo(string encoder, string encoderOption, string encoderParameters, string videoTag)
    {
        // Arrange
        var executable = Environment.GetEnvironmentVariable("LINEUP_TEST_PROTECT_FFMPEG");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(executable), "Set LINEUP_TEST_PROTECT_FFMPEG to the pinned Jellyfin FFmpeg executable for synthetic camera media checks.");
        Assert.True(File.Exists(executable));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(60));
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "protect-media-artifacts", Guid.NewGuid().ToString("N")));
        try
        {
            var factory = new ProtectNetworkAcquisitionTests.CameraProcessFactory(ProtectNetworkAcquisitionTests.VideoPacket(), hold: false);
            var request = UniFiProtectDevice.CreateAcquisitionRequest(new Uri("rtsps://protect.test/synthetic"));
            IReadOnlyList<string> acquisitionArguments;
            await using (var lease = await new NetworkStreamAcquisition(factory).OpenAsync(request, lifetime.Token))
            {
                acquisitionArguments = factory.Request!.Arguments;
            }
            var source = await RunAsync([
                "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=30",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                "-t", "15", "-c:v", encoder, "-flags:v", "+global_header", encoderOption, encoderParameters,
                "-c:a", "aac", "-b:a", "64k", "-f", "nut", "-y", "source.nut"
            ]);
            Assert.True(source.ExitCode == 0, source.Error);
            var inputIndex = acquisitionArguments.ToList().IndexOf("-i");
            var remux = await RunAsync([
                "-i", "source.nut",
                .. acquisitionArguments.Skip(inputIndex + 2).SkipLast(1),
                "-y", "camera.ts"
            ]);
            Assert.True(remux.ExitCode == 0, remux.Error);
            var transport = await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "camera.ts"), lifetime.Token);
            var offset = transport.Length / 188 / 10 * 188;
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "joined.ts"), transport.AsMemory(offset).ToArray(), lifetime.Token);

            // Act
            var presentation = await RunAsync([
                "-f", "mpegts", "-analyzeduration", "5000000", "-probesize", "2000000", "-i", "joined.ts",
                "-map", "0:v:0", "-map", "0:a?", "-c", "copy", "-tag:v", videoTag, "-tag:a", "mp4a",
                "-seg_duration", "2", "-f", "dash", "-y", "manifest.mpd"
            ]);
            Assert.True(presentation.ExitCode == 0, presentation.Error);
            var decoded = await RunAsync(["-i", "manifest.mpd", "-map", "0:v:0", "-frames:v", "1", "-f", "framemd5", "-"]);

            // Assert
            Assert.DoesNotContain("dimensions not set", presentation.Error, StringComparison.OrdinalIgnoreCase);
            Assert.True(decoded.ExitCode == 0, decoded.Error);
            Assert.Contains("#dimensions 0: 128x72", decoded.Output, StringComparison.Ordinal);
            Assert.Contains(decoded.Output.Split('\n'), line => line.StartsWith("0,", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task<(int ExitCode, string Output, string Error)> RunAsync(IReadOnlyList<string> arguments)
        {
            var start = new ProcessStartInfo(executable!)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = directory.FullName
            };
            foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "error" }.Concat(arguments))
            {
                start.ArgumentList.Add(argument);
            }
            var process = Process.Start(start) ?? throw new InvalidOperationException("The synthetic media process could not start.");
            var output = TestProcessSupport.DrainOutputAsync(process.StandardOutput);
            var error = TestProcessSupport.DrainOutputAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(lifetime.Token);
                return (process.ExitCode, await output, await error);
            }
            finally
            {
                await TestProcessSupport.StopAndDrainAsync(process, output, error);
            }
        }
    }
}
