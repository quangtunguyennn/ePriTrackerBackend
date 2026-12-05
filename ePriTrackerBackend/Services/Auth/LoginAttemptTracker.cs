using System.Collections.Concurrent;

namespace ePriTrackerBackend.Services.Auth
{
    /// <summary>
    /// Per-account sign-in lockout, on top of the per-IP rate limit ("auth" policy, 20 requests/minute/IP) which an attacker
    /// can get around by using many IP addresses.
    /// </summary>
    public interface ILoginAttemptTracker
    {
        /// <summary>The account is locked; <paramref name="retryAfter"/> is how long until the lock ends.</summary>
        bool IsLockedOut(string email, out TimeSpan retryAfter);

        /// <summary>Records a failed sign-in. Returns true when this failure locks the account.</summary>
        bool RecordFailure(string email);

        /// <summary>Successful sign-in → the failure count starts over.</summary>
        void Reset(string email);
    }

    /// <summary>
    /// <see cref="MaxFailures"/> failed sign-ins within <see cref="FailureWindow"/> lock the account for <see cref="LockoutDuration"/>.
    /// Failures for unknown emails are counted the same way, so the response never reveals whether an account exists.
    /// In memory (singleton): enough for one server instance; counters reset when the server restarts.
    /// </summary>
    public sealed class LoginAttemptTracker : ILoginAttemptTracker
    {
        public const int MaxFailures = 5;
        public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
        private const int MaxTrackedAccounts = 10_000;   // bounded memory even under a spray of random emails

        private sealed class Entry
        {
            public int Failures;
            public DateTimeOffset FirstFailureAt;
            public DateTimeOffset? LockedUntil;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly TimeProvider _time;

        public LoginAttemptTracker(TimeProvider time = null) => _time = time ?? TimeProvider.System;

        private static string Key(string email) => (email ?? "").Trim().ToLowerInvariant();

        public bool IsLockedOut(string email, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.Zero;
            if (!_entries.TryGetValue(Key(email), out var entry)) return false;
            lock (entry)
            {
                var now = _time.GetUtcNow();
                if (entry.LockedUntil is { } until && until > now)
                {
                    retryAfter = until - now;
                    return true;
                }
                return false;
            }
        }

        public bool RecordFailure(string email)
        {
            var now = _time.GetUtcNow();
            if (_entries.Count >= MaxTrackedAccounts) RemoveExpired(now);

            var entry = _entries.GetOrAdd(Key(email), _ => new Entry { FirstFailureAt = now });
            lock (entry)
            {
                // Lock ended or the failures are too old → start a new window
                if ((entry.LockedUntil is { } until && until <= now) || now - entry.FirstFailureAt > FailureWindow)
                {
                    entry.Failures = 0;
                    entry.FirstFailureAt = now;
                    entry.LockedUntil = null;
                }

                entry.Failures++;
                if (entry.Failures >= MaxFailures && entry.LockedUntil == null)
                {
                    entry.LockedUntil = now + LockoutDuration;
                    return true;
                }
                return false;
            }
        }

        public void Reset(string email) => _entries.TryRemove(Key(email), out _);

        private void RemoveExpired(DateTimeOffset now)
        {
            foreach (var (key, entry) in _entries)
            {
                bool expired;
                lock (entry) expired = (entry.LockedUntil is { } until ? until <= now : now - entry.FirstFailureAt > FailureWindow);
                if (expired) _entries.TryRemove(key, out _);
            }
        }
    }
}
