using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PhoneBox.Agent;
using Xunit;

public sealed class UnixSystemTests
{
    private readonly record struct MacSwapSample(
        string? Before, bool DirectRead, (double Used, double Total) Direct, string? After);

    [Fact]
    public void MacSwapUsageMatchesTheDarwinAbi() => Assert.Equal(32, Marshal.SizeOf<UnixSystem.XswUsage>());

    [Fact]
    public void MacUsedMemoryUsesInternalMinusPurgeablePlusWiredAndCompressed()
    {
        Assert.Equal((100d - 25 + 30 + 10) * 4096,
            UnixSystem.MacUsedMemoryBytes(100, 25, 90, 30, 10, 4096));
    }

    [Fact]
    public void MacUsedMemoryFallsBackToActiveWithoutInternalPages()
    {
        Assert.Equal((90d + 30 + 10) * 4096,
            UnixSystem.MacUsedMemoryBytes(0, 25, 90, 30, 10, 4096));
    }

    [Fact]
    public void MacUsedMemoryNeverSubtractsPurgeableBelowZero()
    {
        Assert.Equal((30d + 10) * 4096,
            UnixSystem.MacUsedMemoryBytes(20, 25, 90, 30, 10, 4096));
    }

    [Fact]
    public void MacUsedMemoryKeepsUnsignedPageCounts()
    {
        const uint pages = (uint)int.MaxValue + 10;
        Assert.Equal(((double)pages - 5 + 3 + 2) * 16_384,
            UnixSystem.MacUsedMemoryBytes(pages, 5, 1, 3, 2, 16_384));
    }

    [Fact]
    public void FiveBusyMacSwapBracketsWithWrongZeroDoNotPass()
    {
        var samples = Enumerable.Range(0, 5).Select(i => new MacSwapSample(
            $"total = 2048.00M used = {100 + i * 4}.00M", true, (0, 0),
            $"total = 2048.00M used = {102 + i * 4}.00M"));

        var failure = MacSwapFailure(samples);
        Assert.NotNull(failure);
        Assert.Contains("attempt 5", failure);
    }

    [Fact]
    public void MacSwapComparisonAcceptsRealZeroAndMovement()
    {
        const double mib = 1024 * 1024;
        Assert.Null(MacSwapFailure([new("total = 0.00M used = 0.00M", true, (0, 0),
            "total = 0.00M used = 0.00M")]));
        Assert.Null(MacSwapFailure([new("total = 2048.00M used = 100.00M", true, (102 * mib, 2048 * mib),
            "total = 2048.00M used = 104.00M")]));
    }

    [Fact]
    public void MacSwapComparisonAcceptsDecimalCommas()
    {
        const double mib = 1024 * 1024;
        const string sample = "total = 18432,00M  used = 17545,38M  free = 886,62M  (encrypted)";
        Assert.Null(MacSwapFailure([new(sample, true, (17545.38 * mib, 18432 * mib), sample)]));
    }

    [Fact]
    public void MacSwapComparisonRejectsMissingReads()
    {
        const string zero = "total = 0.00M used = 0.00M";
        Assert.Contains("native read failed", MacSwapFailure([new(zero, false, default, zero)]));
        Assert.Contains("before output missing or invalid", MacSwapFailure([new(null, true, default, zero)]));
        Assert.Contains("after output missing or invalid", MacSwapFailure([new(zero, true, default, "sysctl failed")]));
    }

    [Fact]
    public void LiveMacMemoryAndSwapMatchTheCommandLineFallbacks()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var memory = UnixSystem.Memory();
        var expectedTotal = double.Parse(Sh.Run("sysctl", "-n", "hw.memsize")!.Trim(), CultureInfo.InvariantCulture);
        var vm = Sh.Run("vm_stat")!;
        var page = double.Parse(Regex.Match(vm, @"page size of (\d+) bytes").Groups[1].Value, CultureInfo.InvariantCulture);
        double Pages(string name) => Regex.Match(vm, $@"{Regex.Escape(name)}:\s+(\d+)") is { Success: true } match
            ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var expectedUsed = UnixSystem.MacUsedMemoryBytes((uint)Pages("Anonymous pages"), (uint)Pages("Pages purgeable"),
            (uint)Pages("Pages active"), (uint)Pages("Pages wired down"), (uint)Pages("Pages occupied by compressor"), (ulong)page);

        Assert.Equal(expectedTotal, memory.Total);
        Assert.InRange(memory.Used, 0, memory.Total * 1.2);
        Assert.InRange(Math.Abs(memory.Used - expectedUsed), 0, 2d * 1024 * 1024 * 1024);

        var swap = UnixSystem.Swap();
        Assert.InRange(swap.Used, 0, swap.Total);
        IEnumerable<MacSwapSample> Samples()
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var before = Sh.Run("sysctl", "-n", "vm.swapusage");
                var directRead = UnixSystem.TryReadMacSwap(out var direct);
                yield return new(before, directRead, direct, Sh.Run("sysctl", "-n", "vm.swapusage"));
            }
        }
        var failure = MacSwapFailure(Samples());
        Assert.True(failure is null, failure);
    }

    private static string? MacSwapFailure(IEnumerable<MacSwapSample> samples)
    {
        const double tolerance = 1024 * 1024;
        var failures = new List<string>();
        var attempt = 0;
        foreach (var sample in samples)
        {
            attempt++;
            if (!sample.DirectRead)
            {
                failures.Add($"attempt {attempt}: native read failed");
                continue;
            }
            if (!TryParseMacSwapSample(sample.Before, out var before))
            {
                failures.Add($"attempt {attempt}: before output missing or invalid");
                continue;
            }
            if (!TryParseMacSwapSample(sample.After, out var after))
            {
                failures.Add($"attempt {attempt}: after output missing or invalid");
                continue;
            }
            if (!Valid(sample.Direct))
            {
                failures.Add($"attempt {attempt}: native value was invalid");
                continue;
            }
            if (Matches(sample.Direct.Used, before.Used, after.Used)
                && Matches(sample.Direct.Total, before.Total, after.Total))
                return null;
            failures.Add($"attempt {attempt}: native ({sample.Direct.Used}, {sample.Direct.Total}) was outside "
                + $"before ({before.Used}, {before.Total}) and after ({after.Used}, {after.Total})");
        }
        return failures.Count == 0 ? "no swap samples were collected"
            : $"no real swap sample matched after {attempt} attempts: {string.Join("; ", failures)}";

        static bool Valid((double Used, double Total) value) => double.IsFinite(value.Used)
            && double.IsFinite(value.Total) && value.Used >= 0 && value.Total >= value.Used;
        static bool Matches(double direct, double before, double after) => Math.Abs(before - after) <= tolerance
            ? Math.Abs(direct - before) <= tolerance
            : direct >= Math.Min(before, after) - tolerance && direct <= Math.Max(before, after) + tolerance;
    }

    private static bool TryParseMacSwapSample(string? text, out (double Used, double Total) swap)
    {
        swap = default;
        if (string.IsNullOrWhiteSpace(text)
            || !Regex.IsMatch(text, @"\btotal\s*=\s*\d+(?:[.,]\d+)?[KMGT]\b", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(text, @"\bused\s*=\s*\d+(?:[.,]\d+)?[KMGT]\b", RegexOptions.CultureInvariant))
            return false;
        swap = UnixSystem.ParseMacSwap(text);
        return double.IsFinite(swap.Used) && double.IsFinite(swap.Total)
            && swap.Used >= 0 && swap.Total >= swap.Used;
    }
}
