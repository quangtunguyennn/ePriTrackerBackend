using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace ePriTrackerBackend.Repositories
{
    /// <summary>
    /// Access to the Event and EventProduct tables. (The old EventRepository was really a scraper – moved to TikiScraper.)
    /// </summary>
    public interface IEventRepository
    {
        /// <summary>Every event of one platform (tracked so it can be updated/deleted).</summary>
        Task<List<Event>> GetByPlatformAsync(string platform);
        Task<List<Event>> GetByPlatformNewestFirstAsync(string platform);

        /// <summary>Visible events of every platform, newest first. Expiry (EndsAt) is filtered in the service layer.</summary>
        Task<List<Event>> GetPublishedNewestFirstAsync();
        Task<List<Event>> GetCreatedBeforeAsync(DateTime createdBeforeUtc, string platform);
        Task<Event> FindByIdAsync(Guid eventId);
        Task<Event> FindByTitleOrLinkAsync(string title, string eventLink, string platform);

        /// <summary>First event whose link contains the campaign code (case-insensitive).</summary>
        Task<Event> FindByLinkContainingAsync(string campaignCode);

        void Add(Event evt);
        void Remove(Event evt);
        void RemoveRange(IEnumerable<Event> events);

        Task<bool> HasProductAsync(Guid eventId, Guid productId);
        void AddProduct(EventProduct eventProduct);
    }

    public class EventRepository : IEventRepository
    {
        private readonly ePriTrackerContext _context;

        public EventRepository(ePriTrackerContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public Task<List<Event>> GetByPlatformAsync(string platform)
            => _context.Event.Where(e => e.Platform == platform).ToListAsync();

        public Task<List<Event>> GetByPlatformNewestFirstAsync(string platform)
            => _context.Event.Where(e => e.Platform == platform).OrderByDescending(e => e.CreatedAt).ToListAsync();

        public Task<List<Event>> GetPublishedNewestFirstAsync()
            => _context.Event.Where(e => e.IsPublished == true).OrderByDescending(e => e.CreatedAt).ToListAsync();

        public Task<List<Event>> GetCreatedBeforeAsync(DateTime createdBeforeUtc, string platform)
            => _context.Event.Where(e => e.Platform == platform && e.CreatedAt < createdBeforeUtc).ToListAsync();

        public async Task<Event> FindByIdAsync(Guid eventId) => await _context.Event.FindAsync(eventId);

        public Task<Event> FindByTitleOrLinkAsync(string title, string eventLink, string platform)
            => _context.Event.FirstOrDefaultAsync(e => e.Platform == platform && (e.Title == title || e.EventLink == eventLink));

        public Task<Event> FindByLinkContainingAsync(string campaignCode)
            => _context.Event.FirstOrDefaultAsync(e => e.EventLink.ToLower().Contains(campaignCode));

        public void Add(Event evt) => _context.Event.Add(evt);

        public void Remove(Event evt) => _context.Event.Remove(evt);

        public void RemoveRange(IEnumerable<Event> events) => _context.Event.RemoveRange(events);

        public Task<bool> HasProductAsync(Guid eventId, Guid productId)
            => _context.EventProduct.AnyAsync(ep => ep.EventId == eventId && ep.ProductId == productId);

        public void AddProduct(EventProduct eventProduct) => _context.EventProduct.Add(eventProduct);
    }
}
