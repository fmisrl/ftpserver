using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FmiSrl.FtpServer.Server.Abstractions;

namespace FmiSrl.FtpServer.Server.Infrastructure;

/// <summary>
/// Provides an implementation of <see cref="IFtpDataConnection"/> that listens for a passive
/// data connection using a plain <see cref="TcpListener"/> and exposes the accepted socket
/// as a <see cref="NetworkStream"/>. The name is retained for backwards compatibility.
/// </summary>
public class MikuPassiveDataConnection : IFtpDataConnection
{
    private readonly TcpListener _listener;
    private readonly string _authorizedClientIp;
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _acceptedClient;
    private NetworkStream? _networkStream;
    private bool _disposed;

    /// <summary>
    /// Gets the port the data listener is bound to.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MikuPassiveDataConnection"/> class and
    /// binds a listener on the first available port in the configured range.
    /// </summary>
    /// <param name="ip">The IP address to bind the data listener to.</param>
    /// <param name="minPort">Minimum port in the passive range.</param>
    /// <param name="maxPort">Maximum port in the passive range.</param>
    /// <param name="authorizedClientIp">The only client IP that may complete the data connection.</param>
    public MikuPassiveDataConnection(string ip, int minPort, int maxPort, string authorizedClientIp)
    {
        _authorizedClientIp = authorizedClientIp;
        var bindAddress = IPAddress.TryParse(ip, out var parsed) ? parsed : IPAddress.Any;

        _listener = BindInRange(bindAddress, minPort, maxPort);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Console.WriteLine($"[PASV-V2] TcpListener bound on {bindAddress}:{Port} (authorized={authorizedClientIp})");
    }

    private static TcpListener BindInRange(IPAddress address, int minPort, int maxPort)
    {
        // On Windows, a specific-IP listener (e.g. 127.0.0.1:port) shadows a wildcard
        // listener (0.0.0.0:port) for connections to that specific IP. `TcpListener.Start()`
        // still succeeds on the wildcard, but the client's connection is delivered to the
        // more-specific socket. Enumerate all active listeners and skip any port that
        // already has a binding on any IP.
        var busyPorts = new HashSet<int>(
            IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Select(ep => ep.Port));

        for (var port = minPort; port <= maxPort; port++)
        {
            if (busyPorts.Contains(port))
            {
                continue;
            }

            try
            {
                var listener = new TcpListener(address, port);
                listener.Start();
                return listener;
            }
            catch (SocketException)
            {
                // Port became busy between the enumeration and Start(); try the next.
            }
        }

        // Range exhausted — fall back to an ephemeral port.
        var fallback = new TcpListener(address, 0);
        fallback.Start();
        return fallback;
    }

    /// <inheritdoc/>
    public async Task<Stream> GetStreamAsync()
    {
        Console.WriteLine($"[PASV-V2] Awaiting client accept on port {Port}");
        _acceptedClient = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);

        var remoteEndpoint = (IPEndPoint?)_acceptedClient.Client.RemoteEndPoint;
        var clientIp = remoteEndpoint?.Address.ToString() ?? "";
        Console.WriteLine($"[PASV-V2] Accepted client from {clientIp} (port {Port}, authorized={_authorizedClientIp})");

        if (!AreIpAddressesEqual(clientIp, _authorizedClientIp))
        {
            Console.WriteLine($"[PASV-V2] REJECTED: {clientIp} != {_authorizedClientIp}");
            _acceptedClient.Close();
            _acceptedClient = null;
            throw new UnauthorizedAccessException(
                $"Data connection from {clientIp} rejected. Expected {_authorizedClientIp}.");
        }

        _networkStream = _acceptedClient.GetStream();
        Console.WriteLine($"[PASV-V2] NetworkStream ready (port {Port})");
        return _networkStream;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Console.WriteLine($"[PASV-V2] Disposing (port {Port})");

        try { _cts.Cancel(); } catch { /* best effort */ }

        if (_networkStream is not null)
        {
            try { await _networkStream.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }

        try { _acceptedClient?.Close(); } catch { /* best effort */ }
        try { _listener.Stop(); } catch { /* best effort */ }

        _cts.Dispose();
        Console.WriteLine($"[PASV-V2] Disposed (port {Port})");
    }

    private static bool AreIpAddressesEqual(string ip1, string ip2)
    {
        if (ip1 == ip2)
        {
            return true;
        }
        if (string.IsNullOrEmpty(ip1) || string.IsNullOrEmpty(ip2))
        {
            return false;
        }

        if (IPAddress.TryParse(ip1, out var addr1) && IPAddress.TryParse(ip2, out var addr2))
        {
            if (addr1.Equals(addr2))
            {
                return true;
            }

            // Normalize IPv4-mapped IPv6 addresses.
            return addr1.MapToIPv6().Equals(addr2.MapToIPv6());
        }

        return false;
    }
}
