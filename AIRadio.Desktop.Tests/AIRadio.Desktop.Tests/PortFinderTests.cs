using System.Net;
using System.Net.Sockets;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class PortFinderTests
{
    // 占一个临时端口，并确认它的下一个端口此刻是空的（抽到 65535 就重抽，免得越界）
    private static (TcpListener Listener, int Port) OccupyPortWithFreeNeighbour()
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (port >= 65535)
            {
                listener.Stop();
                continue;
            }
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, port + 1);
                probe.Start();
                probe.Stop();
                return (listener, port);
            }
            catch (SocketException)
            {
                listener.Stop();
            }
        }
    }

    [Fact]
    public void SkipsPortsThatCannotBeBound()
    {
        var (occupied, port) = OccupyPortWithFreeNeighbour();
        try
        {
            // 范围里只有「我占着的」与「下一个」两个候选
            Assert.Equal(port + 1, PortFinder.FindFirstFree(port, 2));
        }
        finally
        {
            occupied.Stop();
        }
    }

    [Fact]
    public void ReturnsZero_WhenNothingInRangeIsFree()
    {
        var (occupied, port) = OccupyPortWithFreeNeighbour();
        try
        {
            Assert.Equal(0, PortFinder.FindFirstFree(port, 1));
        }
        finally
        {
            occupied.Stop();
        }
    }
}
