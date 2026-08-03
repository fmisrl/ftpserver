using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FmiSrl.FtpServer.Server.Abstractions;
using FmiSrl.FtpServer.Server.Infrastructure;
using Microsoft.Extensions.Logging;

namespace FmiSrl.FtpServer.Server.Commands;

/// <summary>
/// Implements the PASV (Passive Mode) command for data connections.
/// </summary>
public class PasvCommand : IFtpCommand
{
    /// <inheritdoc/>
    public string[] Verbs => ["PASV"];

    /// <inheritdoc/>
    public bool RequiresAuthentication => true;

    /// <inheritdoc/>
    public async Task ExecuteAsync(FtpCommandContext context)
    {
        await PrepareDataConnectionAsync(context);
    }

    private static async Task PrepareDataConnectionAsync(FtpCommandContext context)
    {
        await ReleasePreviousDataConnectionAsync(context);

        var dataConnection = await TryOpenDataConnectionAsync(context);
        if (dataConnection is null)
        {
            return;
        }

        context.Session.DataConnection = dataConnection;
        await SendPassiveModeResponseAsync(context, dataConnection.Port);
    }

    /// <remarks>
    /// The session's reference is cleared before the old connection is disposed, so a failure to
    /// release the previous port cannot leave the session pointing at a dead connection that every
    /// later transfer command would then try to use.
    /// </remarks>
    private static async Task ReleasePreviousDataConnectionAsync(FtpCommandContext context)
    {
        var previousConnection = context.Session.DataConnection;
        if (previousConnection is null)
        {
            return;
        }

        context.Session.DataConnection = null;

        try
        {
            await previousConnection.DisposeAsync();
        }
        catch (Exception exception)
        {
            context.Logger.LogWarning(exception, "Failed to release the previous passive data connection");
        }
    }

    private static async Task<PassiveDataConnection?> TryOpenDataConnectionAsync(FtpCommandContext context)
    {
        try
        {
            return OpenDataConnection(context);
        }
        catch (Exception exception)
        {
            context.Logger.LogError(exception, "Failed to open a passive data connection");
            await context.Session.SendResponseAsync(425, "Can't open data connection.");
            return null;
        }
    }

    private static PassiveDataConnection OpenDataConnection(FtpCommandContext context)
    {
        var configuration = context.Configuration;
        var pool = context.PassivePorts ?? new PassivePortPool(configuration, context.Logger);
        var clientIp = (context.Session.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";

        var portLease = pool.Bind();
        try
        {
            return new PassiveDataConnection(
                portLease,
                clientIp,
                configuration.PasvIdleTimeout,
                context.Logger);
        }
        catch
        {
            portLease.Dispose();
            throw;
        }
    }

    private static async Task SendPassiveModeResponseAsync(FtpCommandContext context, int port)
    {
        var localIp = GetLocalIpAddress(context.Session.RemoteEndPoint);

        var p1 = port / 256;
        var p2 = port % 256;

        await context.Session.SendResponseAsync(227, $"Entering Passive Mode ({localIp},{p1},{p2}).");
    }

    private static string GetLocalIpAddress(EndPoint remoteEndPoint)
    {
        try
        {
            return TryDetermineLocalIp(remoteEndPoint);
        }
        catch
        {
            return "127,0,0,1";
        }
    }

    private static string TryDetermineLocalIp(EndPoint remoteEndPoint)
    {
        if (remoteEndPoint is not IPEndPoint ipEndPoint)
        {
            return "127,0,0,1";
        }

        var clientIp = ipEndPoint.Address;
        if (clientIp.IsIPv4MappedToIPv6)
        {
            clientIp = clientIp.MapToIPv4();
        }

        if (IPAddress.IsLoopback(clientIp))
        {
            return "127,0,0,1";
        }

        IPAddress? fallbackIp = null;

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus is not OperationalStatus.Up ||
                networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var ipProperties = networkInterface.GetIPProperties();
            var hasGateway = ipProperties.GatewayAddresses.Count > 0;

            foreach (var ip in ipProperties.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                // Check if client is in the same subnet
                if (!ip.IPv4Mask.Equals(IPAddress.Any))
                {
                    if (IsInSameSubnet(clientIp, ip.Address, ip.IPv4Mask))
                    {
                        return ip.Address.ToString().Replace('.', ',');
                    }
                }

                // Set fallback if this interface has a gateway
                if (hasGateway && fallbackIp == null)
                {
                    fallbackIp = ip.Address;
                }
            }
        }

        // If no direct subnet match, use the fallback (interface with a gateway)
        if (fallbackIp != null)
        {
            return fallbackIp.ToString().Replace('.', ',');
        }

        // If still no match, just try to get the first active IPv4
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus == OperationalStatus.Up &&
                networkInterface.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            {
                var ip = networkInterface.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;

                if (ip != null)
                {
                    return ip.ToString().Replace('.', ',');
                }
            }
        }

        return "127,0,0,1";
    }

    private static bool IsInSameSubnet(IPAddress address1, IPAddress address2, IPAddress subnetMask)
    {
        var ip1Bytes = address1.GetAddressBytes();
        var ip2Bytes = address2.GetAddressBytes();
        var maskBytes = subnetMask.GetAddressBytes();

        if (ip1Bytes.Length != ip2Bytes.Length || ip1Bytes.Length != maskBytes.Length)
        {
            return false;
        }

        for (var i = 0; i < ip1Bytes.Length; i++)
        {
            if ((ip1Bytes[i] & maskBytes[i]) != (ip2Bytes[i] & maskBytes[i]))
            {
                return false;
            }
        }

        return true;
    }
}
