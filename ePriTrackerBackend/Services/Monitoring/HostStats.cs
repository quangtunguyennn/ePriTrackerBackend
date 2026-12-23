using System.Globalization;
using System.Runtime.InteropServices;

namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>Cumulative CPU time of the whole machine (any unit): the busy share is computed from two readings.</summary>
    public readonly record struct CpuTimes(ulong Busy, ulong Total);

    public readonly record struct MemoryUsage(long TotalBytes, long UsedBytes);

    public readonly record struct DiskUsage(long TotalBytes, long FreeBytes);

    /// <summary>
    /// CPU, memory and disk of the machine the backend runs on. On Linux it reads /proc, which inside the Docker container
    /// still describes the whole VPS (database and the crawler's Chromium included). On Windows (local development) it asks
    /// the kernel. Any other system, or a failed read, gives null and the dashboard shows "no data" for that figure.
    /// </summary>
    public static class HostStats
    {
        public static CpuTimes? ReadCpuTimes()
        {
            try
            {
                if (OperatingSystem.IsLinux()) return ParseProcStat(File.ReadAllText("/proc/stat"));
                if (OperatingSystem.IsWindows() && GetSystemTimes(out long idle, out long kernel, out long user))
                    return new CpuTimes((ulong)(kernel - idle + user), (ulong)(kernel + user)); // kernel time includes idle time
            }
            catch (Exception)
            {
                // No figure rather than a failed sample
            }

            return null;
        }

        public static MemoryUsage? ReadMemory()
        {
            try
            {
                if (OperatingSystem.IsLinux()) return ParseMemInfo(File.ReadAllText("/proc/meminfo"));
                if (OperatingSystem.IsWindows())
                {
                    var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                    if (GlobalMemoryStatusEx(ref status) && status.TotalPhys > 0)
                        return new MemoryUsage((long)status.TotalPhys, (long)(status.TotalPhys - status.AvailPhys));
                }
            }
            catch (Exception)
            {
                // No figure rather than a failed sample
            }

            return null;
        }

        /// <summary>The disk the application runs from ("/" in the container).</summary>
        public static DiskUsage? ReadDisk()
        {
            try
            {
                var root = Path.GetPathRoot(AppContext.BaseDirectory);
                if (string.IsNullOrEmpty(root)) return null;

                var drive = new DriveInfo(root);
                return drive.IsReady && drive.TotalSize > 0 ? new DiskUsage(drive.TotalSize, drive.AvailableFreeSpace) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Busy share (0–100) between two readings; null when one is missing or no time passed.</summary>
        public static double? CpuPercent(CpuTimes? previous, CpuTimes? current)
        {
            if (previous is not { } before || current is not { } now || now.Total <= before.Total) return null;

            double busy = now.Busy > before.Busy ? now.Busy - before.Busy : 0;
            return Math.Clamp(busy / (now.Total - before.Total) * 100, 0, 100);
        }

        /// <summary>
        /// The "cpu" line of /proc/stat: user nice system idle iowait irq softirq steal [guest guest_nice].
        /// Idle = idle + iowait. Guest time is already inside user/nice, so it is not added again.
        /// </summary>
        public static CpuTimes? ParseProcStat(string content)
        {
            if (string.IsNullOrEmpty(content)) return null;

            foreach (var line in content.Split('\n'))
            {
                if (!line.StartsWith("cpu ", StringComparison.Ordinal)) continue;

                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 5) return null; // needs at least user nice system idle

                ulong total = 0, idle = 0;
                for (int i = 1; i < fields.Length && i <= 8; i++)
                {
                    if (!ulong.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out ulong value)) return null;
                    total += value;
                    if (i is 4 or 5) idle += value;
                }

                return new CpuTimes(total - idle, total);
            }

            return null;
        }

        /// <summary>MemTotal and MemAvailable of /proc/meminfo (kB). Used = total − available (page cache can be freed, so it is not "used").</summary>
        public static MemoryUsage? ParseMemInfo(string content)
        {
            if (string.IsNullOrEmpty(content)) return null;

            long? totalKb = null, availableKb = null;
            foreach (var line in content.Split('\n'))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) totalKb = ParseKilobytes(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) availableKb = ParseKilobytes(line);
            }

            if (totalKb is not > 0 || availableKb is not >= 0) return null;

            long total = totalKb.Value * 1024;
            long used = Math.Clamp(totalKb.Value - availableKb.Value, 0, totalKb.Value) * 1024;
            return new MemoryUsage(total, used);
        }

        private static long? ParseKilobytes(string line)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); // "MemTotal:", "2014540", "kB"
            return fields.Length >= 2 && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long kb) ? kb : null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }
    }
}
