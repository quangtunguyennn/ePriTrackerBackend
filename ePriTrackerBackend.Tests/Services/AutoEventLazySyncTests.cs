using ePriTrackerBackend.Services.Events;
using Microsoft.Extensions.DependencyInjection;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>Sync of an auto-publishing platform started by users: one shared run, recent runs reused, own DI scope.</summary>
    public sealed class AutoEventLazySyncTests
    {
        /// <summary>Scoped like the real service; counts runs and the scopes they ran in, can be held open.</summary>
        private sealed class CountingSync : IAutoEventSyncService
        {
            private readonly Recorder _recorder;
            public CountingSync(Recorder recorder) => _recorder = recorder;

            public Task SyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public async Task<bool> SyncPlatformAsync(string platform, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _recorder.Runs);
                lock (_recorder.Instances) _recorder.Instances.Add(this);
                if (_recorder.Hold != null) await _recorder.Hold;
                _recorder.Status.Set(new AutoEventSyncStatus { Platform = platform, RunAt = DateTimeOffset.UtcNow, Success = _recorder.Succeeds });
                return _recorder.Succeeds;
            }
        }

        private sealed class Recorder
        {
            public int Runs;
            public readonly List<CountingSync> Instances = new();
            public Task? Hold;
            public bool Succeeds = true;
            public readonly AutoEventSyncStatusStore Status = new();
        }

        private readonly Recorder _recorder = new();
        private readonly AutoEventLazySync _lazy;

        public AutoEventLazySyncTests()
        {
            var services = new ServiceCollection();
            services.AddSingleton(_recorder);
            services.AddScoped<IAutoEventSyncService, CountingSync>();
            _lazy = new AutoEventLazySync(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _recorder.Status);
        }

        [Fact]
        public async Task ManyUsersAtOnce_OneSyncRun()
        {
            var release = new TaskCompletionSource();
            _recorder.Hold = release.Task;

            var calls = Enumerable.Range(0, 50).Select(_ => _lazy.EnsureSyncedAsync("CellphoneS")).ToList();
            release.SetResult();
            var results = await Task.WhenAll(calls);

            Assert.Equal(1, _recorder.Runs);              // old code: 50 full syncs one after another
            Assert.All(results, Assert.True);
        }

        [Fact]
        public async Task RecentSuccess_NotRepeated()
        {
            await _lazy.EnsureSyncedAsync("CellphoneS");
            await _lazy.EnsureSyncedAsync("CellphoneS");
            await _lazy.EnsureSyncedAsync("cellphones");  // platform names compared case-insensitively

            Assert.Equal(1, _recorder.Runs);
        }

        [Fact]
        public async Task RecentFailure_NotRetriedImmediately_ReportsFailure()
        {
            _recorder.Succeeds = false;

            Assert.False(await _lazy.EnsureSyncedAsync("HACOM"));
            Assert.False(await _lazy.EnsureSyncedAsync("HACOM"));

            Assert.Equal(1, _recorder.Runs);
        }

        [Fact]
        public async Task OldRun_SyncsAgain_DifferentPlatformsSeparately()
        {
            _recorder.Status.Set(new AutoEventSyncStatus { Platform = "GearVN", RunAt = DateTimeOffset.UtcNow.AddMinutes(-10), Success = true });

            await _lazy.EnsureSyncedAsync("GearVN");
            await _lazy.EnsureSyncedAsync("HACOM");

            Assert.Equal(2, _recorder.Runs);
        }

        [Fact]
        public async Task EachRun_UsesItsOwnScope()
        {
            await _lazy.EnsureSyncedAsync("GearVN");
            await _lazy.EnsureSyncedAsync("HACOM");

            Assert.Equal(2, _recorder.Instances.Distinct().Count()); // a new scoped service (own DbContext) per run, not the caller's
        }
    }
}
