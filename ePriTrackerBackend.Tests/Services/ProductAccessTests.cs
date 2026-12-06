using System.Security.Claims;
using System.Net;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Services.Suggestions;
using ePriTrackerBackend.Services.YouTube;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ePriTrackerBackend.Tests.Services
{
    /// <summary>
    /// Bug 4 (fixed): users can only view details / suggestions / force suggestion refreshes for products they track; Admins can view everything.
    /// </summary>
    public class ProductAccessTests : IDisposable
    {
        private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Request.Headers.TryGetValue("Test-User", out var email))
                    return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new[]
                {
                    new Claim(ClaimTypes.Name, email.ToString()),
                    new Claim(ClaimTypes.Role, Request.Headers["Test-Role"].ToString())
                };
                var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
            }
        }

        /// <summary>No real YouTube calls in tests.</summary>
        private sealed class NoVideos : IYouTubeService
        {
            public Task<List<YouTubeVideoDto>> GetReviewVideosAsync(string productName, int maxResults = 3)
                => Task.FromResult(new List<YouTubeVideoDto>());
        }

        private sealed class StubPriceHistory : ePriTrackerBackend.Services.IPriceHistoryService
        {
            public Task<PriceHistoryDTO> GetAsync(Guid productId, int days, CancellationToken cancellationToken = default)
                => Task.FromResult(new PriceHistoryDTO { ProductId = productId, Points = new List<PricePointDTO>() });
        }

        private sealed class CountingFinder : ISuggestionFinder
        {
            public int Calls { get; private set; }
            public Task<List<SuggestionProduct>> FindAsync(Product product, FetchOptions? options = null, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Task.FromResult(new List<SuggestionProduct>());
            }
        }

        private readonly TestDb _db = new();
        private readonly CountingFinder _finder = new();
        private readonly ProductTrackingService _tracking;
        private readonly User _owner;
        private readonly User _stranger;
        private readonly Product _product;

        public ProductAccessTests()
        {
            var ctx = _db.Context;
            _tracking = new ProductTrackingService(
                new UserRepository(ctx), new ProductRepository(ctx), new TrackedItemRepository(ctx), new EventRepository(ctx), new PriceHistoryRepository(ctx),
                new SingleScraperResolver(new FakePlatformScraper()), new EfUnitOfWork(ctx), new NewProductGate(), NullLogger<ProductTrackingService>.Instance);

            _owner = _db.AddUser("owner@test.vn");
            _stranger = _db.AddUser("stranger@test.vn");
            _product = _db.AddProduct("https://fake.vn/a-p1.html");
            _db.Track(_owner, _product);
        }

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task SearchList_UsesAuthenticatedUserAndReturnsExistingDto()
        {
            _product.ProductName = "Điện thoại";
            await _db.Context.SaveChangesAsync();
            var owner = ControllerFor("owner@test.vn", "User");
            var stranger = ControllerFor("stranger@test.vn", "User");

            var ownerResult = Assert.IsType<OkObjectResult>(await owner.GetAll("dien thoai"));
            var item = Assert.Single(Assert.IsType<List<TrackedProductDTO>>(ownerResult.Value));
            Assert.Equal(_product.ProductId, item.ProductId);
            var strangerResult = Assert.IsType<OkObjectResult>(await stranger.GetAll("dien thoai"));
            Assert.Empty(Assert.IsType<List<TrackedProductDTO>>(strangerResult.Value));

            var anonymous = ControllerFor("", "User");
            Assert.IsType<UnauthorizedResult>(await anonymous.GetAll("dien thoai"));
        }

        [Fact]
        public async Task SearchList_HttpBindingAndAuthorization()
        {
            _product.ProductName = "Điện thoại";
            await _db.Context.SaveChangesAsync();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton<IProductTrackingService>(_tracking);
            builder.Services.AddSingleton<ISuggestionService>(ControllerSuggestions());
            builder.Services.AddSingleton<IYouTubeService>(new NoVideos());
            builder.Services.AddSingleton(new TrackRequestQueue());
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddControllers().AddApplicationPart(typeof(ProductController).Assembly);
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
            const string url = "/api/product/all?search=dien%20thoai";
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Add("Test-User", "owner@test.vn");
            client.DefaultRequestHeaders.Add("Test-Role", "Admin");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
            client.DefaultRequestHeaders.Remove("Test-Role");
            client.DefaultRequestHeaders.Add("Test-Role", "User");
            var matches = await client.GetFromJsonAsync<List<TrackedProductDTO>>(url);
            Assert.Equal(_product.ProductId, Assert.Single(matches!).ProductId);
            Assert.Single((await client.GetFromJsonAsync<List<TrackedProductDTO>>("/api/product/all"))!);
            var page = await client.GetFromJsonAsync<PagedTrackedProductsResponse>("/api/product/all/paged?page=1&pageSize=10");
            Assert.Equal(1, page!.Total);
            Assert.True(page.HasTrackedProducts);
            Assert.Equal(_product.ProductId, Assert.Single(page.Items).ProductId);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/product/all/paged?page=0")).StatusCode);
            client.DefaultRequestHeaders.Remove("Test-User");
            client.DefaultRequestHeaders.Add("Test-User", "stranger@test.vn");
            Assert.Empty((await client.GetFromJsonAsync<List<TrackedProductDTO>>(url))!);
            var strangerPage = await client.GetFromJsonAsync<PagedTrackedProductsResponse>("/api/product/all/paged");
            Assert.False(strangerPage!.HasTrackedProducts);
            Assert.Empty(strangerPage.Items);
        }

        [Theory]
        [InlineData("owner@test.vn", false, true)]
        [InlineData("stranger@test.vn", false, false)]
        [InlineData("stranger@test.vn", true, true)]    // Admin
        [InlineData("khong-ton-tai@test.vn", false, false)]
        public async Task CanAccessProduct(string email, bool isAdmin, bool expected)
        {
            Assert.Equal(expected, await _tracking.CanAccessProductAsync(_product.ProductId, email, isAdmin));
        }

        private ProductController ControllerFor(string email, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.Name, email) };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));

            return new ProductController(_tracking, ControllerSuggestions(), new NoVideos(), new TrackRequestQueue())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
                }
            };
        }

        private SuggestionService ControllerSuggestions()
            => new SuggestionService(new ProductRepository(_db.Context), new SuggestionRepository(_db.Context), _finder, new EfUnitOfWork(_db.Context), new SingleScraperResolver(new FakePlatformScraper()), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<SuggestionService>.Instance);

        [Fact]
        public async Task Stranger_Gets404_OnAllThreeEndpoints_AndNoScrapingHappens()
        {
            var controller = ControllerFor("stranger@test.vn", "User");

            Assert.IsType<NotFoundObjectResult>((await controller.GetById(_product.ProductId)).Result);
            Assert.IsType<NotFoundObjectResult>(await controller.GetAllBetterProducts(_product.ProductId));
            Assert.IsType<NotFoundObjectResult>(await controller.RefreshSuggestions(_product.ProductId));
            Assert.Equal(0, _finder.Calls); // cannot be abused to make the server scrape Tiki
        }

        [Theory]
        [InlineData("owner@test.vn", "User", true)]
        [InlineData("stranger@test.vn", "User", false)]   // does not track it → 404, like the other product endpoints
        [InlineData("stranger@test.vn", "Admin", true)]
        public async Task PriceHistory_OnlyForTrackersAndAdmins(string email, string role, bool allowed)
        {
            // The real history query cannot run on the test SQLite (DateTimeOffset comparison) → stub service; this test is about access
            var controller = new PriceHistoryController(new StubPriceHistory(), _tracking)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, email), new Claim(ClaimTypes.Role, role) }, "Test"))
                    }
                }
            };

            var result = await controller.Get(_product.ProductId);

            if (allowed) Assert.IsType<OkObjectResult>(result);
            else Assert.IsType<NotFoundObjectResult>(result);
        }

        [Fact]
        public void PriceHistory_RequiresSignIn()
        {
            var attribute = Assert.Single(typeof(PriceHistoryController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true));
            Assert.Equal("User, Admin", ((Microsoft.AspNetCore.Authorization.AuthorizeAttribute)attribute).Roles);
        }

        [Fact]
        public async Task Owner_And_Admin_CanAccess()
        {
            var owner = ControllerFor("owner@test.vn", "User");
            Assert.Equal(_product.ProductId, (await owner.GetById(_product.ProductId)).Value!.ProductId);
            Assert.IsType<OkObjectResult>(await owner.RefreshSuggestions(_product.ProductId));

            var admin = ControllerFor("stranger@test.vn", "Admin");
            Assert.Equal(_product.ProductId, (await admin.GetById(_product.ProductId)).Value!.ProductId);
        }
    }
}
