using System.Collections.Concurrent;
using System.Net;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>What the app actually sent to one platform over HttpClient since the server started (Playwright pages are not included).</summary>
    public sealed class PlatformTrafficStats
    {
        /// <summary>Requests that really left the server.</summary>
        public long RequestsSent { get; init; }
        public long Succeeded { get; init; }
        /// <summary>403 / 429 answers – the platform refused us.</summary>
        public long Blocked { get; init; }
        /// <summary>404 / 410 answers – the page no longer exists.</summary>
        public long NotFound { get; init; }
        /// <summary>5xx answers or no answer at all (network error, timeout).</summary>
        public long Failed { get; init; }
        /// <summary>Requests NOT sent because the platform asked us to wait (Retry-After).</summary>
        public long HeldByRetryAfter { get; init; }
        /// <summary>The platform's own pause (Retry-After) ends at this time; null when not paused.</summary>
        public DateTimeOffset? RetryAfterUntil { get; init; }
    }

    /// <summary>Counts HttpClient traffic per platform (singleton, in memory, thread-safe). Fed by <see cref="RateLimitingHandler"/>.</summary>
    public interface IPlatformTrafficCounter
    {
        void RecordResponse(string platform, HttpStatusCode? status);
        void RecordHeld(string platform);
        void RecordRetryAfter(string platform, DateTimeOffset until);
        PlatformTrafficStats Get(string platform);
    }

    public sealed class PlatformTrafficCounter : IPlatformTrafficCounter
    {
        private sealed class Counters
        {
            public long Sent, Succeeded, Blocked, NotFound, Failed, Held;
            public long RetryAfterTicks;
        }

        private readonly ConcurrentDictionary<string, Counters> _byPlatform = new(StringComparer.OrdinalIgnoreCase);
        private readonly TimeProvider _time;

        public PlatformTrafficCounter(TimeProvider timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

        private Counters For(string platform) => _byPlatform.GetOrAdd(platform ?? "?", _ => new Counters());

        /// <param name="status">Null = no answer (network error, timeout).</param>
        public void RecordResponse(string platform, HttpStatusCode? status)
        {
            var c = For(platform);
            Interlocked.Increment(ref c.Sent);
            switch ((int?)status)
            {
                case >= 200 and < 400: Interlocked.Increment(ref c.Succeeded); break;
                case 403 or 429: Interlocked.Increment(ref c.Blocked); break;
                case 404 or 410: Interlocked.Increment(ref c.NotFound); break;
                default: Interlocked.Increment(ref c.Failed); break;
            }
        }

        public void RecordHeld(string platform) => Interlocked.Increment(ref For(platform).Held);

        public void RecordRetryAfter(string platform, DateTimeOffset until) => Interlocked.Exchange(ref For(platform).RetryAfterTicks, until.UtcTicks);

        public PlatformTrafficStats Get(string platform)
        {
            if (!_byPlatform.TryGetValue(platform ?? "?", out var c)) return new PlatformTrafficStats();
            var retryAfter = new DateTimeOffset(Interlocked.Read(ref c.RetryAfterTicks), TimeSpan.Zero);
            return new PlatformTrafficStats
            {
                RequestsSent = Interlocked.Read(ref c.Sent),
                Succeeded = Interlocked.Read(ref c.Succeeded),
                Blocked = Interlocked.Read(ref c.Blocked),
                NotFound = Interlocked.Read(ref c.NotFound),
                Failed = Interlocked.Read(ref c.Failed),
                HeldByRetryAfter = Interlocked.Read(ref c.Held),
                RetryAfterUntil = retryAfter > _time.GetUtcNow() ? retryAfter : null
            };
        }
    }
}
