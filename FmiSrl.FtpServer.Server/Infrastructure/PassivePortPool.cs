using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace FmiSrl.FtpServer.Server.Infrastructure;

/// <summary>
/// Hands out TCP listeners bound to the server's passive port range, and keeps track of which
/// ports are still in use so that two concurrent data connections are never given the same port.
/// </summary>
/// <remarks>
/// A single instance is meant to be shared by every session of one server; that shared bookkeeping
/// is what makes the range safe to use under concurrency.
/// <para>
/// Ports are handed out round-robin rather than lowest-first. A port that was just released is
/// therefore the last one to be tried again, which gives the operating system time to drain the
/// previous connection's <c>TIME_WAIT</c> state. Without that rotation a busy server keeps
/// retrying the same low port and reports the whole range as exhausted.
/// </para>
/// <para>
/// When every port in the range is taken the pool falls back to an operating-system assigned
/// ephemeral port and logs a warning. That keeps transfers working, but the port will usually sit
/// outside whatever range the firewall was configured for, so the warning is worth alerting on.
/// </para>
/// </remarks>
public sealed class PassivePortPool
{
    private readonly IPAddress _bindAddress;
    private readonly int _minPort;
    private readonly int _maxPort;
    private readonly ILogger? _logger;
    private readonly HashSet<int> _leasedPorts = [];
    private readonly Lock _gate = new();
    private int _rotationOffset;

