using System.Net;
using System.Net.NetworkInformation;
using FmiSrl.FtpServer.Server.Infrastructure;

namespace FmiSrl.FtpServer.Tests.Unit.Infrastructure;

public class PassivePortPoolTests
{
    [Fact]
    public void When_several_ports_are_leased_at_once_should_never_hand_out_the_same_port_twice()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(3);
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);

        //Act
        var leases = Enumerable.Range(0, 3).Select(_ => sut.Bind()).ToList();

        //Assert
        try
        {
            Assert.Equal(3, leases.Select(lease => lease.Port).Distinct().Count());
            Assert.All(leases, lease => Assert.InRange(lease.Port, minPort, maxPort));
        }
        finally
        {
            leases.ForEach(lease => lease.Dispose());
        }
    }

    [Fact]
    public void When_the_range_is_fully_leased_should_fall_back_to_an_ephemeral_port()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(2);
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        using var first = sut.Bind();
        using var second = sut.Bind();

        //Act
        using var overflow = sut.Bind();

        //Assert
        Assert.NotInRange(overflow.Port, minPort, maxPort);
    }

    [Fact]
    public void When_a_lease_is_disposed_should_return_its_port_to_the_range()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(2);
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        sut.Bind().Dispose();
        sut.Bind().Dispose();

        //Act
        using var first = sut.Bind();
        using var second = sut.Bind();

        //Assert
        Assert.InRange(first.Port, minPort, maxPort);
        Assert.InRange(second.Port, minPort, maxPort);
    }

    [Fact]
    public void When_a_port_was_just_released_should_prefer_a_different_port_for_the_next_lease()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(2);
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        int releasedPort;
        using (var first = sut.Bind())
        {
            releasedPort = first.Port;
        }

        //Act
        using var second = sut.Bind();

        //Assert
        Assert.NotEqual(releasedPort, second.Port);
    }

    [Fact]
    public void When_a_lease_is_disposed_twice_should_release_its_port_only_once()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(1);
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);
        var lease = sut.Bind();
        lease.Dispose();
        lease.Dispose();

        //Act
        using var reused = sut.Bind();
        using var overflow = sut.Bind();

        //Assert
        Assert.Equal(minPort, reused.Port);
        Assert.NotInRange(overflow.Port, minPort, maxPort);
    }

    [Fact]
    public void When_a_port_in_the_range_already_has_a_listener_should_skip_it()
    {
        //Arrange
        var (minPort, maxPort) = FreePortRange.Find(2);
        var occupyingPool = new PassivePortPool(IPAddress.Loopback, minPort, minPort);
        using var occupied = occupyingPool.Bind();
        var sut = new PassivePortPool(IPAddress.Loopback, minPort, maxPort);

        //Act
        using var lease = sut.Bind();

        //Assert
        Assert.NotEqual(occupied.Port, lease.Port);
    }

    [Fact]
    public void When_the_minimum_port_is_above_the_maximum_should_reject_the_range()
    {
        //Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new PassivePortPool(IPAddress.Loopback, 50100, 50000));
    }
}

/// <remarks>
/// The cursor only ever moves forward, so two test classes running in parallel are never handed
/// overlapping ranges. Without that, one class binding a port another class expected to be free
/// makes the pool fall back to an ephemeral port and the assertions fail for reasons that have
/// nothing to do with the code under test.
/// <para>
/// The search deliberately stays below Windows' default dynamic port range (49152-65535). Ports
/// handed out there by the operating system — to client sockets, and to the pool's own
/// ephemeral fallback — would otherwise land on a range a parallel test had already picked.
/// </para>
/// </remarks>
internal static class FreePortRange
{
    private const int LowestSearchPort = 21000;
    private const int HighestSearchPort = 30000;

    private static int _searchCursor = LowestSearchPort;

    internal static (int MinPort, int MaxPort) Find(int portCount)
    {
        var portsInUse = IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Select(endPoint => endPoint.Port)
            .ToHashSet();

        while (true)
        {
            var start = Interlocked.Add(ref _searchCursor, portCount) - portCount;
            if (start > HighestSearchPort - portCount)
            {
                throw new InvalidOperationException($"No free range of {portCount} ports is available for this test.");
            }

            if (Enumerable.Range(start, portCount).All(port => !portsInUse.Contains(port)))
            {
                return (start, start + portCount - 1);
            }
        }
    }
}
