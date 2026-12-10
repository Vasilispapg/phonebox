using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Text;
using PhoneBox.Agent;
using Xunit;

public sealed class MacNetworkTests
{
    [Fact]
    public void ParserKeepsCountersAboveFourGibibytes()
    {
        const ulong rx = (ulong)uint.MaxValue + 123_456;
        const ulong tx = (ulong)uint.MaxValue + 654_321;
        var counters = MacNetwork.ParseIfList2(Message("en0", rx, tx), []);
        Assert.Equal(((long)rx, (long)tx), counters["en0"]);
    }

    [Fact]
    public void ParserCountsOnlyUpAndRunningInterfaces()
    {
        var data = Join(Message("en0", 1, 2, flags: 0x1), Message("en1", 3, 4, flags: 0),
            Message("en2", 5, 6, flags: 0x41));
        var counters = MacNetwork.ParseIfList2(data, []);
        Assert.Equal(["en2"], counters.Keys);
    }

    [Theory]
    [InlineData(22, 0x40, true)]
    [InlineData(45, 0x40, true)]
    [InlineData(102, 0x40, true)]
    [InlineData(22, 0, false)]
    [InlineData(5, 0x40, false)]
    public void UnsupportedMediaIoctlFallsBackToRunningFlag(int error, int flags, bool expected) =>
        Assert.Equal(expected, MacNetwork.HasLinkFallback(error, flags));

    [Fact]
    public void AutomaticChoiceFiltersMacVirtualAndNonEthernetInterfaces()
    {
        var data = Join(
            Message("en0", 1, 2), Message("awdl0", 1, 2, ifType: 0x47),
            Message("utun0", 1, 2, ifType: 0), Message("lo0", 1, 2, ifType: 0x18),
            Message("llw0", 1, 2, ifType: 0x47), Message("bridge0", 1, 2, ifType: 0));
        var counters = MacNetwork.ParseIfList2(data, []);
        Assert.Equal(["en0"], counters.Keys);
    }

    [Fact]
    public void UnixNameFilteringCanBeSelectedOnAnyTestPlatform()
    {
        Assert.False(SystemMonitor.Counted("awdl0", "awdl0", NetworkInterfaceType.Wireless80211, [], unixNames: true));
        Assert.True(SystemMonitor.Counted("awdl0", "awdl0", NetworkInterfaceType.Wireless80211, [], unixNames: false));
    }

    [Fact]
    public void ExplicitChoiceCanIncludeAUserSelectedTunnel()
    {
        var data = Join(Message("en1", 1, 2), Message("utun2", 3, 4, ifType: 0), Message("en0", 5, 6));
        var counters = MacNetwork.ParseIfList2(data, ["en1", "utun2"]);
        Assert.Equal(["en1", "utun2"], counters.Keys);
    }

    [Fact]
    public void NonIfInfoMessagesDoNotLoseAlignment()
    {
        var data = Join(Message("skip0", 1, 2, messageType: 5), Message("en0", 3, 4));
        var counters = MacNetwork.ParseIfList2(data, []);
        Assert.Equal((3L, 4L), counters["en0"]);
    }

    [Fact]
    public void ParserSkipsLowerSockaddrsBeforeTheInterfaceName()
    {
        var counters = MacNetwork.ParseIfList2(Message("en0", 7, 8, lowerAddrs: 0x3), []);
        Assert.Equal((7L, 8L), counters["en0"]);
    }

    [Fact]
    public void TruncatedAndCorruptMessagesStopSafely()
    {
        Assert.Empty(MacNetwork.ParseIfList2([3, 0, 0, 18], []));
        Assert.Empty(MacNetwork.ParseIfList2([200, 0, 0, 18, 0, 0], []));
        Assert.Empty(MacNetwork.ParseIfList2(Message("en0", 1, 2)[..^1], []));
    }

    [Fact]
    public void LiveMacCountersMatchNetworkInterface()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Assert.True(MacNetwork.TryReadBytes([], out var direct));
        var managed = new Dictionary<string, (long Rx, long Tx)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || !SystemMonitor.Counted(ni.Name, ni.Description, ni.NetworkInterfaceType, [])) continue;
            var stats = ni.GetIPStatistics();
            managed[ni.Name] = (stats.BytesReceived, stats.BytesSent);
        }

        Assert.Equal(managed.Keys.Order(), direct.Keys.Order());
        foreach (var (name, bytes) in direct)
        {
            var old = managed[name];
            Assert.InRange(Math.Abs(bytes.Rx - old.Rx), 0, 64L * 1024 * 1024);
            Assert.InRange(Math.Abs(bytes.Tx - old.Tx), 0, 64L * 1024 * 1024);
        }
    }

    private static byte[] Message(string name, ulong rx, ulong tx, int flags = 0x41, byte ifType = 0x6,
        byte messageType = 18, int lowerAddrs = 0)
    {
        var lowerCount = 0;
        for (var bit = 1; bit < 0x10; bit <<= 1)
            if ((lowerAddrs & bit) != 0) lowerCount++;
        var length = 160 + lowerCount * 4 + 20;
        var message = new byte[length];
        BinaryPrimitives.WriteUInt16LittleEndian(message, (ushort)length);
        message[3] = messageType;
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), 0x10 | lowerAddrs);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(8), flags);
        message[32] = ifType;
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(96), rx);
        BinaryPrimitives.WriteUInt64LittleEndian(message.AsSpan(104), tx);

        var sa = 160;
        for (var bit = 1; bit < 0x10; bit <<= 1)
        {
            if ((lowerAddrs & bit) == 0) continue;
            message[sa] = 4;
            sa += 4;
        }
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Assert.True(nameBytes.Length <= 12);
        message[sa] = 20;
        message[sa + 1] = 18; // AF_LINK
        message[sa + 5] = (byte)nameBytes.Length;
        nameBytes.CopyTo(message.AsSpan(sa + 8));
        return message;
    }

    private static byte[] Join(params byte[][] messages)
    {
        var result = new byte[messages.Sum(m => m.Length)];
        var offset = 0;
        foreach (var message in messages)
        {
            message.CopyTo(result, offset);
            offset += message.Length;
        }
        return result;
    }
}
