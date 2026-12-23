using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal static class NetworkCheck
{
    private const int OwnerPidAll = 5;
    private const uint InsufficientBuffer = 122;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sort,
        AddressFamily family, int tableClass, uint reserved);

    // Windows MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID both end in dwOwningPid.
    private static bool HasTcp(int pid, AddressFamily family)
    {
        int size = 0;
        byte[]? rows = null;
        while (true)
        {
            uint code = GetExtendedTcpTable(rows, ref size, false, family, OwnerPidAll, 0);
            if (code == InsufficientBuffer) { rows = new byte[size]; continue; }
            if (code != 0) throw new Win32Exception((int)code);
            break;
        }

        var rowSize = family == AddressFamily.InterNetwork ? 24 : 56;
        int count = BitConverter.ToInt32(rows!, 0);
        for (int i = 1; i <= count; i++)
            if (BitConverter.ToInt32(rows!, i * rowSize) == pid) return true;
        return false;
    }

    public static void RequireOffline(int pid)
    {
        foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            if (ip == IPAddress.IPv6Loopback && !Socket.OSSupportsIPv6) continue;
            using var probe = new TcpListener(ip, 0);
            probe.Start();
            if (!HasTcp(Environment.ProcessId, ip.AddressFamily))
                throw new InvalidOperationException("Socket check failed to detect the harness loopback listener.");
            if (HasTcp(pid, ip.AddressFamily))
                throw new InvalidOperationException("Desktop owns an unexpected TCP connection or listener.");
        }
    }
}
