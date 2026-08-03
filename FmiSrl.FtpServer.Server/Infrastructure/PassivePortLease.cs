using System.Net.Sockets;

namespace FmiSrl.FtpServer.Server.Infrastructure;

/// <summary>
/// Owns a started <see cref="TcpListener"/> together with the passive port it occupies, and gives
/// that port back to the <see cref="PassivePortPool"/> it came from once disposed.
/// </summary>
/// <remarks>
/// Tying the port's reservation to the listener's lifetime is what keeps the range from draining:
/// there is exactly one place that releases a port, and it runs whether the data transfer
/// succeeded, failed, or was never started at all. Disposing more than once is safe.
/// </remarks>
public sealed class PassivePortLease : IDisposable
{
    private readonly PassivePortPool? _pool;
    private int _disposed;

    internal PassivePortLease(PassivePortPool? pool, TcpListener listener, int port)
    {
        _pool = pool;
        Listener = listener;
        Port = port;
    }

    /// <summary>
    /// Gets the started listener accepting the client's data connection.
    /// </summary>
    /// <value>The bound <see cref="TcpListener"/>. Do not stop or dispose it directly; dispose the lease instead.</value>
    public TcpListener Listener { get; }

    /// <summary>
    /// Gets the port the listener is bound to, as advertised to the client in the 227 reply.
    /// </summary>
    /// <value>The local port as an <see cref="int"/>.</value>
    public int Port { get; }

    /// <summary>
    /// Stops the listener and returns the port to the pool it was leased from.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            Listener.Dispose();
        }
        catch (SocketException)
        {
            // The socket is already unusable; the port is released either way.
        }

        _pool?.ReleasePort(Port);
    }
}
