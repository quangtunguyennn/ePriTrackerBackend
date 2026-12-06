using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ePriTrackerBackend.Services.Suggestions
{
    /// <summary>
    /// Products whose suggestions are stale and should be refreshed in the background (the user already got the old ones).
    /// A product is queued at most once at a time; when the queue is full new requests are dropped (the next visit queues it again).
    /// </summary>
    public interface ISuggestionRefreshQueue
    {
        /// <returns>false when the product is already queued or the queue is full.</returns>
        bool Enqueue(Guid productId);
    }

    public sealed class SuggestionRefreshQueue : ISuggestionRefreshQueue
    {
        public const int Capacity = 500;

        private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(Capacity)
        {
            // Wait (not DropWrite): TryWrite then returns false when full. DropWrite would report success while discarding the item,
            // leaving the product marked as pending forever.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true
        });
        private readonly ConcurrentDictionary<Guid, byte> _pending = new();

        public bool Enqueue(Guid productId)
        {
            if (!_pending.TryAdd(productId, 0)) return false;
            if (_channel.Writer.TryWrite(productId)) return true;
            _pending.TryRemove(productId, out _);
            return false;
        }

        /// <summary>For the worker: products in arrival order.</summary>
        public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAllAsync(cancellationToken);

        /// <summary>For the worker: the product was processed and may be queued again.</summary>
        public void Done(Guid productId) => _pending.TryRemove(productId, out _);

        public int Count => _pending.Count;
    }

    /// <summary>
    /// Refreshes queued suggestions in the background, <see cref="MaxConcurrency"/> products at a time. Each refresh goes through
    /// the normal scraping path, so the per-platform rate limits, block pauses and the 20-minute search cache all apply.
    /// Errors are logged and never stop the worker.
    /// </summary>
    public sealed class SuggestionRefreshWorker : BackgroundService
    {
        public const int MaxConcurrency = 2;

        private readonly SuggestionRefreshQueue _queue;
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<SuggestionRefreshWorker> _logger;

        public SuggestionRefreshWorker(SuggestionRefreshQueue queue, IServiceScopeFactory scopes, ILogger<SuggestionRefreshWorker> logger)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var slots = new SemaphoreSlim(MaxConcurrency);
            var running = new List<Task>();
            try
            {
                await foreach (var productId in _queue.ReadAllAsync(stoppingToken))
                {
                    await slots.WaitAsync(stoppingToken);
                    running.RemoveAll(t => t.IsCompleted);
                    running.Add(Task.Run(async () =>
                    {
                        try { await RefreshAsync(productId); }
                        finally { slots.Release(); }
                    }, CancellationToken.None));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* server shutting down */ }

            await Task.WhenAll(running);
        }

        private async Task RefreshAsync(Guid productId)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ISuggestionService>().RefreshIfStaleAsync(productId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background suggestion refresh failed for product {ProductId}", productId);
            }
            finally
            {
                _queue.Done(productId);
            }
        }
    }
}
