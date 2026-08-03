using System.Net.NetworkInformation;
using FluentFTP;
using FmiSrl.FtpServer.Server;
using FmiSrl.FtpServer.Server.Abstractions;
using FmiSrl.FtpServer.Server.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FmiSrl.FtpServer.Tests.Integration;

public class PassivePortExhaustionTests : IAsyncDisposable
{
    private const int PassivePortCount = 3;
    private const int TransferCount = 8;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(1);
    private static int _nextControlPort = 2200;
    private static int _nextPassivePort = 20000;

    private readonly Server.FtpServer _server;
    private readonly RecordingLogger<Server.FtpServer> _logger = new();
    private readonly string _rootPath;
    private readonly string _userRoot;
    private readonly int _controlPort;
    private readonly int _minPassivePort;
    private readonly int _maxPassivePort;

    public PassivePortExhaustionTests()
    {
        _controlPort = Interlocked.Increment(ref _nextControlPort);
        _rootPath = Path.Combine(Path.GetTempPath(), "FtpPasvTests_" + Guid.NewGuid().ToString("N"));
        _userRoot = Path.Combine(_rootPath, "test");
        Directory.CreateDirectory(_userRoot);

        (_minPassivePort, _maxPassivePort) = FindFreePortRange(PassivePortCount);

        var fileSystem = new PhysicalFileSystemProvider(
            Options.Create(new PhysicalFileSystemProviderOptions { RootDirectory = _rootPath }));

        var authenticator = new SimpleAuthenticationProvider(
            Options.Create(new SimpleAuthenticationProviderOptions { Username = "test", Password = "password" }));

        var serverOptions = Options.Create(new FtpServerConfigurationOptions
        {
            ListeningIp = "127.0.0.1",
            FtpPort = _controlPort,
            PasvMinPort = _minPassivePort,
            PasvMaxPort = _maxPassivePort,
            PasvIdleTimeout = IdleTimeout,
            ServerName = "PasvTestServer"
        });

        _server = new Server.FtpServer(
            fileSystem,
            authenticator,
            Enumerable.Empty<IFtpCommandMiddleware>(),
            Enumerable.Empty<IFtpServerEventHandler>(),
            serverOptions,
            _logger);
    }

    [Fact]
    public async Task When_more_transfers_run_than_the_range_has_ports_should_keep_reusing_the_range()
    {
        //Arrange
        const string content = "passive port reuse";
        await File.WriteAllTextAsync(Path.Combine(_userRoot, "sample.txt"), content);
        await _server.StartAsync();
        using var client = new AsyncFtpClient("127.0.0.1", "test", "password", _controlPort);
        await client.Connect();

        //Act
        for (var transfer = 0; transfer < TransferCount; transfer++)
        {
            var downloaded = await client.DownloadBytes("/sample.txt", CancellationToken.None);
            Assert.Equal(content, System.Text.Encoding.UTF8.GetString(downloaded!));
        }

        //Assert
        Assert.DoesNotContain(_logger.Warnings, warning => warning.Contains("exhausted", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task When_a_client_issues_pasv_without_transferring_should_release_the_port_on_disconnect()
    {
        //Arrange
        await _server.StartAsync();
        var client = new AsyncFtpClient("127.0.0.1", "test", "password", _controlPort);
        await client.Connect();

        //Act
        for (var attempt = 0; attempt < PassivePortCount * 2; attempt++)
        {
            await client.Execute("PASV");
        }

        await client.Disconnect();
        client.Dispose();

        //Assert
        Assert.DoesNotContain(_logger.Warnings, warning => warning.Contains("exhausted", StringComparison.OrdinalIgnoreCase));
    }

    /// <remarks>
    /// Clients that ask for a passive port and then never dial in are what actually drains the
    /// range in production: an aborted transfer or a dropped network leaves the session idle but
    /// still holding its port. Here every port in the range is pinned that way at once, so the
    /// last client can only be served from the range if the abandoned ports were reclaimed.
    /// </remarks>
    [Fact]
    public async Task When_every_port_is_pinned_by_idle_sessions_should_reclaim_them_for_the_next_client()
    {
        //Arrange
        await _server.StartAsync();
        var idleClients = new List<AsyncFtpClient>();

        foreach (var _ in Enumerable.Range(0, PassivePortCount))
        {
            var idleClient = new AsyncFtpClient("127.0.0.1", "test", "password", _controlPort);
            await idleClient.Connect();
            await idleClient.Execute("PASV");
            idleClients.Add(idleClient);
        }

        //Act
        await Task.Delay(IdleTimeout * 3);

        using var lateClient = new AsyncFtpClient("127.0.0.1", "test", "password", _controlPort);
        await lateClient.Connect();
        var reply = await lateClient.Execute("PASV");

        //Assert
        try
        {
            Assert.True(reply.Success, reply.ErrorMessage);
            Assert.InRange(ParseAdvertisedPort(reply.Message), _minPassivePort, _maxPassivePort);
            Assert.DoesNotContain(_logger.Warnings, warning => warning.Contains("exhausted", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var idleClient in idleClients)
            {
                idleClient.Dispose();
            }
        }
    }

    /// <summary>
    /// Reads the port out of a 227 reply of the form "Entering Passive Mode (h1,h2,h3,h4,p1,p2).".
    /// </summary>
    private static int ParseAdvertisedPort(string reply)
    {
        var start = reply.IndexOf('(');
        var end = reply.IndexOf(')');
        Assert.InRange(start, 0, int.MaxValue);
        Assert.InRange(end, start, int.MaxValue);

        var parts = reply[(start + 1)..end].Split(',');
        Assert.Equal(6, parts.Length);

        return int.Parse(parts[4]) * 256 + int.Parse(parts[5]);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync();

        try
        {
            Directory.Delete(_rootPath, true);
        }
        catch
        {
            // Ignore cleanup errors in tests
        }

        GC.SuppressFinalize(this);
    }

    /// <remarks>
    /// Stays below Windows' default dynamic port range (49152-65535) so that ports the operating
    /// system hands out to client sockets never collide with the range under test, and advances a
    /// shared cursor so tests running in parallel get disjoint ranges.
    /// </remarks>
    private static (int MinPort, int MaxPort) FindFreePortRange(int portCount)
    {
        var portsInUse = IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Select(endPoint => endPoint.Port)
            .ToHashSet();

        while (true)
        {
            var start = Interlocked.Add(ref _nextPassivePort, portCount) - portCount;
            if (start > 20900 - portCount)
            {
                throw new InvalidOperationException($"No free range of {portCount} ports is available for this test.");
            }

            if (Enumerable.Range(start, portCount).All(port => !portsInUse.Contains(port)))
            {
                return (start, start + portCount - 1);
            }
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return [.. _warnings];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning)
            {
                return;
            }

            lock (_gate)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }
}
