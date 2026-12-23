using ePriTrackerBackend.Services.Monitoring;

namespace ePriTrackerBackend.Tests.Monitoring
{
    public class HostStatsTests
    {
        [Fact]
        public void ProcStat_ReadsTheCpuLine()
        {
            const string stat = "cpu  4705 150 1120 16250 520 10 30 5 7 0\n"
                              + "cpu0 2350 75 560 8125 260 5 15 2 3 0\n"
                              + "intr 123456 0 0\n";

            var times = HostStats.ParseProcStat(stat)!.Value;

            // user..steal = 22790 (guest is already inside user); idle + iowait = 16770
            Assert.Equal(22790UL, times.Total);
            Assert.Equal(6020UL, times.Busy);
        }

        [Fact]
        public void ProcStat_OldKernelWithFewerColumns_StillWorks()
        {
            var times = HostStats.ParseProcStat("cpu 100 0 50 850\n")!.Value;

            Assert.Equal(1000UL, times.Total);
            Assert.Equal(150UL, times.Busy);
        }

        [Theory]
        [InlineData("")]
        [InlineData("intr 1 2 3\n")]
        [InlineData("cpu  a b c d\n")]
        [InlineData("cpu  1 2\n")]
        public void ProcStat_Unreadable_GivesNull(string content) => Assert.Null(HostStats.ParseProcStat(content));

        [Fact]
        public void CpuPercent_IsTheBusyShareBetweenTwoReadings()
        {
            var before = new CpuTimes(Busy: 100, Total: 1_000);
            var after = new CpuTimes(Busy: 400, Total: 2_000);

            Assert.Equal(30, HostStats.CpuPercent(before, after)!.Value, 6);
        }

        [Fact]
        public void CpuPercent_NeedsTwoReadingsAndElapsedTime()
        {
            var reading = new CpuTimes(100, 1_000);

            Assert.Null(HostStats.CpuPercent(null, reading));     // first reading after start
            Assert.Null(HostStats.CpuPercent(reading, null));
            Assert.Null(HostStats.CpuPercent(reading, reading));  // no time passed
        }

        [Fact]
        public void MemInfo_UsedIsTotalMinusAvailable()
        {
            const string meminfo = "MemTotal:        2014540 kB\n"
                                 + "MemFree:          123456 kB\n"
                                 + "MemAvailable:     712340 kB\n"
                                 + "Buffers:           65432 kB\n";

            var memory = HostStats.ParseMemInfo(meminfo)!.Value;

            Assert.Equal(2014540L * 1024, memory.TotalBytes);
            Assert.Equal((2014540L - 712340L) * 1024, memory.UsedBytes); // free page cache is not "used"
        }

        [Fact]
        public void MemInfo_WithoutMemAvailable_GivesNull()
            => Assert.Null(HostStats.ParseMemInfo("MemTotal: 2014540 kB\nMemFree: 123456 kB\n"));

        [Fact]
        public void ReadersOnThisMachine_GiveSaneFigures()
        {
            var memory = HostStats.ReadMemory();
            var cpu = HostStats.ReadCpuTimes();
            var disk = HostStats.ReadDisk();

            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
            {
                Assert.NotNull(memory);
                Assert.InRange(memory!.Value.UsedBytes, 0, memory.Value.TotalBytes);
                Assert.NotNull(cpu);
                Assert.InRange(cpu!.Value.Busy, 0UL, cpu.Value.Total);
            }

            if (disk is DiskUsage d) Assert.InRange(d.FreeBytes, 0, d.TotalBytes);
        }
    }
}