    /// <summary>
    /// Creates a pool that binds passive listeners on <paramref name="bindAddress"/> within the
    /// inclusive range <paramref name="minPort"/>..<paramref name="maxPort"/>.
    /// </summary>
    /// <param name="bindAddress">The local <see cref="IPAddress"/> to bind data listeners to, typically <see cref="IPAddress.Any"/>.</param>
    /// <param name="minPort">
    /// The lowest port of the passive range, inclusive. Pass <c>0</c> to configure no range at all,
    /// in which case every listener is bound to an operating-system assigned ephemeral port.
    /// </param>
    /// <param name="maxPort">The highest port of the passive range, inclusive. Must not be lower than <paramref name="minPort"/>.</param>
    /// <param name="logger">An optional <see cref="ILogger"/> used to warn when the range is exhausted.</param>
    /// <exception cref="ArgumentOutOfRangeException">A port is outside 0..65535, or <paramref name="minPort"/> is greater than <paramref name="maxPort"/>.</exception>
    public PassivePortPool(
        IPAddress bindAddress,
        int minPort,
        int maxPort,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentOutOfRangeException.ThrowIfNegative(minPort);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPort, 65535);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minPort, maxPort);

        _bindAddress = bindAddress;
        _minPort = minPort;
        _maxPort = maxPort;
        _logger = logger;
    }

    /// <summary>
    /// Creates a pool from the server's <paramref name="configuration"/>.
    /// </summary>
    /// <param name="configuration">The <see cref="FtpServerConfigurationOptions"/> supplying the listening address and passive port range.</param>
    /// <param name="logger">An optional <see cref="ILogger"/> used to warn when the range is exhausted.</param>
    public PassivePortPool(FtpServerConfigurationOptions configuration, ILogger? logger = null)
        : this(
            ParseBindAddress(configuration),
            configuration.PasvMinPort,
            configuration.PasvMaxPort,
            logger)
    {
    }

    /// <summary>
    /// Binds a listener on a free port and reserves that port until the lease is disposed.
    /// </summary>
    /// <returns>
    /// A <see cref="PassivePortLease"/> owning the started listener. Disposing it stops the
    /// listener and returns the port to this pool.
    /// </returns>
    /// <exception cref="SocketException">No port could be bound, not even an ephemeral one.</exception>
    public PassivePortLease Bind()
    {
        if (!HasConfiguredRange)
        {
            return LeaseEphemeralPort();
        }

        var portsWithForeignListeners = GetPortsWithActiveListeners();

        foreach (var port in CandidatePortsInRotation())
        {
            var lease = TryLease(port, portsWithForeignListeners);
            if (lease is not null)
            {
                return lease;
            }
        }

        return LeaseEphemeralPortAfterExhaustion();
    }

    private bool HasConfiguredRange => _minPort > 0;

    internal void ReleasePort(int port)
    {
        lock (_gate)
        {
            _leasedPorts.Remove(port);
        }
    }

    private PassivePortLease? TryLease(int port, HashSet<int> portsWithForeignListeners)
    {
        if (portsWithForeignListeners.Contains(port) || !TryReservePort(port))
        {
            return null;
        }

        var listener = TryBindListener(port);
        if (listener is null)
        {
            ReleasePort(port);
            return null;
        }

        return new PassivePortLease(this, listener, port);
    }

    private bool TryReservePort(int port)
    {
        lock (_gate)
        {
            return _leasedPorts.Add(port);
        }
    }

    private IEnumerable<int> CandidatePortsInRotation()
    {
        var portCount = _maxPort - _minPort + 1;
        var start = NextRotationOffset(portCount);

        for (var offset = 0; offset < portCount; offset++)
        {
            yield return _minPort + (start + offset) % portCount;
        }
    }

    private int NextRotationOffset(int portCount)
    {
        lock (_gate)
        {
            var offset = _rotationOffset;
            _rotationOffset = (_rotationOffset + 1) % portCount;
            return offset;
        }
    }

    private PassivePortLease LeaseEphemeralPortAfterExhaustion()
    {
        var lease = LeaseEphemeralPort();

        _logger?.LogWarning(
            "Passive port range {MinPort}-{MaxPort} is exhausted; fell back to ephemeral port {Port}, " +
            "which is likely to be blocked by any firewall rule scoped to the configured range",
            _minPort, _maxPort, lease.Port);

        return lease;
    }

    private PassivePortLease LeaseEphemeralPort()
    {
        var listener = CreateListener(0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        return new PassivePortLease(pool: null, listener, port);
    }

    private TcpListener? TryBindListener(int port)
    {
        var listener = CreateListener(port);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException)
        {
            listener.Dispose();
            return null;
        }
    }

    private TcpListener CreateListener(int port)
    {
        var listener = new TcpListener(_bindAddress, port);
        if (ShouldReuseTimeWaitPorts)
        {
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }

        return listener;
    }

    /// <remarks>
    /// Every completed download leaves its passive port in <c>TIME_WAIT</c>, because the server is
    /// the side that closes the data connection. On Linux and macOS a fresh listener cannot bind
    /// such a port without <c>SO_REUSEADDR</c>, which would cap a range at roughly one transfer per
    /// port per <c>TIME_WAIT</c> interval; there the flag only relaxes <c>TIME_WAIT</c> and cannot
    /// displace a live listener, so it is safe to set. Windows needs no flag — a listener binds
    /// over <c>TIME_WAIT</c> connections already — and there <c>SO_REUSEADDR</c> would additionally
    /// let another process bind over a port we own, so it is deliberately left off.
    /// </remarks>
    private static bool ShouldReuseTimeWaitPorts => !OperatingSystem.IsWindows();

    /// <remarks>
    /// On Windows a listener bound to a specific IP (for example 127.0.0.1:50000) shadows a
    /// wildcard listener (0.0.0.0:50000) for traffic to that IP: our <c>Start()</c> succeeds but
    /// the client's connection is delivered to the more specific socket. Skipping every port that
    /// already has a listener on any address avoids silently binding a port we would never be
    /// handed connections on. It also stops <c>SO_REUSEADDR</c> from letting us bind on top of a
    /// listener that another process legitimately owns.
    /// </remarks>
    private static HashSet<int> GetPortsWithActiveListeners() =>
    [
        .. IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Select(endPoint => endPoint.Port)
    ];

    private static IPAddress ParseBindAddress(FtpServerConfigurationOptions configuration) =>
        IPAddress.TryParse(configuration.ListeningIp, out var address) ? address : IPAddress.Any;
}
