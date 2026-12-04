using ePriTrackerBackend.Services.Events;

namespace ePriTrackerBackend.Services
{
    /// <summary>
    /// Entry point of the Hangfire job "refresh-event-cache-job". Keep the name/namespace because Hangfire stores type names in the DB;
    /// all business logic lives in <see cref="IEventService"/>.
    /// </summary>
    public class EventCacheService : IEventCacheService
    {
        private readonly IEventService _eventService;

        public EventCacheService(IEventService eventService)
        {
            _eventService = eventService;
        }

        public Task RefreshLiveEventProductsCacheAsync() => _eventService.RefreshAllLiveProductsCacheAsync();
    }
}
