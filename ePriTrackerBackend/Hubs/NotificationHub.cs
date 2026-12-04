using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Models.Context;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Globalization;
using ePriTrackerBackend.Services.Auth;

namespace ePriTrackerBackend.Hubs
{
    /// <summary>
    /// Realtime channel for the notification bell (/hubs/notifications). Server-to-client only; the browser never calls up.
    /// Authenticated with the JWT sent in the "access_token" query (WebSocket cannot set headers). SignalR identifies users
    /// by the NameIdentifier claim = UserId, so <see cref="SignalRNotificationPublisher"/> reaches the right person.
    /// </summary>
    [Authorize]
    public class NotificationHub(ePriTrackerContext db, NotificationConnectionRegistry connections) : Hub
    {
        /// <summary>Event name the browser listens to: "your notifications just changed" → it calls the API to reload the unread count.</summary>
        public const string NotificationsChangedEvent = "notificationsChanged";

        public const string Path = "/hubs/notifications";

        public override async Task OnConnectedAsync()
        {
            if (!Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            {
                Context.Abort();
                return;
            }
            var versionClaim = Context.User.FindFirstValue(ActiveUserJwtValidation.CredentialVersionClaim);
            var credentialVersion = 0;
            if (versionClaim != null && !int.TryParse(versionClaim, NumberStyles.None, CultureInfo.InvariantCulture, out credentialVersion))
            {
                Context.Abort();
                return;
            }

            connections.Add(userId, Context, credentialVersion);
            try
            {
                var user = await db.User.AsNoTracking()
                    .Where(u => u.UserId == userId)
                    .Select(u => new { u.IsActive, u.CredentialVersion })
                    .FirstOrDefaultAsync(Context.ConnectionAborted);
                if (user?.IsActive != true || user.CredentialVersion != credentialVersion)
                {
                    connections.Remove(userId, Context.ConnectionId);
                    Context.Abort();
                    return;
                }
                await base.OnConnectedAsync();
            }
            catch
            {
                connections.Remove(userId, Context.ConnectionId);
                throw;
            }
        }

        public override async Task OnDisconnectedAsync(Exception exception)
        {
            if (Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                connections.Remove(userId, Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }
    }

    public sealed class NotificationConnectionRegistry
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, Dictionary<string, ConnectionEntry>> _users = new();

        private sealed record ConnectionEntry(HubCallerContext Context, int CredentialVersion);

        public void Add(Guid userId, HubCallerContext context, int credentialVersion = 0)
        {
            lock (_gate)
            {
                if (!_users.TryGetValue(userId, out var connections))
                    _users[userId] = connections = new();
                connections[context.ConnectionId] = new ConnectionEntry(context, credentialVersion);
            }
        }

        public void Remove(Guid userId, string connectionId)
        {
            lock (_gate)
            {
                if (_users.TryGetValue(userId, out var connections))
                {
                    connections.Remove(connectionId);
                    if (connections.Count == 0) _users.Remove(userId);
                }
            }
        }

        public void AbortUser(Guid userId)
        {
            HubCallerContext[] contexts;
            lock (_gate)
            {
                if (!_users.Remove(userId, out var connections)) return;
                contexts = connections.Values.Select(c => c.Context).ToArray();
            }
            foreach (var context in contexts) context.Abort();
        }

        public void AbortUserSessionsBeforeVersion(Guid userId, int credentialVersion)
        {
            ConnectionEntry[] stale;
            lock (_gate)
            {
                if (!_users.TryGetValue(userId, out var connections)) return;
                var staleIds = connections
                    .Where(pair => pair.Value.CredentialVersion < credentialVersion)
                    .Select(pair => pair.Key)
                    .ToArray();
                stale = staleIds.Select(id => connections[id]).ToArray();
                foreach (var id in staleIds) connections.Remove(id);
                if (connections.Count == 0) _users.Remove(userId);
            }

            foreach (var entry in stale) entry.Context.Abort();
        }
    }

    /// <summary>Sends a signal (without content) to every connection of these users.</summary>
    public sealed class SignalRNotificationPublisher : INotificationPublisher
    {
        private readonly IHubContext<NotificationHub> _hub;

        public SignalRNotificationPublisher(IHubContext<NotificationHub> hub)
        {
            _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        }

        public Task NotifyChangedAsync(IReadOnlyCollection<Guid> userIds)
        {
            if (userIds == null || userIds.Count == 0) return Task.CompletedTask;
            var users = userIds.Distinct().Select(id => id.ToString()).ToList();
            return _hub.Clients.Users(users).SendAsync(NotificationHub.NotificationsChangedEvent);
        }
    }
}
