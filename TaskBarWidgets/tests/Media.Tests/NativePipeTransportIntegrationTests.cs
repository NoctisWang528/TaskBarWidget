using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Channels;
using TaskBarWidgets.Media.Integration;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

// The managed MediaPipeServer is the real protocol producer and the native client
// runs the product's NativePipeReader, so this covers the Win32 OVERLAPPED
// completion paths end to end instead of a static JSON fixture. The client uses
// a uniquely named pipe and exits on its own; no product process is involved.
public sealed class NativePipeTransportIntegrationTests
{
    private sealed record Inbound(string Action, string RequestId, long Generation);

    [Fact]
    public async Task ProductReaderConsumesRealMediaServerTraffic()
    {
        // The SDK host and locally built programs can run at different integrity
        // levels. Host both real IPC peers in built executables like the product.
        var host = Path.ChangeExtension(typeof(NativePipeTransportIntegrationTests).Assembly.Location, ".exe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using var process = StartPeer(host, "--native-transport-fixture");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, $"Transport fixture failed ({process.ExitCode}): {await output} {await errors}");
            Assert.Contains("NATIVE-PIPE-CLIENT OK", await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static async Task<int> Main(string[] args)
    {
        if (args is not ["--native-transport-fixture"]) return 2;
        try
        {
            await RunConversation();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task RunConversation()
    {
        var clientPath = NativeClientPath();
        var name = "TaskBarWidgets.NativeTransport." + Guid.NewGuid().ToString("N");
        var style = NativeMediaPayloadFactory.CreateStyle(new AppSettings(), 1);
        var cover = NativeMediaPayloadFactory.CreateCover(
            "data:image/png;base64,AAA", "Q", "rgba(67,160,71,1)", "", "QQMUSIC|TITLE|ARTIST");
        var first = Frame(1, "first line", style, cover);
        var second = Frame(2, "second line", style, cover);

        var cards = new CardSnapshotBuilder(new AppSettings { QuickCardResourceMode = QuickCardResourceMode.OnDemand });
        var commands = Channel.CreateUnbounded<Inbound>();
        var connections = new ConcurrentQueue<(bool Connected, long Generation)>();
        await using var server = new MediaPipeServer(
            name,
            () => MediaProtocol.Initialize(cards.Configuration),
            () => first,
            (command, generation) =>
            {
                commands.Writer.TryWrite(new Inbound(
                    command.GetProperty("action").GetString() ?? "",
                    command.GetProperty("requestId").GetString() ?? "",
                    generation));
                return Task.CompletedTask;
            },
            (connected, generation) => connections.Enqueue((connected, generation)));
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var process = StartPeer(clientPath, "--pipe", name, "--server-pid",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "--timeout", "30000");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        var exit = process.WaitForExitAsync(timeout.Token);

        async Task<Inbound> NextCommand()
        {
            var command = commands.Reader.ReadAsync(timeout.Token).AsTask();
            if (await Task.WhenAny(command, exit) == exit && exit.IsCompletedSuccessfully && process.ExitCode != 0)
                throw new InvalidOperationException($"Native client exited {process.ExitCode}: {await output} {await errors}");
            return await command;
        }

        try
        {
            var echo = await NextCommand();
            Assert.Equal("pipeTestEcho", echo.Action);
            await server.SendCommandAsync(echo.Generation, new
            {
                version = 1,
                type = "command",
                action = "pipeTestReply",
                requestId = echo.RequestId,
                success = true
            });

            var publish = await NextCommand();
            Assert.Equal("pipeTestPublish", publish.Action);
            server.Publish(second);

            var disconnect = await NextCommand();
            Assert.Equal("pipeTestDisconnect", disconnect.Action);

            var done = await NextCommand();
            Assert.Equal("pipeTestDone", done.Action);

            await exit;
            var stdout = await output;
            var stderr = await errors;
            Assert.True(process.ExitCode == 0,
                $"native client exited {process.ExitCode}:{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
            Assert.Contains("NATIVE-PIPE-CLIENT OK", stdout);
            Assert.DoesNotContain("FAIL", stdout);
            Assert.DoesNotContain("FAIL", stderr);
            Console.WriteLine(stdout);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        Assert.True(connections.Count(entry => entry.Connected) >= 2,
            "the server must serve the initial and the rebuilt connection");
    }

    private static Process StartPeer(string path, params string[] arguments)
    {
        var info = new ProcessStartInfo(path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Cannot start the transport fixture.");
    }

    private static string NativeClientPath()
    {
        var configured = Environment.GetEnvironmentVariable("TBW_NATIVE_PIPE_CLIENT");
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "TaskBarWidgets", "Native", "Bin", "Tests",
                "NativePipeIntegrationClient.exe");
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        throw new InvalidOperationException(
            "NativePipeIntegrationClient.exe is missing; run TaskBarWidgets/Native/tests/run-native-tests.ps1 first.");
    }

    private static MediaFrame Frame(long revision, string current, MediaStyleFrame style, MediaCoverFrame cover) =>
        new(
            MediaProtocol.Version,
            "frame",
            MediaProtocol.RenderVersion,
            revision,
            "qq",
            true,
            true,
            false,
            "QQMUSIC|TITLE|ARTIST",
            new MediaLyricsFrame(current, "next", 0.25, 0, "QQMUSIC|TITLE|ARTIST", false, true,
                "", "", false, true, 0.5, "lyrics"),
            style,
            cover,
            new MediaBrowserFrame(false, "Title", "Artist", "qq", true, true, true, true),
            NativeMediaPayloadFactory.CreateSpectrumTuning(SpectrumTuningSettings.CreateDefault()),
            []);
}
