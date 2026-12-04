namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>Blocking state of one platform (shown on the Admin page).</summary>
    public sealed class PlatformBlockStatus
    {
        public string Platform { get; init; }

        /// <summary>Consecutive 403/429 responses from the platform (reset to 0 by one success).</summary>
        public int ConsecutiveBlocks { get; init; }

        /// <summary>Crawling is paused until this time; null = not paused.</summary>
        public DateTimeOffset? PausedUntil { get; init; }

        public DateTimeOffset? LastBlockedAt { get; init; }
        public string LastError { get; init; }
    }

    /// <summary>
    /// Tracks platforms that block automated requests (403/429) so the price job stops sending useless requests – continuing only
    /// extends the block and risks a permanent IP ban. Applies to every platform, keyed by name (IPlatformScraper.Platform).
    /// </summary>
    public interface IPlatformBlockTracker
    {
        /// <summary>Whether crawling of this platform is paused (until <paramref name="pausedUntil"/>).</summary>
        bool IsPaused(string platform, out DateTimeOffset pausedUntil);

        /// <summary>Records one block. Returns true when this block starts a pause.</summary>
        bool RecordBlocked(string platform, string error);

        /// <summary>The platform answered normally (404 included) → no longer blocked, counting restarts.</summary>
        void RecordSuccess(string platform);

        /// <summary>Current state; null when the platform has not blocked us recently.</summary>
        PlatformBlockStatus GetStatus(string platform);
    }

    /// <summary>
    /// Rule: <see cref="BlocksToPause"/> consecutive 403/429 → pause for <see cref="FirstPause"/>. When it expires the job retries once
    /// (one request); still blocked → pause again, doubling each time up to <see cref="MaxPause"/>. One success → back to normal.
    /// Kept in memory (singleton): restarting the server starts over.
    /// </summary>
    public sealed class PlatformBlockTracker : IPlatformBlockTracker
    {
        public const int BlocksToPause = 3;
        public static readonly TimeSpan FirstPause = TimeSpan.FromHours(1);
        public static readonly TimeSpan MaxPause = TimeSpan.FromHours(6);

        private sealed class State
        {
            public int ConsecutiveBlocks;
            public int Pauses;
            public DateTimeOffset? PausedUntil;
            public DateTimeOffset? LastBlockedAt;
            public string LastError;
        }

        private readonly Dictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private readonly TimeProvider _time;

        public PlatformBlockTracker(TimeProvider timeProvider = null)
        {
            _time = timeProvider ?? TimeProvider.System;
        }

        public bool IsPaused(string platform, out DateTimeOffset pausedUntil)
        {
            lock (_lock)
            {
                if (platform != null && _states.TryGetValue(platform, out var state) && state.PausedUntil is DateTimeOffset until && until > _time.GetUtcNow())
                {
                    pausedUntil = until;
                    return true;
                }
            }
            pausedUntil = default;
            return false;
        }

        public bool RecordBlocked(string platform, string error)
        {
            if (platform == null) return false;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                if (!_states.TryGetValue(platform, out var state)) _states[platform] = state = new State();

                state.ConsecutiveBlocks++;
                state.LastBlockedAt = now;
                state.LastError = error;

                // already paused (e.g. parallel requests in the same chunk were blocked too) → do not extend
                if (state.PausedUntil > now) return false;
                if (state.ConsecutiveBlocks < BlocksToPause) return false;

                double hours = Math.Min(MaxPause.TotalHours, FirstPause.TotalHours * Math.Pow(2, state.Pauses));
                state.PausedUntil = now.AddHours(hours);
                state.Pauses++;
                return true;
            }
        }

        public void RecordSuccess(string platform)
        {
            if (platform == null) return;
            lock (_lock) _states.Remove(platform);
        }

        public PlatformBlockStatus GetStatus(string platform)
        {
            if (platform == null) return null;
            lock (_lock)
            {
                if (!_states.TryGetValue(platform, out var state)) return null;
                var now = _time.GetUtcNow();
                return new PlatformBlockStatus
                {
                    Platform = platform,
                    ConsecutiveBlocks = state.ConsecutiveBlocks,
                    PausedUntil = state.PausedUntil > now ? state.PausedUntil : null,
                    LastBlockedAt = state.LastBlockedAt,
                    LastError = state.LastError
                };
            }
        }
    }
}
