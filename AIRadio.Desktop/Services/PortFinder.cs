using System;
using System.Net;
using System.Net.Sockets;

namespace AIRadio.Desktop.Services;

internal static class PortFinder
{
    /// <summary>
    /// 从 start 起找第一个能在回环地址上绑定成功的端口，找不到返回 0。
    /// 实际试绑一次而不是查监听表：监听表看不到刚被别的时间窗抢走的端口。
    /// </summary>
    public static int FindFirstFree(int start, int count)
    {
        for (var port = start; port < start + count; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
            }
        }

        return 0;
    }
}
