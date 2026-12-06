using System.Collections.Concurrent;

namespace ePriTrackerBackend.Services
{
    /// <summary>
    /// Runs at most one piece of work per key at a time: callers that arrive while it runs wait for the same result
    /// (or the same error) instead of starting it again. Once it has finished the key is free, so the next call runs it anew.
    /// Used where many users can trigger the same slow, platform-calling work together (a new product link, an event sync).
    /// </summary>
    public sealed class SingleFlight<TKey, TResult>
    {
        private readonly ConcurrentDictionary<TKey, Lazy<Task<TResult>>> _running;

        public SingleFlight(IEqualityComparer<TKey> comparer = null)
        {
            _running = new ConcurrentDictionary<TKey, Lazy<Task<TResult>>>(comparer ?? EqualityComparer<TKey>.Default);
        }

        /// <summary>Number of keys with work in progress (for tests / monitoring).</summary>
        public int RunningCount => _running.Count;

        public Task<TResult> RunAsync(TKey key, Func<Task<TResult>> work)
        {
            Lazy<Task<TResult>> mine = null;
            mine = new Lazy<Task<TResult>>(async () =>
            {
                try
                {
                    return await work();
                }
                finally
                {
                    // Remove only our own entry (never one a later caller added after we finished)
                    _running.TryRemove(new KeyValuePair<TKey, Lazy<Task<TResult>>>(key, mine));
                }
            });

            return _running.GetOrAdd(key, mine).Value;
        }
    }
}
