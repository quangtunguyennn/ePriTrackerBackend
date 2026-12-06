using System.Threading.Channels;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Notification;

namespace ePriTrackerBackend.Services.Products
{
    /// <summary>A "track this link" request that needs the platform to be read first (new product / product flagged as removed).</summary>
    public sealed record TrackRequest(Guid UserId, string UserEmail, string ProductLink, string NormalizedLink, decimal? TargetPrice);

    public enum TrackEnqueueResult
    {
        Queued,
        /// <summary>The same user already queued the same link (double click) – nothing new was queued, the first request still runs.</summary>
        AlreadyQueued,
        /// <summary>The user already has <see cref="TrackRequestQueue.MaxPendingPerUser"/> requests waiting.</summary>
        TooManyPending
    }

    /// <summary>
    /// Track requests waiting for the platform to be read. The HTTP request returns at once (202) and does not hold a server thread
    /// while the platform answers (up to ~30 s with the Playwright fallback); <see cref="TrackRequestWorker"/> adds the product and
    /// sends a bell notification. One user can have at most <see cref="MaxPendingPerUser"/> requests waiting.
    /// State is in memory: requests still waiting when the server stops are lost (the user can add the link again).
    /// </summary>
    public sealed class TrackRequestQueue
    {
        public const int DefaultMaxPendingPerUser = 10;

        /// <param name="maxPendingPerUser">Requests one user may have waiting; <see cref="DefaultMaxPendingPerUser"/> unless configured
        /// ("Tracking:MaxPendingPerUser" – raised only by the load test run, which has few test accounts).</param>
        public TrackRequestQueue(int maxPendingPerUser = DefaultMaxPendingPerUser) => MaxPendingPerUser = Math.Max(1, maxPendingPerUser);

        public int MaxPendingPerUser { get; }

        private readonly Channel<TrackRequest> _channel = Channel.CreateUnbounded<TrackRequest>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _lock = new();
        private readonly HashSet<(Guid UserId, string Link)> _pending = new();
        private readonly Dictionary<Guid, int> _pendingPerUser = new();

        public TrackEnqueueResult TryEnqueue(TrackRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            lock (_lock)
            {
                if (_pending.Contains(Key(request))) return TrackEnqueueResult.AlreadyQueued;
                _pendingPerUser.TryGetValue(request.UserId, out int count);
                if (count >= MaxPendingPerUser) return TrackEnqueueResult.TooManyPending;

                _pending.Add(Key(request));
                _pendingPerUser[request.UserId] = count + 1;
                _channel.Writer.TryWrite(request); // unbounded: always succeeds; the per-user cap bounds the total
            }
            return TrackEnqueueResult.Queued;
        }

        /// <summary>For the worker: requests in arrival order.</summary>
        public IAsyncEnumerable<TrackRequest> ReadAllAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAllAsync(cancellationToken);

        /// <summary>For the worker: the request finished (added or failed) – the user may queue the link again.</summary>
        public void Done(TrackRequest request)
        {
            lock (_lock)
            {
                if (!_pending.Remove(Key(request))) return;
                if (_pendingPerUser.TryGetValue(request.UserId, out int count) && count > 1) _pendingPerUser[request.UserId] = count - 1;
                else _pendingPerUser.Remove(request.UserId);
            }
        }

        public int Count
        {
            get { lock (_lock) return _pending.Count; }
        }

        private static (Guid, string) Key(TrackRequest request) => (request.UserId, request.NormalizedLink);
    }

    /// <summary>
    /// Adds queued products, <see cref="MaxConcurrency"/> at a time. Each one goes through the normal add path
    /// (<see cref="IProductTrackingService.AddProductAsync"/>: one scrape per link, per-platform rate limits), then the user gets a bell
    /// notification – "added" or "could not add" – pushed over SignalR so the open page refreshes its list.
    /// </summary>
    public sealed class TrackRequestWorker : BackgroundService
    {
        public const int MaxConcurrency = 4;

        private readonly TrackRequestQueue _queue;
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<TrackRequestWorker> _logger;

        public TrackRequestWorker(TrackRequestQueue queue, IServiceScopeFactory scopes, ILogger<TrackRequestWorker> logger)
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
                await foreach (var request in _queue.ReadAllAsync(stoppingToken))
                {
                    await slots.WaitAsync(stoppingToken);
                    running.RemoveAll(t => t.IsCompleted);
                    running.Add(Task.Run(async () =>
                    {
                        try { await ProcessAsync(request); }
                        finally
                        {
                            _queue.Done(request);
                            slots.Release();
                        }
                    }, CancellationToken.None));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Server stopping
            }
            await Task.WhenAll(running);
        }

        /// <summary>Adds one product and notifies the user. Never throws: errors become a "could not add" notification.</summary>
        public async Task ProcessAsync(TrackRequest request)
        {
            using var scope = _scopes.CreateScope();
            var tracking = scope.ServiceProvider.GetRequiredService<IProductTrackingService>();
            var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            try
            {
                try
                {
                    var productId = await tracking.AddProductAsync(request.ProductLink, request.UserEmail, request.TargetPrice);
                    var product = await tracking.GetProductAsync(productId);
                    notifications.AddProductAddedNotification(request.UserId, product);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Could not add queued product {Url} for user {UserId}: {Message}", request.NormalizedLink, request.UserId, ex.Message);
                    unitOfWork.DiscardPendingChanges(); // nothing half-added is saved with the notification
                    notifications.AddProductAddFailedNotification(request.UserId, request.ProductLink, ReasonFor(ex));
                }

                await unitOfWork.SaveChangesAsync();
                await notifications.PublishPendingAsync();
            }
            catch (Exception ex)
            {
                // Saving the notification failed (database down...) – the product, if added, is already saved; the user sees it after a reload
                _logger.LogError(ex, "Could not save the track result notification for {Url}, user {UserId}", request.NormalizedLink, request.UserId);
            }
        }

        public static string ReasonFor(Exception ex)
            => ex.Message == ProductTrackingService.DelistedMessage ? ProductAddFailedReasons.Delisted : ProductAddFailedReasons.FetchFailed;
    }
}
