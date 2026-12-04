using System.Collections.Concurrent;

namespace ePriTrackerBackend.Services.Events
{
    /// <summary>Result of the latest sync run of one auto-publishing platform (shown on the Admin page).</summary>
    public sealed class AutoEventSyncStatus
    {
        public string Platform { get; init; }
        public DateTimeOffset RunAt { get; init; }
        public bool Success { get; init; }
        public long DurationMs { get; init; }

        /// <summary>Number of events returned by the platform (before filtering).</summary>
        public int EventsFound { get; init; }

        /// <summary>Number of events visible to users after this run (excluding events hidden by the Admin / suspicious data).</summary>
        public int EventsShown { get; init; }

        public int EventsRemoved { get; init; }
        public string Error { get; init; }
    }

    /// <summary>Keeps the latest sync result per platform – singleton, in memory only (lost when the server restarts).</summary>
    public interface IAutoEventSyncStatusStore
    {
        void Set(AutoEventSyncStatus status);
        AutoEventSyncStatus Get(string platform);
    }

    public sealed class AutoEventSyncStatusStore : IAutoEventSyncStatusStore
    {
        private readonly ConcurrentDictionary<string, AutoEventSyncStatus> _byPlatform = new(StringComparer.OrdinalIgnoreCase);

        public void Set(AutoEventSyncStatus status)
        {
            if (status?.Platform != null) _byPlatform[status.Platform] = status;
        }

        public AutoEventSyncStatus Get(string platform)
            => platform != null && _byPlatform.TryGetValue(platform, out var status) ? status : null;
    }
}
