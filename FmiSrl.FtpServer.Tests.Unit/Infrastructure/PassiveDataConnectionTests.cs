using System.Net;
using System.Net.Sockets;
using FmiSrl.FtpServer.Server.Infrastructure;

namespace FmiSrl.FtpServer.Tests.Unit.Infrastructure;

public class PassiveDataConnectionTests
{
    private static readonly TimeSpan ShortIdleTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan GenerousIdleTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task When_no_client_connects_within_the_idle_timeout_should_return_the_port_to_the_pool()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        await using var sut = new PassiveDataConnection(pool.Bind(), "127.0.0.1", ShortIdleTimeout);
        var abandonedPort = sut.Port;

        //Act
        await WaitForPortReleaseAsync();

        //Assert
        using var reused = pool.Bind();
        Assert.Equal(abandonedPort, reused.Port);
    }

    [Fact]
    public async Task When_the_idle_timeout_elapses_should_fail_the_pending_accept_with_a_timeout()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        await using var sut = new PassiveDataConnection(pool.Bind(), "127.0.0.1", ShortIdleTimeout);

        //Act & Assert
        await Assert.ThrowsAsync<TimeoutException>(() => sut.GetStreamAsync());
    }

    [Fact]
    public async Task When_an_authorized_client_connects_should_expose_the_data_stream()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        await using var sut = new PassiveDataConnection(pool.Bind(), "127.0.0.1", GenerousIdleTimeout);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, sut.Port);

        //Act
        var stream = await sut.GetStreamAsync();

        //Assert
        Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task When_a_client_connects_before_the_timeout_should_keep_the_transfer_alive_afterwards()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        await using var sut = new PassiveDataConnection(pool.Bind(), "127.0.0.1", ShortIdleTimeout);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, sut.Port);
        var stream = await sut.GetStreamAsync();

        //Act
        await WaitForPortReleaseAsync();
        await stream.WriteAsync("ping"u8.ToArray());

        //Assert
        var received = new byte[4];
        await client.GetStream().ReadExactlyAsync(received);
        Assert.Equal("ping"u8.ToArray(), received);
    }

    [Fact]
    public async Task When_an_unauthorized_client_connects_should_reject_the_data_connection()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        await using var sut = new PassiveDataConnection(pool.Bind(), "10.11.12.13", GenerousIdleTimeout);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, sut.Port);

        //Act & Assert
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.GetStreamAsync());
    }

    [Fact]
    public async Task When_disposed_should_return_the_port_to_the_pool()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var pool = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        var sut = new PassiveDataConnection(pool.Bind(), "127.0.0.1", GenerousIdleTimeout);

        //Act
        await sut.DisposeAsync();
        await sut.DisposeAsync();

        //Assert
        using var reused = pool.Bind();
        Assert.Equal(minPort, reused.Port);
    }

    private static Task WaitForPortReleaseAsync() => Task.Delay(ShortIdleTimeout * 5);
}
