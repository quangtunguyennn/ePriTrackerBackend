using System.Diagnostics;
using ePriTrackerBackend.Repositories;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Services.Monitoring
{
    /// <summary>
    /// Saturation signal: every few seconds reads CPU, memory, disk and the .NET thread pool queue; once a minute counts the
    /// crawl queue with one light query (only the next-check times of tracked products). Readings go to <see cref="SaturationMetrics"/>.
    /// A failed reading is logged and skipped – it never stops the application.
    /// </summary>
    public sealed class SaturationSampler : BackgroundService
    {
        private static readonly TimeSpan CrawlQueueEvery = TimeSpan.FromMinutes(1);

        private readonly SaturationMetrics _metrics;
        private readonly IServiceScopeFactory _scopes;
        private readonly GoldenSignalsOptions _options;
        private readonly ILogger<SaturationSampler> _logger;
        private readonly TimeProvider _time;

        private CpuTimes? _lastHostCpu;
        private TimeSpan? _lastProcessCpu;
        private long _lastSampleTimestamp;
        private DateTimeOffset? _lastCrawlQueueAt;

        public SaturationSampler(
            SaturationMetrics metrics,
            IServiceScopeFactory scopes,
            IOptions<GoldenSignalsOptions> options,
            ILogger<SaturationSampler> logger,
            TimeProvider timeProvider = null)
        {
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
            _options = options?.Value ?? new GoldenSignalsOptions();
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield(); // never hold up application start

            var period = TimeSpan.FromSeconds(Math.Clamp(_options.SampleIntervalSeconds, 5, 60));
            using var timer = new PeriodicTimer(period, _time);
            try
            {
                do
                {
                    await SampleOnceAsync(stoppingToken);
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutting down
            }
        }

        /// <summary>One round. Never throws, except to stop on shutdown.</summary>
        public async Task SampleOnceAsync(CancellationToken cancellationToken)
        {
            var now = _time.GetUtcNow();

            try
            {
                _metrics.Record(ReadSystem(now));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Golden signals: could not read CPU / memory figures");
            }

            // Once a minute (a second of slack so a timer tick that lands early is not skipped)
            if (_lastCrawlQueueAt is DateTimeOffset last && now - last < CrawlQueueEvery - TimeSpan.FromSeconds(1)) return;
            _lastCrawlQueueAt = now;

            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var schedule = await scope.ServiceProvider.GetRequiredService<IAdminRepository>().GetCrawlScheduleAsync(cancellationToken);
                _metrics.RecordCrawlQueue(CrawlQueue.Count(schedule, now));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Golden signals: could not count the crawl queue");
            }
        }

        private SystemSample ReadSystem(DateTimeOffset now)
        {
            using var process = Process.GetCurrentProcess();

            // Process CPU: CPU time used since the last reading, as a share of every core over that time (same 0–100 % as the host figure)
            long timestamp = Stopwatch.GetTimestamp();
            var processCpu = process.TotalProcessorTime;
            double? processCpuPercent = null;
            if (_lastProcessCpu is TimeSpan lastCpu && _lastSampleTimestamp != 0)
            {
                double wallMs = Stopwatch.GetElapsedTime(_lastSampleTimestamp, timestamp).TotalMilliseconds;
                if (wallMs > 0)
                    processCpuPercent = Math.Clamp((processCpu - lastCpu).TotalMilliseconds / (wallMs * Environment.ProcessorCount) * 100, 0, 100);
            }
            _lastProcessCpu = processCpu;
            _lastSampleTimestamp = timestamp;

            var hostCpu = HostStats.ReadCpuTimes();
            double? hostCpuPercent = HostStats.CpuPercent(_lastHostCpu, hostCpu);
            _lastHostCpu = hostCpu;

            var memory = HostStats.ReadMemory();
            var disk = HostStats.ReadDisk();

            return new SystemSample(
                now,
                hostCpuPercent,
                processCpuPercent,
                memory?.TotalBytes,
                memory?.UsedBytes,
                process.WorkingSet64,
                GC.GetTotalMemory(false),
                ThreadPool.PendingWorkItemCount,
                ThreadPool.ThreadCount,
                Environment.ProcessorCount,
                disk?.TotalBytes,
                disk?.FreeBytes);
        }
    }
}
