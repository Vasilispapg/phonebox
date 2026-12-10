using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

internal sealed record AppleAcceleratorReading(
    string RegistryId, string IoClass, string Model, double Util,
    double? AllocSystemMemoryBytes = null, double? InUseVidMemoryBytes = null,
    double? TemperatureC = null, double? TotalPowerW = null, double? FanSpeedPct = null,
    double? CoreClockMhz = null, double? MemClockMhz = null, double? FanSpeedRpm = null);

/// <summary>macOS IOAccelerator readings through IOKit, without starting ioreg every two seconds.</summary>
internal static class AppleGpu
{
    private const double Gb = 1024.0 * 1024 * 1024;
    private const uint Utf8 = 0x08000100; // kCFStringEncodingUTF8
    private static readonly nint SInt64 = 4, Float64 = 13;

    internal static bool TryReadAccelerators(out IReadOnlyList<AppleAcceleratorReading> readings)
    {
        readings = [];
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            if (!NativeKeys.Valid) return false;
            var matching = IOServiceMatching("IOAccelerator");
            if (matching == IntPtr.Zero) return false;

            uint iterator = 0;
            try
            {
                // IOServiceGetMatchingServices consumes matching, including on error.
                if (IOServiceGetMatchingServices(0, matching, out iterator) != 0) return false;
                var found = new List<AppleAcceleratorReading>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                uint entry;
                while ((entry = IOIteratorNext(iterator)) != 0)
                {
                    try
                    {
                        var id = IORegistryEntryGetRegistryEntryID(entry, out var registryId) == 0 ? $"0x{registryId:x}" : "";
                        var ioClass = ReadClass(entry);
                        var model = ReadStringProperty(entry, NativeKeys.Model);
                        var stats = IORegistryEntryCreateCFProperty(entry, NativeKeys.PerformanceStatistics, IntPtr.Zero, 0);
                        if (stats == IntPtr.Zero) continue;
                        try
                        {
                            if (CFGetTypeID(stats) != CFDictionaryGetTypeID()
                                || !TryNumber(stats, NativeKeys.DeviceUtilization, out var util)) continue;
                            if (id.Length > 0 && !ids.Add(id)) continue;
                            found.Add(new AppleAcceleratorReading(
                                id, ioClass, model, util,
                                Number(stats, NativeKeys.AllocSystemMemory), Number(stats, NativeKeys.InUseVidMemoryBytes),
                                Number(stats, NativeKeys.Temperature), Number(stats, NativeKeys.TotalPower),
                                Number(stats, NativeKeys.FanSpeedPct), Number(stats, NativeKeys.CoreClock),
                                Number(stats, NativeKeys.MemoryClock), Number(stats, NativeKeys.FanSpeedRpm)));
                        }
                        finally { CFRelease(stats); }
                    }
                    finally { IOObjectRelease(entry); }
                }
                readings = found;
                return true;
            }
            finally
            {
                if (iterator != 0) IOObjectRelease(iterator);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    internal static string OwnMemoryAccelerators(IReadOnlyList<AppleAcceleratorReading> readings) => string.Join(",", readings
        .Where(r => r.InUseVidMemoryBytes is not null)
        .Select(r => r.RegistryId.Length > 0 ? r.RegistryId : r.IoClass)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal));

    internal static List<GpuInfo> BuildAppleGpus(IReadOnlyList<AppleAcceleratorReading> readings, double totalMemoryBytes,
        IReadOnlyDictionary<string, SystemMonitor.MacPciGpu>? cards = null)
    {
        var gpus = new List<GpuInfo>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in readings)
        {
            if (r.RegistryId.Length > 0 && !ids.Add(r.RegistryId)) continue;
            if (r.InUseVidMemoryBytes is not { } vid)
            {
                gpus.Add(new GpuInfo(!string.IsNullOrEmpty(r.Model) ? r.Model : "Apple GPU", r.Util, null, null, null,
                    r.AllocSystemMemoryBytes is { } alloc ? Math.Round(alloc / Gb, 1) : null,
                    totalMemoryBytes > 0 ? Math.Round(totalMemoryBytes / Gb, 1) : null, null, null,
                    Vendor: "apple", Source: "ioreg", Integrated: true));
                continue;
            }

            var vendor = r.IoClass.StartsWith("AMD", StringComparison.Ordinal) ? "amd"
                : r.IoClass.StartsWith("Intel", StringComparison.Ordinal) ? "intel" : null;
            SystemMonitor.MacPciGpu? card = cards is not null && r.RegistryId.Length > 0
                && cards.TryGetValue(r.RegistryId, out var found) ? found : null;
            static double? Positive(double? value) => value is > 0 ? value : null;
            gpus.Add(new GpuInfo(card?.Name ?? (!string.IsNullOrEmpty(r.Model) ? r.Model : "GPU"), r.Util,
                Positive(r.TemperatureC), Positive(r.TotalPowerW), null, Math.Round(vid / Gb, 1),
                card is { } c ? Math.Round(c.Bytes / Gb, 1) : null, Positive(r.FanSpeedPct), Positive(r.CoreClockMhz),
                Vendor: vendor, Source: "ioreg", Integrated: vendor == "intel", MemClock: Positive(r.MemClockMhz),
                FanRpm: Positive(r.FanSpeedRpm)));
        }
        return gpus;
    }

