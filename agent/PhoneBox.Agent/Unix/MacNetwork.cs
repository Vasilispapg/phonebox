using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>64-bit macOS interface counters from the routing sysctl.</summary>
internal static class MacNetwork
{
    private const int MaxBufferBytes = 4 * 1024 * 1024;
    private static readonly int[] IfList2Mib = [4 /* CTL_NET */, 17 /* PF_ROUTE */, 0, 0, 6 /* NET_RT_IFLIST2 */, 0];
    private static readonly Lock _bufLock = new();
    private static byte[] _buf = new byte[32 * 1024];
    private static int _mediaSocket = -1;
    private static readonly byte[] _mediaRequest = new byte[44]; // struct ifmediareq

    internal static bool TryReadBytes(IReadOnlyList<string> chosen, out Dictionary<string, (long Rx, long Tx)> counters)
    {
        counters = [];
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            lock (_bufLock)
            {
                if (_mediaSocket < 0) _mediaSocket = socket(2 /* AF_INET */, 2 /* SOCK_DGRAM */, 0);
                if (_mediaSocket < 0) return false;
                nuint length = (nuint)_buf.Length;
                var result = sysctl(IfList2Mib, (uint)IfList2Mib.Length, _buf, ref length, IntPtr.Zero, 0);
                if (result == -1 && Marshal.GetLastPInvokeError() == 12 /* ENOMEM */)
                {
                    nuint needed = 0;
                    if (sysctl(IfList2Mib, (uint)IfList2Mib.Length, null, ref needed, IntPtr.Zero, 0) != 0 || needed == 0)
                        return false;
                    var basis = Math.Max((ulong)needed, (ulong)_buf.Length + 1);
                    var grown = basis + (basis + 3) / 4;
                    if (grown > MaxBufferBytes) return false;
                    _buf = new byte[(int)grown];
                    length = (nuint)_buf.Length;
                    result = sysctl(IfList2Mib, (uint)IfList2Mib.Length, _buf, ref length, IntPtr.Zero, 0);
                }
                if (result != 0 || length > (nuint)_buf.Length) return false;
                counters = ParseIfList2(_buf.AsSpan(0, (int)length), chosen, checkMedia: true);
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    internal static Dictionary<string, (long Rx, long Tx)> ParseIfList2(ReadOnlySpan<byte> buf, IReadOnlyList<string> chosen)
        => ParseIfList2(buf, chosen, checkMedia: false);

    private static Dictionary<string, (long Rx, long Tx)> ParseIfList2(
        ReadOnlySpan<byte> buf, IReadOnlyList<string> chosen, bool checkMedia)
    {
        var counters = new Dictionary<string, (long Rx, long Tx)>();
        var off = 0;
        while (off + 4 <= buf.Length)
        {
            var msglen = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(off, 2));
            if (msglen < 4 || off + msglen > buf.Length) break;
            try
            {
                if (buf[off + 3] != 18 /* RTM_IFINFO2 */ || msglen < 160) continue;
                var flags = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(off + 8, 4));
                if ((flags & 0x1) == 0) continue; // IFF_UP
                var addrs = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(off + 4, 4));
                if ((addrs & 0x10) == 0) continue; // RTA_IFP

                var end = off + msglen;
                var sa = off + 160;
                for (var bit = 1; bit < 0x10; bit <<= 1)
                {
                    if ((addrs & bit) == 0) continue;
                    if (sa >= end) { sa = end; break; }
                    var saLen = buf[sa];
                    sa += saLen == 0 ? 4 : (saLen + 3) & ~3;
                }
                if (sa + 8 > end || buf[sa + 1] != 18 /* AF_LINK */) continue;
                var nameLength = buf[sa + 5];
                if (sa + 8 + nameLength > end) continue;
                var name = Encoding.UTF8.GetString(buf.Slice(sa + 8, nameLength)).TrimEnd('\0');
                if (name.Length == 0) continue;
                var type = buf[off + 32] switch
                {
                    0x6 or 0x7 => NetworkInterfaceType.Ethernet,
                    0x47 => NetworkInterfaceType.Wireless80211,
                    0x18 => NetworkInterfaceType.Loopback,
                    _ => NetworkInterfaceType.Unknown,
                };
                if (!SystemMonitor.Counted(name, name, type, chosen, unixNames: true)) continue;
                // IFF_RUNNING remains set on inactive Mac interfaces. .NET checks SIOCGIFMEDIA for the real link;
                // pure parser tests use it as the closest flag-only proxy.
                if (checkMedia ? !HasLink(name, flags) : (flags & 0x40) == 0) continue;

                var rx = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(off + 96, 8));
                var tx = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(off + 104, 8));
                counters[name] = ((long)Math.Min(rx, (ulong)long.MaxValue), (long)Math.Min(tx, (ulong)long.MaxValue));
            }
            finally { off += msglen; }
        }
        return counters;
    }

    private static bool HasLink(string name, int flags)
    {
        Array.Clear(_mediaRequest);
        if (Encoding.UTF8.GetByteCount(name) >= 16) return false; // IFNAMSIZ includes NUL
        Encoding.UTF8.GetBytes(name, _mediaRequest);
        if (ioctl(_mediaSocket, 0xc02c6938, _mediaRequest) < 0) // SIOCGIFMEDIA
            return HasLinkFallback(Marshal.GetLastPInvokeError(), flags);
        var status = BinaryPrimitives.ReadInt32LittleEndian(_mediaRequest.AsSpan(24, 4));
        return (status & 0x1) != 0 && (status & 0x2) != 0; // IFM_AVALID | IFM_ACTIVE
    }

    internal static bool HasLinkFallback(int error, int flags) =>
        error is 22 /* EINVAL */ or 45 /* ENOTSUP */ or 102 /* EOPNOTSUPP */ && (flags & 0x40 /* IFF_RUNNING */) != 0;

    [DllImport("/usr/lib/libSystem.dylib", SetLastError = true)]
    private static extern int sysctl(int[] name, uint namelen, [Out] byte[]? oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);
    [DllImport("/usr/lib/libSystem.dylib", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    // The public ioctl is variadic and uses the Apple arm64 varargs ABI; the fixed syscall entry accepts this pointer directly.
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "__ioctl", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, [In, Out] byte[] arg);
}
