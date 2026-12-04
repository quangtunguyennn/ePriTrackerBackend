namespace ePriTrackerBackend.Services.Notification
{
    /// <summary>
    /// Tells the user's browser "your notifications just changed" (new / just read) – the browser calls the API to reload them.
    /// Only a signal is sent, never the content: the content is always read through the API with permission checks.
    /// </summary>
    public interface INotificationPublisher
    {
        Task NotifyChangedAsync(IReadOnlyCollection<Guid> userIds);
    }

    /// <summary>Pushes nothing – for tests / places that do not need realtime.</summary>
    public sealed class NullNotificationPublisher : INotificationPublisher
    {
        public static readonly NullNotificationPublisher Instance = new();
        private NullNotificationPublisher() { }
        public Task NotifyChangedAsync(IReadOnlyCollection<Guid> userIds) => Task.CompletedTask;
    }
}