    private static string ReadClass(uint entry)
    {
        var bytes = new byte[128]; // io_name_t
        if (IOObjectGetClass(entry, bytes) == 0) return CString(bytes);
        return ReadStringProperty(entry, NativeKeys.IoClass);
    }

    private static string ReadStringProperty(uint entry, IntPtr key)
    {
        var value = IORegistryEntryCreateCFProperty(entry, key, IntPtr.Zero, 0);
        if (value == IntPtr.Zero) return "";
        try
        {
            var type = CFGetTypeID(value);
            if (type == CFStringGetTypeID())
            {
                var capacity = CFStringGetMaximumSizeForEncoding(CFStringGetLength(value), Utf8);
                if (capacity < 0 || capacity >= int.MaxValue) return "";
                var bytes = new byte[(int)capacity + 1];
                return CFStringGetCString(value, bytes, bytes.Length, Utf8) ? CString(bytes) : "";
            }
            if (type != CFDataGetTypeID()) return "";
            var length = CFDataGetLength(value);
            if (length <= 0 || length > int.MaxValue) return "";
            var data = new byte[(int)length];
            var pointer = CFDataGetBytePtr(value);
            if (pointer == IntPtr.Zero) return "";
            Marshal.Copy(pointer, data, 0, data.Length);
            return CString(data);
        }
        finally { CFRelease(value); }
    }

    private static string CString(byte[] bytes)
    {
        var length = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, length < 0 ? bytes.Length : length);
    }

    private static double? Number(IntPtr dictionary, IntPtr key) =>
        TryNumber(dictionary, key, out var value) ? value : null;

    private static bool TryNumber(IntPtr dictionary, IntPtr key, out double result)
    {
        result = 0;
        var value = CFDictionaryGetValue(dictionary, key); // borrowed; do not release
        if (value == IntPtr.Zero || CFGetTypeID(value) != CFNumberGetTypeID()) return false;
        if (!CFNumberIsFloatType(value) && CFNumberGetInt64(value, SInt64, out var integer))
        {
            result = integer;
            return true;
        }
        return CFNumberGetDouble(value, Float64, out result);
    }

    private static class NativeKeys
    {
        internal static readonly IntPtr IoClass = Key("IOClass");
        internal static readonly IntPtr Model = Key("model");
        internal static readonly IntPtr PerformanceStatistics = Key("PerformanceStatistics");
        internal static readonly IntPtr DeviceUtilization = Key("Device Utilization %");
        internal static readonly IntPtr AllocSystemMemory = Key("Alloc system memory");
        internal static readonly IntPtr InUseVidMemoryBytes = Key("inUseVidMemoryBytes");
        internal static readonly IntPtr Temperature = Key("Temperature(C)");
        internal static readonly IntPtr TotalPower = Key("Total Power(W)");
        internal static readonly IntPtr FanSpeedPct = Key("Fan Speed(%)");
        internal static readonly IntPtr CoreClock = Key("Core Clock(MHz)");
        internal static readonly IntPtr MemoryClock = Key("Memory Clock(MHz)");
        internal static readonly IntPtr FanSpeedRpm = Key("Fan Speed(RPM)");
        internal static bool Valid => IoClass != IntPtr.Zero && Model != IntPtr.Zero && PerformanceStatistics != IntPtr.Zero
            && DeviceUtilization != IntPtr.Zero && AllocSystemMemory != IntPtr.Zero && InUseVidMemoryBytes != IntPtr.Zero
            && Temperature != IntPtr.Zero && TotalPower != IntPtr.Zero && FanSpeedPct != IntPtr.Zero
            && CoreClock != IntPtr.Zero && MemoryClock != IntPtr.Zero && FanSpeedRpm != IntPtr.Zero;

        private static IntPtr Key(string value) => CFStringCreateWithCString(IntPtr.Zero, value, Utf8);
    }

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(IOKit)] private static extern IntPtr IOServiceMatching(string name);
    [DllImport(IOKit)] private static extern int IOServiceGetMatchingServices(uint mainPort, IntPtr matching, out uint iterator);
    [DllImport(IOKit)] private static extern uint IOIteratorNext(uint iterator);
    [DllImport(IOKit)] private static extern int IOObjectRelease(uint obj);
    [DllImport(IOKit)] private static extern int IOObjectGetClass(uint obj, [Out] byte[] className);
    [DllImport(IOKit)] private static extern int IORegistryEntryGetRegistryEntryID(uint entry, out ulong entryId);
    [DllImport(IOKit)] private static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);

    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFDataGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFDictionaryGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
    [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFNumberIsFloatType(IntPtr number);
    [DllImport(CoreFoundation, EntryPoint = "CFNumberGetValue")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFNumberGetInt64(IntPtr number, nint type, out long value);
    [DllImport(CoreFoundation, EntryPoint = "CFNumberGetValue")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFNumberGetDouble(IntPtr number, nint type, out double value);
    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFStringGetCString(IntPtr value, [Out] byte[] buffer, nint bufferSize, uint encoding);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
    [DllImport(CoreFoundation)] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport(CoreFoundation)] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
}
