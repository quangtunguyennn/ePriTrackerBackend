using System.Net;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Scraping;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace ePriTrackerBackend.Tests
{
    /// <summary>API responses are compressed (except auth and the hub); platform HttpClients ask for compressed pages.</summary>
    public class CompressionTests
    {
        private static readonly string BigJson = "{\"items\":[" + string.Join(",", Enumerable.Range(0, 300).Select(i => $"{{\"name\":\"Product {i}\",\"price\":{i * 1000}}}")) + "]}";

        [Fact]
        public async Task ApiResponses_AreCompressed_ButNotAuthOrHub()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddApiResponseCompression();
            await using var app = builder.Build();
            app.UseApiResponseCompression();
            app.MapGet("/api/product/all", () => Results.Content(BigJson, "application/json"));
            app.MapGet("/api/auth/me", () => Results.Content(BigJson, "application/json"));
            app.MapGet("/hubs/notifications/negotiate", () => Results.Content(BigJson, "application/json"));
            await app.StartAsync();

            string baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None }) { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Add("Accept-Encoding", "br, gzip");

            var api = await client.GetAsync("/api/product/all");
            Assert.Equal("br", Assert.Single(api.Content.Headers.ContentEncoding));
            Assert.True((await api.Content.ReadAsByteArrayAsync()).Length < BigJson.Length / 3);

            Assert.Empty((await client.GetAsync("/api/auth/me")).Content.Headers.ContentEncoding);
            Assert.Empty((await client.GetAsync("/hubs/notifications/negotiate")).Content.Headers.ContentEncoding);
        }

        [Fact]
        public void PlatformHttpClients_RequestCompressedPages()
        {
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddScraping();
            using var provider = services.BuildServiceProvider();
            var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

            foreach (string name in new[] { "Tiki", "CellphoneS", "CellphoneS.Api", "HACOM", "HACOM.DealApi", "GearVN" })
            {
                HttpMessageHandler handler = handlers.CreateHandler(name);
                while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler!;
                var primary = Assert.IsType<SocketsHttpHandler>(handler);
                Assert.Equal(DecompressionMethods.All, primary.AutomaticDecompression);
            }
        }
    }
}
