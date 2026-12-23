using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>
    /// When a user is alerted for their target price. Real prices go down and up again: a user who missed a deal is alerted again
    /// when the price comes back to their target after rising above it – but a price flapping around the target does not flood them.
    /// </summary>
    public class TargetAlertTests : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly CountingEmail _email = new();

        public void Dispose() => _db.Dispose();

        private sealed class CountingEmail : IEmailService
        {
            public int PriceAlerts { get; private set; }
            public Task SendPriceDropEmailAsync(string recipientEmail, string recipientName, string productName, decimal newPrice, decimal targetPrice, string productLink)
            {
                PriceAlerts++;
                return Task.CompletedTask;
            }
            public Task SendProductDelistedEmailAsync(string recipientEmail, string recipientName, string productName, decimal? lastPrice, string productLink)
                => Task.CompletedTask;
        }

        /// <summary>What the price job does after a check that found a new price (then it saves).</summary>
        private async Task PriceChangesTo(Product product, decimal price)
        {
            var service = new NotificationService(_db.Context, _email, NullLogger<NotificationService>.Instance);
            if (price < product.LatestPrice) await service.ProcessPriceDropNotificationsAsync(product, price);
            else await service.RearmTargetAlertsAsync(product, price);
            product.LatestPrice = price;
            await _db.Context.SaveChangesAsync();
        }

        private int Alerts(User user) => _db.Fresh().Notification.Count(n => n.UserId == user.UserId);

        private void LastAlertWas(User user, Product product, TimeSpan ago)
        {
            var item = _db.Context.Item.Single(i => i.UserId == user.UserId && i.ProductId == product.ProductId);
            item.LastNotifiedAt = DateTimeOffset.UtcNow - ago;
            _db.Context.SaveChanges();
        }

        [Fact]
        public async Task BackAtTheTarget_AfterRisingAboveIt_AlertedAgain()
        {
            // Missed the first deal (sold out / ended), the price went back up, a new sale brings it under the target again
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 1100);
            _db.Track(user, product, targetPrice: 1000);

            await PriceChangesTo(product, 950);
            Assert.Equal(1, Alerts(user));

            await PriceChangesTo(product, 1100);
            LastAlertWas(user, product, TimeSpan.FromDays(2));
            await PriceChangesTo(product, 980); // above the last alert (950) but under the target again

            Assert.Equal(2, Alerts(user));
            Assert.Equal(2, _email.PriceAlerts);
        }

        [Fact]
        public async Task StillUnderTheTarget_AlertedAgainOnlyForANewLow()
        {
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 1100);
            _db.Track(user, product, targetPrice: 1000);

            await PriceChangesTo(product, 900);
            await PriceChangesTo(product, 950); // up, but never above the target
            LastAlertWas(user, product, TimeSpan.FromDays(2));
            await PriceChangesTo(product, 920);
            Assert.Equal(1, Alerts(user));      // nothing new: it was under the target the whole time

            await PriceChangesTo(product, 890); // new low
            Assert.Equal(2, Alerts(user));
        }

        [Fact]
        public async Task FlappingAroundTheTarget_SamePriceAlertedAtMostOnceADay()
        {
            // e.g. two Tiki sellers taking turns: 990 / 1,010 / 990 … every check
            var user = _db.AddUser("u@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 1100);
            _db.Track(user, product, targetPrice: 1000);

            await PriceChangesTo(product, 990);
            await PriceChangesTo(product, 1010);
            await PriceChangesTo(product, 990);
            await PriceChangesTo(product, 1010);
            await PriceChangesTo(product, 995);
            Assert.Equal(1, Alerts(user));

            await PriceChangesTo(product, 1010);
            await PriceChangesTo(product, 985); // lower than the last alert → always alerted
            Assert.Equal(2, Alerts(user));
        }

        [Fact]
        public async Task OnlyTargetsThePriceWentAbove_AreAlertedAgain()
        {
            var low = _db.AddUser("low@test.vn");
            var high = _db.AddUser("high@test.vn");
            var product = _db.AddProduct("https://fake.vn/a-p1.html", price: 1300);
            _db.Track(low, product, targetPrice: 1000);
            _db.Track(high, product, targetPrice: 1200);

            await PriceChangesTo(product, 900);  // both alerted
            await PriceChangesTo(product, 1100); // above 1,000 but still under 1,200
            LastAlertWas(low, product, TimeSpan.FromDays(2));
            LastAlertWas(high, product, TimeSpan.FromDays(2));
            await PriceChangesTo(product, 950);

            Assert.Equal(2, Alerts(low));  // went above their target and came back
            Assert.Equal(1, Alerts(high)); // under their target the whole time, 950 is no new low
        }
    }
}
