namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Ensures requests to the same platform start at least <see cref="MinInterval"/> apart (measured from request start).
    /// One instance per platform, shared by every HttpClient of that platform. MinInterval = 0 → no limit.
    /// </summary>
    public sealed class MinIntervalGate
    {
        private readonly TimeProvider _time;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;

        public MinIntervalGate(TimeSpan minInterval, TimeProvider timeProvider = null)
        {
            MinInterval = minInterval < TimeSpan.Zero ? TimeSpan.Zero : minInterval;
            _time = timeProvider ?? TimeProvider.System;
        }

        public TimeSpan MinInterval { get; }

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

    /// <summary>Added to a named HttpClient pipeline: waits for its turn before sending the request.</summary>
    public sealed class RateLimitingHandler : DelegatingHandler
    {
        private readonly MinIntervalGate _gate;

        public RateLimitingHandler(MinIntervalGate gate)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _gate.WaitTurnAsync(cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
