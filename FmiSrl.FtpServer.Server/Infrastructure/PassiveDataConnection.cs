using System.Net;
using System.Net.Sockets;
using FmiSrl.FtpServer.Server.Abstractions;
using Microsoft.Extensions.Logging;

namespace FmiSrl.FtpServer.Server.Infrastructure;

/// <summary>
/// An <see cref="IFtpDataConnection"/> that waits on a leased passive port and exposes the
/// accepted client socket as a <see cref="NetworkStream"/>.
/// </summary>
/// <remarks>
/// The connection gives up its port on its own if the client never dials in. A client that issues
/// PASV and then walks away — an aborted transfer, a dropped network, a half-open control
/// connection — would otherwise pin its port until the session is torn down, and a server whose
/// sessions are stuck that way exhausts the passive range without ever transferring a byte. The
/// watchdog is disarmed as soon as a client is accepted, so it never interrupts a slow transfer.
/// </remarks>
public sealed class PassiveDataConnection : IFtpDataConnection
{
    private const int AwaitingClient = 0;
    private const int ClientAccepted = 1;
    private const int Abandoned = 2;

    private readonly PassivePortLease _portLease;
    private readonly string _authorizedClientIp;
    private readonly TimeSpan _idleTimeout;
    private readonly CancellationTokenSource _acceptCts = new();
    private readonly ILogger? _logger;
    private readonly Timer? _idleWatchdog;
    private TcpClient? _acceptedClient;
    private NetworkStream? _networkStream;
    private int _acceptState = AwaitingClient;
    private int _disposed;

    /// <summary>
    /// Gets the port the data listener is bound to.
    /// </summary>
    /// <value>The local port as an <see cref="int"/>, to be advertised to the client in the 227 reply.</value>
    public int Port => _portLease.Port;

    /// <summary>
    /// Waits for the authorized client on an already-bound passive port.
    /// </summary>
    /// <param name="portLease">
    /// The <see cref="PassivePortLease"/> holding the started listener. This connection takes
    /// ownership of it and disposes it, releasing the port, when the transfer ends or is abandoned.
    /// </param>
    /// <param name="authorizedClientIp">The only client IP allowed to complete the data connection.</param>
    /// <param name="idleTimeout">
    /// How long to wait for the client's data connection before releasing the port. Use
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or any non-positive value, to wait indefinitely.
    /// </param>
    /// <param name="logger">An optional <see cref="ILogger"/> used to report abandoned connections.</param>
    public PassiveDataConnection(
        PassivePortLease portLease,
        string authorizedClientIp,
        TimeSpan idleTimeout,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(portLease);

        _portLease = portLease;
        _authorizedClientIp = authorizedClientIp;
        _idleTimeout = idleTimeout;
        _logger = logger;
        _idleWatchdog = StartIdleWatchdog(idleTimeout);
    }

    /// <inheritdoc/>
    /// <exception cref="TimeoutException">No client connected within the configured idle timeout.</exception>
    /// <exception cref="UnauthorizedAccessException">A host other than the authorized client connected.</exception>
    public async Task<Stream> GetStreamAsync()
    {
        _acceptedClient = await AcceptAuthorizedClientAsync().ConfigureAwait(false);
        _networkStream = _acceptedClient.GetStream();
        return _networkStream;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_idleWatchdog is not null)
        {
            await _idleWatchdog.DisposeAsync().ConfigureAwait(false);
        }

        await CancelPendingAcceptAsync().ConfigureAwait(false);

        if (_networkStream is not null)
        {
            try { await _networkStream.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }

        try { _acceptedClient?.Dispose(); } catch { /* best effort */ }

        _portLease.Dispose();
        _acceptCts.Dispose();
    }

    private Timer? StartIdleWatchdog(TimeSpan idleTimeout) =>
        idleTimeout <= TimeSpan.Zero
            ? null
            : new Timer(_ => AbandonUnusedPort(), state: null, idleTimeout, Timeout.InfiniteTimeSpan);

    private void AbandonUnusedPort()
    {
        if (Interlocked.CompareExchange(ref _acceptState, Abandoned, AwaitingClient) != AwaitingClient)
        {
            return;
        }

        _logger?.LogWarning(
            "No data connection was established on passive port {Port} within {IdleTimeout}; releasing the port",
            _portLease.Port,
            _idleTimeout);

        try { _acceptCts.Cancel(); } catch { /* best effort */ }
        _portLease.Dispose();
    }

    private async Task<TcpClient> AcceptAuthorizedClientAsync()
    {
        var client = await AcceptClientBeforeIdleTimeoutAsync().ConfigureAwait(false);
        var clientIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";

        if (AreIpAddressesEqual(clientIp, _authorizedClientIp))
        {
            return client;
        }

        client.Dispose();
        throw new UnauthorizedAccessException(
            $"Data connection from {clientIp} rejected. Expected {_authorizedClientIp}.");
    }

    private async Task<TcpClient> AcceptClientBeforeIdleTimeoutAsync()
    {
        try
        {
            var client = await _portLease.Listener.AcceptTcpClientAsync(_acceptCts.Token).ConfigureAwait(false);
            return DisarmWatchdogOrDiscard(client);
        }
        catch (Exception exception) when (IsAbandonedAccept(exception))
        {
            throw new TimeoutException(
                $"No data connection was established on passive port {_portLease.Port} within {_idleTimeout}.");
        }
    }

    private TcpClient DisarmWatchdogOrDiscard(TcpClient client)
    {
        if (Interlocked.CompareExchange(ref _acceptState, ClientAccepted, AwaitingClient) != AwaitingClient)
        {
            client.Dispose();
            throw new TimeoutException(
                $"The data connection on passive port {_portLease.Port} was abandoned before it could be used.");
        }

        _idleWatchdog?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return client;
    }

    private bool IsAbandonedAccept(Exception exception) =>
        exception is OperationCanceledException or ObjectDisposedException or SocketException
        && Volatile.Read(ref _acceptState) == Abandoned;

    private async Task CancelPendingAcceptAsync()
    {
        try
        {
            await _acceptCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Already cancelled or disposed; nothing left to unblock.
        }
    }

    private static bool AreIpAddressesEqual(string ip1, string ip2)
    {
        if (ip1 == ip2)
        {
            return true;
        }

        if (!IPAddress.TryParse(ip1, out var addr1) || !IPAddress.TryParse(ip2, out var addr2))
        {
            return false;
        }

        // Normalise IPv4-mapped IPv6 addresses so 127.0.0.1 matches ::ffff:127.0.0.1.
        return addr1.Equals(addr2) || addr1.MapToIPv6().Equals(addr2.MapToIPv6());
    }
}
