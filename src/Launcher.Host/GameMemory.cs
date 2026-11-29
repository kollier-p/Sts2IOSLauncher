using System.Runtime.InteropServices;
using Launcher.Core;

namespace Launcher.Host;

internal static class GameMemory
{
    internal const ulong MiB = 1024 * 1024;
    internal const ulong MenuHeadroom = 1024 * MiB;

    // xnu memorystatus_control commands and memory limit attributes.
    const uint GetMemlimitProperties = 8;
    const uint SetMemlimitProperties = 7;
    const uint SetJetsamTaskLimit = 6;
    const uint MemlimitAttrFatal = 1;

    // Physical memory left to iPadOS, SpringBoard, the GPU driver and other
    // processes. Smaller reserves give the game more room; when the whole system
    // runs short, iPadOS first ends background apps and daemons.
    static ulong SystemReserve(GameMemoryLimit mode) => mode switch
    {
        GameMemoryLimit.Extended => 512 * MiB,
        GameMemoryLimit.Maximum => 352 * MiB,
        _ => 768 * MiB
    };

    static ulong SharePercent(GameMemoryLimit mode) => mode switch
    {
        GameMemoryLimit.Extended => 90,
        GameMemoryLimit.Maximum => 95,
        _ => 85
    };

    internal static ulong? AvailableBytes() => OperatingSystem.IsIOS() ? AvailableProcessMemory() : null;

    internal static void Log(string stage)
    {
        var available = AvailableBytes();
        HostDiagnostics.Stage(available is ulong bytes ? $"{stage} (iPad process headroom {bytes / MiB} MiB)" : stage);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemlimitProperties
    {
        public int Active;
        public uint ActiveAttributes;
        public int Inactive;
        public uint InactiveAttributes;
        public uint Increase;
        public uint IncreaseBytes;
    }

    internal static uint TargetLimitMiB(ulong physicalBytes, GameMemoryLimit mode = GameMemoryLimit.Standard)
    {
        if (physicalBytes <= 1536 * MiB) return 0;
        ulong byReserve = physicalBytes - SystemReserve(mode);
        ulong byShare = physicalBytes / 100 * SharePercent(mode);
        return (uint)(Math.Min(byReserve, byShare) / MiB);
    }

    // The desktop game keeps far more textures resident than the default iPad
    // jetsam limit allows. TrollStore builds carry the memorystatus and
    // increased-memory-limit entitlements; other installs keep the default.
    internal static void RaiseProcessLimit(GameMemoryLimit mode = GameMemoryLimit.Standard)
    {
        if (!OperatingSystem.IsIOS()) return;
        try
        {
            ulong before = AvailableProcessMemory();
            int pid = Environment.ProcessId;
            var current = new MemlimitProperties();
            int read = MemorystatusControl(GetMemlimitProperties, pid, 0, ref current, (nuint)Marshal.SizeOf<MemlimitProperties>());
            int readError = read == 0 ? 0 : Marshal.GetLastPInvokeError();
            uint target = TargetLimitMiB(PhysicalMemory(), mode);
            string currentText = read == 0 ? $"{current.Active} MiB" : $"unknown (errno {readError})";
            if (target == 0 || (read == 0 && current.Active > 0 && current.Active == target))
            {
                HostDiagnostics.Stage($"iPad memory limit {currentText} ({mode}), headroom {before / MiB} MiB (no change needed)");
                return;
            }

            var wanted = new MemlimitProperties
            {
                Active = (int)target,
                ActiveAttributes = MemlimitAttrFatal,
                Inactive = (int)target,
                InactiveAttributes = MemlimitAttrFatal
            };
            int result = MemorystatusControl(SetMemlimitProperties, pid, 0, ref wanted, 16);
            int error = result == 0 ? 0 : Marshal.GetLastPInvokeError();
            if (result != 0)
            {
                var none = new MemlimitProperties();
                result = MemorystatusControl(SetJetsamTaskLimit, pid, target, ref none, 0);
                if (result != 0) error = Marshal.GetLastPInvokeError();
            }
            ulong after = AvailableProcessMemory();
            HostDiagnostics.Stage(result == 0
                ? $"set iPad memory limit from {currentText} to {target} MiB ({mode}, headroom {before / MiB} → {after / MiB} MiB)"
                : $"iPad memory limit stays {currentText}, headroom {after / MiB} MiB " +
                  $"(raise to {target} MiB refused, errno {error}; install the TrollStore build for a higher limit)");
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException)
        {
            HostDiagnostics.Error("raise iPad memory limit", error);
        }
    }

    internal static string DescribeLimit(GameMemoryLimit mode)
    {
        uint target = OperatingSystem.IsIOS() ? TargetLimitMiB(PhysicalMemory(), mode) : 0;
        return target == 0 ? mode.ToString() : $"{mode} ({target:N0} MB)";
    }

    static ulong PhysicalMemory()
    {
        ulong value = 0;
        nuint size = (nuint)sizeof(ulong);
        return SysctlByName("hw.memsize", ref value, ref size, 0, 0) == 0 ? value : 0;
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "os_proc_available_memory")]
    static extern nuint AvailableProcessMemory();

    [DllImport("libSystem.B.dylib", EntryPoint = "memorystatus_control", SetLastError = true)]
    static extern int MemorystatusControl(uint command, int pid, uint flags, ref MemlimitProperties buffer, nuint size);

    [DllImport("libSystem.B.dylib", EntryPoint = "sysctlbyname", SetLastError = true)]
    static extern int SysctlByName(string name, ref ulong value, ref nuint size, nint newValue, nuint newSize);
}
