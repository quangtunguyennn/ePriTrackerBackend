using ePriTrackerBackend.Services.Auth;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>5 failed sign-ins within 15 minutes lock the account for 15 minutes; a successful sign-in resets the count.</summary>
    public class LoginAttemptTrackerTests
    {
        private sealed class FakeTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private readonly FakeTime _time = new();
        private LoginAttemptTracker Tracker() => new(_time);

        [Fact]
        public void FifthFailure_LocksTheAccount_CaseInsensitive()
        {
            var tracker = Tracker();
            for (int i = 1; i < LoginAttemptTracker.MaxFailures; i++)
            {
                Assert.False(tracker.RecordFailure("User@Test.vn"));
                Assert.False(tracker.IsLockedOut("user@test.vn", out _));
            }

            Assert.True(tracker.RecordFailure(" user@test.vn "));
            Assert.True(tracker.IsLockedOut("USER@TEST.VN", out var retryAfter));
            Assert.Equal(LoginAttemptTracker.LockoutDuration, retryAfter);
            Assert.False(tracker.IsLockedOut("other@test.vn", out _));   // other accounts are not affected
        }

        [Fact]
        public void Lock_EndsAfterLockoutDuration()
        {
            var tracker = Tracker();
            for (int i = 0; i < LoginAttemptTracker.MaxFailures; i++) tracker.RecordFailure("a@test.vn");

            _time.Now += LoginAttemptTracker.LockoutDuration;
            Assert.False(tracker.IsLockedOut("a@test.vn", out _));
            Assert.False(tracker.RecordFailure("a@test.vn"));            // a new window starts
        }

        [Fact]
        public void OldFailures_OutsideTheWindow_DoNotCount()
        {
            var tracker = Tracker();
            for (int i = 1; i < LoginAttemptTracker.MaxFailures; i++) tracker.RecordFailure("a@test.vn");

            _time.Now += LoginAttemptTracker.FailureWindow + TimeSpan.FromSeconds(1);
            Assert.False(tracker.RecordFailure("a@test.vn"));
            Assert.False(tracker.IsLockedOut("a@test.vn", out _));
        }

        [Fact]
        public void SuccessfulSignIn_ResetsTheCount()
        {
            var tracker = Tracker();
            for (int i = 1; i < LoginAttemptTracker.MaxFailures; i++) tracker.RecordFailure("a@test.vn");

            tracker.Reset("a@test.vn");
            Assert.False(tracker.RecordFailure("a@test.vn"));
        }
    }
}
