using System.Net;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Marks the requests made inside a block as started by a user who is waiting (adding a product, tracking a deal):
    /// <see cref="MinIntervalGate"/> lets them go before the requests of background jobs (price job, suggestions) waiting for the same platform.
    /// Flows with async calls (AsyncLocal), so it reaches the HttpClient handler without changing any method signature.
    /// </summary>
    public static class ScrapePriority
    {
        private static readonly AsyncLocal<bool> Current = new();

        public static bool IsUserFacing => Current.Value;

        /// <summary><c>using var _ = ScrapePriority.UserFacing();</c> – the previous value comes back on dispose.</summary>
        public static IDisposable UserFacing()
        {
            var previous = Current.Value;
            Current.Value = true;
            return new Restore(previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly bool _previous;
            public Restore(bool previous) => _previous = previous;
            public void Dispose() => Current.Value = _previous;
        }
    }

    /// <summary>
    /// Ensures requests to the same platform start at least <see cref="MinInterval"/> apart (measured from request start).
    /// One instance per platform, shared by every HttpClient of that platform. MinInterval = 0 → no limit.
    /// Waiting requests get their turn in arrival order, except that user-facing ones (<see cref="ScrapePriority"/>) go before
    /// background ones – a user adding a product does not wait behind hundreds of price-job requests.
    /// Also remembers a pause asked for by the platform itself (Retry-After on 429/503): until it ends no request is sent.
    /// </summary>
    public sealed class MinIntervalGate
    {
        /// <summary>Longest pause honoured from one Retry-After: a longer value is capped so a mistake cannot stop a platform for hours.</summary>
        public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(15);

        private readonly TimeProvider _time;
        private readonly object _sync = new();
        private bool _busy;
        private readonly Queue<TaskCompletionSource> _userFacing = new();
        private readonly Queue<TaskCompletionSource> _background = new();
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

            await AcquireAsync(ScrapePriority.IsUserFacing, cancellationToken);
            try
            {
                var wait = _nextAllowed - _time.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, cancellationToken);
                _nextAllowed = _time.GetUtcNow() + MinInterval;
            }
            finally
            {
                Release();
            }
        }

        /// <summary>Requests waiting for their turn (both queues; cancelled ones are dropped when reached).</summary>
        public int WaitingCount
        {
            get { lock (_sync) return _userFacing.Count + _background.Count; }
        }

        private async Task AcquireAsync(bool userFacing, CancellationToken cancellationToken)
        {
            TaskCompletionSource turn;
            lock (_sync)
            {
                if (!_busy)
                {
                    _busy = true;
                    return;
                }
                turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                (userFacing ? _userFacing : _background).Enqueue(turn);
            }

            // Cancelled while waiting: the entry stays queued but can no longer be completed, so Release skips it
            using (cancellationToken.Register(() => turn.TrySetCanceled(cancellationToken)))
            {
                await turn.Task;
            }
        }

        /// <summary>Hands the turn to the next waiter (user-facing first), or frees the gate.</summary>
        private void Release()
        {
            lock (_sync)
            {
                while (_userFacing.Count > 0 || _background.Count > 0)
                {
                    var next = _userFacing.Count > 0 ? _userFacing.Dequeue() : _background.Dequeue();
                    if (next.TrySetResult()) return; // the turn passes directly, _busy stays true
                }
                _busy = false;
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
