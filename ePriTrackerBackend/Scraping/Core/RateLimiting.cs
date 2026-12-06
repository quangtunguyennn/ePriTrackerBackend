using System.Net;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Ensures requests to the same platform start at least <see cref="MinInterval"/> apart (measured from request start).
    /// One instance per platform, shared by every HttpClient of that platform. MinInterval = 0 → no limit.
    /// Also remembers a pause asked for by the platform itself (Retry-After on 429/503): until it ends no request is sent.
    /// </summary>
    public sealed class MinIntervalGate
    {
        /// <summary>Longest pause honoured from one Retry-After: a longer value is capped so a mistake cannot stop a platform for hours.</summary>
        public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(15);

        private readonly TimeProvider _time;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;
        private long _pausedUntilTicks;   // UtcTicks; read/written with Interlocked

        public MinIntervalGate(TimeSpan minInterval, TimeProvider timeProvider = null)
        {
            MinInterval = minInterval < TimeSpan.Zero ? TimeSpan.Zero : minInterval;
            _time = timeProvider ?? TimeProvider.System;
        }

        public TimeSpan MinInterval { get; }

        public DateTimeOffset UtcNow => _time.GetUtcNow();

        /// <summary>The platform asked us to wait (Retry-After) and the wait is not over.</summary>
        public bool IsPaused(out DateTimeOffset until)
        {
            until = new DateTimeOffset(Interlocked.Read(ref _pausedUntilTicks), TimeSpan.Zero);
            return until > _time.GetUtcNow();
        }

        /// <summary>Stops sending until <paramref name="until"/> (capped at <see cref="MaxRetryAfter"/>; an earlier pause never shortens a longer one).</summary>
        public void PauseUntil(DateTimeOffset until)
        {
            var cap = _time.GetUtcNow() + MaxRetryAfter;
            long ticks = (until > cap ? cap : until).UtcTicks;
            long current;
            do
            {
                current = Interlocked.Read(ref _pausedUntilTicks);
                if (ticks <= current) return;
            } while (Interlocked.CompareExchange(ref _pausedUntilTicks, ticks, current) != current);
        }

        public async Task WaitTurnAsync(CancellationToken cancellationToken = default)
        {
            if (MinInterval == TimeSpan.Zero) return;

            await _lock.WaitAsync(cancellationToken);
            try
            {
                var wait = _nextAllowed - _time.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, cancellationToken);
                _nextAllowed = _time.GetUtcNow() + MinInterval;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    /// <summary>
    /// Added to a named HttpClient pipeline: waits for its turn before sending the request, and honours Retry-After.
    /// While the platform's pause is running, requests are answered at once with a local 429 (nothing is sent to the platform),
    /// so callers treat them like any other "blocked" answer (keep the old price, try again later).
    /// </summary>
    public sealed class RateLimitingHandler : DelegatingHandler
    {
        public const string PausedReason = "Paused by the platform's Retry-After – request not sent";

        private readonly MinIntervalGate _gate;
        private readonly IPlatformTrafficCounter _traffic;
        private readonly string _platform;

        /// <param name="traffic">Optional: counts the requests per platform for the Admin monitoring page.</param>
        public RateLimitingHandler(MinIntervalGate gate, IPlatformTrafficCounter traffic = null, string platform = null)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
            _traffic = traffic;
            _platform = platform;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_gate.IsPaused(out _))
            {
                _traffic?.RecordHeld(_platform);
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request, ReasonPhrase = PausedReason };
            }

            await _gate.WaitTurnAsync(cancellationToken);
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _traffic?.RecordResponse(_platform, null);   // no answer (network error, timeout)
                throw;
            }
            _traffic?.RecordResponse(_platform, response.StatusCode);

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                && RetryAfterUntil(response, _gate.UtcNow) is { } until)
            {
                _gate.PauseUntil(until);
                if (_gate.IsPaused(out var pausedUntil)) _traffic?.RecordRetryAfter(_platform, pausedUntil);
            }
            return response;
        }

        /// <summary>Retry-After as an absolute time: "120" (seconds) or an HTTP date. Null when missing or in the past.</summary>
        public static DateTimeOffset? RetryAfterUntil(HttpResponseMessage response, DateTimeOffset now)
        {
            var retryAfter = response.Headers.RetryAfter;
            DateTimeOffset? until = retryAfter?.Delta is { } delta ? now + delta : retryAfter?.Date;
            return until > now ? until : null;
        }
    }
}
