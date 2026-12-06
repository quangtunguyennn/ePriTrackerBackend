using System.Net;
using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>Fewer wasted requests: honour Retry-After, and skip a fetch strategy the platform is blocking.</summary>
    public class ScraperWave1Tests
    {
        private sealed class FakeTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        /// <summary>Terminal handler: returns the queued responses in order and counts the requests that really went out.</summary>
        private sealed class QueueHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
        {
            private int _next;
            public int Sent { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Sent++;
                return Task.FromResult(responses[Math.Min(_next++, responses.Length - 1)]());
            }
        }

        private static HttpResponseMessage TooMany(TimeSpan retryAfter)
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
            return r;
        }

        [Fact]
        public async Task RetryAfter_PausesThePlatform_WithoutSendingRequests()
        {
            var time = new FakeTime();
            var gate = new MinIntervalGate(TimeSpan.Zero, time);
            var inner = new QueueHandler(() => TooMany(TimeSpan.FromSeconds(120)), () => new HttpResponseMessage(HttpStatusCode.OK));
            using var client = new HttpClient(new RateLimitingHandler(gate) { InnerHandler = inner });

            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("https://shop.test/a")).StatusCode);
            var paused = await client.GetAsync("https://shop.test/b");      // during the pause: answered locally
            Assert.Equal(HttpStatusCode.TooManyRequests, paused.StatusCode);
            Assert.Equal(RateLimitingHandler.PausedReason, paused.ReasonPhrase);
            Assert.Equal(1, inner.Sent);

            time.Now += TimeSpan.FromSeconds(121);                           // pause over → requests go out again
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("https://shop.test/c")).StatusCode);
            Assert.Equal(2, inner.Sent);
        }

        private sealed class ThrowingHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new HttpRequestException("connection reset");
        }

        [Fact]
        public async Task Traffic_IsCountedPerPlatform()
        {
            var time = new FakeTime();
            var traffic = new PlatformTrafficCounter(time);
            var gate = new MinIntervalGate(TimeSpan.Zero, time);
            var inner = new QueueHandler(
                () => new HttpResponseMessage(HttpStatusCode.OK),
                () => new HttpResponseMessage(HttpStatusCode.NotFound),
                () => new HttpResponseMessage(HttpStatusCode.Forbidden),
                () => TooMany(TimeSpan.FromSeconds(60)));
            using var client = new HttpClient(new RateLimitingHandler(gate, traffic, "Shop") { InnerHandler = inner });

            for (int i = 0; i < 5; i++) await client.GetAsync($"https://shop.test/{i}");   // 4 sent, the 5th held by Retry-After
            using var broken = new HttpClient(new RateLimitingHandler(new MinIntervalGate(TimeSpan.Zero, time), traffic, "Shop") { InnerHandler = new ThrowingHandler() });
            await Assert.ThrowsAsync<HttpRequestException>(() => broken.GetAsync("https://shop.test/x"));

            var stats = traffic.Get("shop");   // case-insensitive
            Assert.Equal(5, stats.RequestsSent);
            Assert.Equal(1, stats.Succeeded);
            Assert.Equal(1, stats.NotFound);
            Assert.Equal(2, stats.Blocked);
            Assert.Equal(1, stats.Failed);
            Assert.Equal(1, stats.HeldByRetryAfter);
            Assert.Equal(time.Now.AddSeconds(60), stats.RetryAfterUntil);
            Assert.Equal(0, traffic.Get("Other").RequestsSent);
        }

        [Fact]
        public void RetryAfter_IsCapped()
        {
            var time = new FakeTime();
            var gate = new MinIntervalGate(TimeSpan.Zero, time);
            gate.PauseUntil(time.Now + TimeSpan.FromHours(5));
            Assert.True(gate.IsPaused(out var until));
            Assert.Equal(time.Now + MinIntervalGate.MaxRetryAfter, until);
        }

        [Fact]
        public async Task ServerErrorWithoutRetryAfter_DoesNotPause()
        {
            var gate = new MinIntervalGate(TimeSpan.Zero, new FakeTime());
            var inner = new QueueHandler(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), () => new HttpResponseMessage(HttpStatusCode.OK));
            using var client = new HttpClient(new RateLimitingHandler(gate) { InnerHandler = inner });

            await client.GetAsync("https://shop.test/a");
            Assert.False(gate.IsPaused(out _));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("https://shop.test/b")).StatusCode);
        }

        private sealed class Strategy(string name, Func<JsonElement> fetch) : IFetchStrategy
        {
            public int Calls { get; private set; }
            public string Name => name;
            public Task<JsonElement> FetchJsonAsync(string path, FetchOptions options, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(fetch());
            }
        }

        private static JsonElement Ok() => JsonDocument.Parse("{\"ok\":true}").RootElement.Clone();

        [Fact]
        public async Task BlockedStrategy_IsSkipped_UntilTheCooldownEnds()
        {
            var time = new FakeTime();
            var blocked = true;
            var http = new Strategy("HttpClient", () => blocked ? throw new HttpRequestException("403", null, HttpStatusCode.Forbidden) : Ok());
            var browser = new Strategy("Playwright", Ok);
            var fetcher = new HybridFetcher(new IFetchStrategy[] { http, browser }, NullScraperMetrics.Instance, NullLogger<HybridFetcher>.Instance, "Tiki", time);

            await fetcher.FetchJsonAsync("/p/1");   // HttpClient blocked → Playwright
            await fetcher.FetchJsonAsync("/p/2");   // straight to Playwright
            await fetcher.FetchJsonAsync("/p/3");
            Assert.Equal(1, http.Calls);
            Assert.Equal(3, browser.Calls);

            blocked = false;
            time.Now += HybridFetcher.BlockedStrategyCooldown;
            await fetcher.FetchJsonAsync("/p/4");   // cooldown over → the light strategy is tried again and works
            Assert.Equal(2, http.Calls);
            Assert.Equal(3, browser.Calls);
        }

        [Theory]
        [InlineData("Tiki")]
        [InlineData("CellphoneS")]
        [InlineData("CellphoneS.Api")]
        [InlineData("HACOM")]
        [InlineData("HACOM.DealApi")]
        [InlineData("GearVN")]
        public void EveryPlatformHttpClient_UsesTheHonestUserAgent(string clientName)
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                .AddLogging()
                .AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            ePriTrackerBackend.Scraping.ScrapingServiceCollectionExtensions.AddScraping(services);
            using var provider = services.BuildServiceProvider();
            using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

            Assert.Equal(ScraperIdentity.UserAgent, client.DefaultRequestHeaders.UserAgent.ToString());
        }

        [Fact]
        public async Task OtherErrors_DoNotStartACooldown()
        {
            var http = new Strategy("HttpClient", () => throw new TimeoutException("slow"));
            var browser = new Strategy("Playwright", Ok);
            var fetcher = new HybridFetcher(new IFetchStrategy[] { http, browser }, NullScraperMetrics.Instance, NullLogger<HybridFetcher>.Instance, "Tiki", new FakeTime());

            await fetcher.FetchJsonAsync("/p/1");
            await fetcher.FetchJsonAsync("/p/2");
            Assert.Equal(2, http.Calls);            // a timeout is not a block: keep trying the light strategy first
        }
    }
}
