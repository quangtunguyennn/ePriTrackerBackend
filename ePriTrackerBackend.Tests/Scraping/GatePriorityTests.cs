using ePriTrackerBackend.Scraping.Core;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>User-facing requests (adding a product, tracking a deal) go before background job requests waiting for the same platform.</summary>
    public class GatePriorityTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(40);

        private static async Task Turn(MinIntervalGate gate, string name, List<string> order, CancellationToken ct = default)
        {
            await gate.WaitTurnAsync(ct);
            lock (order) order.Add(name);
        }

        private static Task UserFacingTurn(MinIntervalGate gate, string name, List<string> order)
        {
            using (ScrapePriority.UserFacing()) return Turn(gate, name, order); // the flag is captured when the call starts
        }

        [Fact]
        public async Task UserRequest_GoesBeforeWaitingJobRequests()
        {
            var gate = new MinIntervalGate(Interval);
            var order = new List<string>();
            await gate.WaitTurnAsync(); // earlier request: the next one has to wait out the interval while holding the gate

            var calls = new List<Task>
            {
                Turn(gate, "job1", order),    // holds the gate (waiting for the interval)
                Turn(gate, "job2", order),    // waiting
                Turn(gate, "job3", order),    // waiting
                UserFacingTurn(gate, "user", order) // arrives last, still goes next
            };
            await Task.WhenAll(calls);

            Assert.Equal(new[] { "job1", "user", "job2", "job3" }, order);
        }

        [Fact]
        public async Task SamePriority_KeepsArrivalOrder()
        {
            var gate = new MinIntervalGate(Interval);
            var order = new List<string>();
            await gate.WaitTurnAsync();

            await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Turn(gate, $"r{i}", order)).ToList());

            Assert.Equal(new[] { "r1", "r2", "r3", "r4" }, order);
        }

        [Fact]
        public async Task CancelledWaiter_DoesNotBlockTheOthers()
        {
            var gate = new MinIntervalGate(Interval);
            var order = new List<string>();
            using var cts = new CancellationTokenSource();
            await gate.WaitTurnAsync();

            var first = Turn(gate, "first", order);
            var cancelled = Turn(gate, "cancelled", order, cts.Token);
            var last = Turn(gate, "last", order);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            await Task.WhenAll(first, last);
            Assert.Equal(new[] { "first", "last" }, order);
            Assert.Equal(0, gate.WaitingCount);
        }

        [Fact]
        public void Flag_RestoredAfterBlock()
        {
            Assert.False(ScrapePriority.IsUserFacing);
            using (ScrapePriority.UserFacing()) Assert.True(ScrapePriority.IsUserFacing);
            Assert.False(ScrapePriority.IsUserFacing);
        }
    }
}
