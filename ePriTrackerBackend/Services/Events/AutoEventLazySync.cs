namespace ePriTrackerBackend.Services.Events
{
    /// <summary>
    /// Sync of an auto-publishing platform started by a USER request (signed-in user opens an event whose products are not
    /// cached yet, e.g. right after a server restart). Many users can do that at the same moment, so (singleton):
    /// - one sync per platform at a time – everyone waits for the same run instead of queueing one full sync each;
    /// - a run that succeeded within <see cref="RecentSuccess"/> (or failed within <see cref="RecentFailure"/>) is not repeated;
    /// - the sync runs in its own DI scope, so it can finish after the request that started it has stopped waiting.
    /// </summary>
    public interface IAutoEventLazySync
    {
        /// <returns>true when the platform's events are up to date (synced now or recently).</returns>
        Task<bool> EnsureSyncedAsync(string platform);
    }

    public sealed class AutoEventLazySync : IAutoEventLazySync
    {
        public static readonly TimeSpan RecentSuccess = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan RecentFailure = TimeSpan.FromSeconds(30);

        private readonly SingleFlight<string, bool> _flights = new(StringComparer.OrdinalIgnoreCase);
        private readonly IServiceScopeFactory _scopes;
        private readonly IAutoEventSyncStatusStore _status;
        private readonly TimeProvider _time;

        public AutoEventLazySync(IServiceScopeFactory scopes, IAutoEventSyncStatusStore status, TimeProvider timeProvider = null)
        {
            _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
            _status = status ?? throw new ArgumentNullException(nameof(status));
            _time = timeProvider ?? TimeProvider.System;
        }

        public Task<bool> EnsureSyncedAsync(string platform)
        {
            var last = _status.Get(platform);
            if (last != null)
            {
                var age = _time.GetUtcNow() - last.RunAt;
                if (age < (last.Success ? RecentSuccess : RecentFailure)) return Task.FromResult(last.Success);
            }

            return _flights.RunAsync(platform, async () =>
            {
                using var scope = _scopes.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<IAutoEventSyncService>();
                return await sync.SyncPlatformAsync(platform);
            });
        }
    }
}
