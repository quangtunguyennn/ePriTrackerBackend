using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace ePriTrackerBackend.Tests.Scraping
{
    public class CellphoneSEventSourceTests
    {
        private static readonly TimeSpan Vn = TimeSpan.FromHours(7);
        private static readonly DateTimeOffset During = new(2026, 10, 24, 20, 30, 0, Vn); // trong khung 20-22h 24/10

        private sealed class FixedTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; }
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class FakeRenderer : IPageRenderer
        {
            public string Html { get; set; } = HomeHtml(withFlash: false);
            public Exception? Failure { get; set; }
            public int Calls { get; private set; }

            public Task<string> RenderAsync(string url, CancellationToken cancellationToken = default)
            {
                Calls++;
                return Failure != null ? Task.FromException<string>(Failure) : Task.FromResult(Html);
            }

            public Task<string> RenderAsync(string url, PageRenderOptions options, CancellationToken cancellationToken = default)
                => RenderAsync(url, cancellationToken);
        }

        private static string Card(string slug, string price, string original, string extra = "") =>
            $"<a href=\"/{slug}.html\"><img alt=\"{slug}\" src=\"https://cdn/{slug}.png\"><h3>{slug}</h3><div><div>{price}</div><del>{original}</del></div>{extra}</a>";

        /// <summary>Trimmed home page: always has "DEAL SỐC MỖI NGÀY"; optionally a flash sale block for the 20–22h slot on 24/10.</summary>
        private static string HomeHtml(bool withFlash)
        {
            string deal = "<div><div><span>DEAL SỐC<br> MỖI NGÀY</span></div><div>" +
                string.Concat(Enumerable.Range(1, 4).Select(i => Card($"deal-{i}", "690.000đ", "890.000đ"))) + "</div></div>";
            string flash = !withFlash ? "" :
                "<div><div><div>FLASHSALE TỰU TRƯỜNG</div></div><div><div>20-22h 24/10</div></div><div>" +
                string.Concat(Enumerable.Range(1, 4).Select(i => Card($"flash-{i}", "1.000.000đ", "2.000.000đ", "<div>Đã bán 1/10 suất</div>"))) + "</div></div>";
            return $"<html><body><main>{flash}{deal}</main></body></html>";
        }

        private static FakeCellphoneSApi ApiWithFlashSale()
        {
            var api = new FakeCellphoneSApi();
            api.HomeGroupUds.Add("flashsale_cuoituan1_t7");
            api.Groups["flashsale_cuoituan1_t7"] = new CellphoneSFlashSaleGroup
            {
                Ud = "flashsale_cuoituan1_t7",
                Title = "Flashsale Giá Sốc 2h",
                Programs = new[]
                {
                    new CellphoneSFlashSaleProgram { Id = 460, Title = "12-14h 24/10", IsActive = true, StartsAt = new(2026, 10, 24, 12, 0, 0, Vn), EndsAt = new(2026, 10, 24, 14, 0, 0, Vn) },
                    new CellphoneSFlashSaleProgram { Id = 461, Title = "20-22h 24/10", IsActive = true, StartsAt = new(2026, 10, 24, 20, 0, 0, Vn), EndsAt = new(2026, 10, 24, 22, 0, 0, Vn) }
                }
            };
            api.Slots[461] = new()
            {
                new CellphoneSFlashSaleSlot { ProductId = 1, Name = "OPPO Find X5 Pro", Thumbnail = "/o/p/oppo.png", IsActive = true, Sold = 3, MaxSlot = 10, NormalPrice = 15990000, SpecialPrice = 12990000, FlashPrice = 11990000 },
                // Flash price hidden (=0) → use the special price
                new CellphoneSFlashSaleSlot { ProductId = 2, Name = "SoundPEATS C30", IsActive = true, MaxSlot = 10, NormalPrice = 790000, SpecialPrice = 570000 },
                new CellphoneSFlashSaleSlot { ProductId = 3, Name = "Đã tắt", IsActive = false, NormalPrice = 1, SpecialPrice = 1 },
                new CellphoneSFlashSaleSlot { ProductId = 4, Name = "Không tra được link", IsActive = true, NormalPrice = 2, SpecialPrice = 1 }
            };
            api.Catalog[1] = FakeCellphoneSApi.Product(1, "oppo-find-x5-pro", 12990000, 15990000);
            api.Catalog[2] = FakeCellphoneSApi.Product(2, "tai-nghe-nhet-tai-soundpeats-c30", 570000, 790000);
            return api;
        }

        private static CellphoneSEventSource Source(FakeCellphoneSApi api, FakeRenderer renderer, FixedTime time)
            => new(api, renderer, NullLogger<CellphoneSEventSource>.Instance, time);

        // Hot sale "Phụ kiện, PC" runs 23/10 – 22h 24/10; "Gia dụng" expired at 20h 24/10
        private static FakeCellphoneSApi WithHotSales(FakeCellphoneSApi api)
        {
            api.HotSaleGroups.Add(new CellphoneSHotSaleGroupRef { GroupUd = "pk_flash_sale", Title = "HOT SALE CUỐI TUẦN – Phụ kiện, PC" });
            api.HotSaleGroups.Add(new CellphoneSHotSaleGroupRef { GroupUd = "hotsale_gia_dung", Title = "HOT SALE CUỐI TUẦN – Gia dụng, Điện máy" });
            api.HotSaleGroups.Add(new CellphoneSHotSaleGroupRef { GroupUd = "chua_cau_hinh", Title = "Không có nhóm" });
            api.SaleOffGroups["pk_flash_sale"] = new CellphoneSSaleOffGroup
            {
                Ud = "pk_flash_sale",
                FromDate = new(2026, 10, 23, 0, 0, 0, Vn),
                ToDate = new(2026, 10, 24, 22, 0, 0, Vn),
                Items = new[]
                {
                    new CellphoneSSaleOffItem { ProductId = 10, SalePrice = 6690000, Note = "Tặng túi chống sốc" },
                    new CellphoneSSaleOffItem { ProductId = 11, SalePrice = 0 },   // no hot sale price → current selling price
                    new CellphoneSSaleOffItem { ProductId = 12, SalePrice = 100 }  // link cannot be resolved
                }
            };
            api.SaleOffGroups["hotsale_gia_dung"] = new CellphoneSSaleOffGroup
            {
                Ud = "hotsale_gia_dung",
                FromDate = new(2026, 10, 23, 0, 0, 0, Vn),
                ToDate = new(2026, 10, 24, 20, 0, 0, Vn),
                Items = new[] { new CellphoneSSaleOffItem { ProductId = 20, SalePrice = 1 } }
            };
            api.Catalog[10] = FakeCellphoneSApi.Product(10, "ban-phim-co-akko", 7290000, 7990000);
            api.Catalog[11] = FakeCellphoneSApi.Product(11, "chuot-logitech-g502", 990000, 1290000);
            api.Catalog[20] = FakeCellphoneSApi.Product(20, "noi-chien", 2, 3);
            return api;
        }

        [Fact]
        public async Task HotSale_RunningGroupsBecomeEvents_WithSalePriceAndExactEnd()
        {
            var events = await Source(WithHotSales(ApiWithFlashSale()), new FakeRenderer(), new FixedTime { Now = During }).GetLiveEventsAsync();

            var hot = Assert.Single(events, e => e.Url.Contains("#hotsale-"));
            Assert.Equal("HOT SALE CUỐI TUẦN – Phụ kiện, PC", hot.Title);
            Assert.Equal("https://cellphones.com.vn/#hotsale-pk_flash_sale", hot.Url);
            Assert.Equal(new DateTimeOffset(2026, 10, 24, 22, 0, 0, Vn), hot.EndsAt);

            Assert.Equal(2, hot.Products.Count);
            var keyboard = hot.Products[0];
            Assert.Equal(6690000m, keyboard.Price);           // hot sale price
            Assert.Equal(7990000m, keyboard.OriginalPrice);   // list price
            Assert.Equal("Tặng túi chống sốc", keyboard.Description);
            Assert.Equal("https://cellphones.com.vn/ban-phim-co-akko.html", keyboard.Url);
            Assert.Equal(990000m, hot.Products[1].Price);     // no hot sale price → current selling price
        }

        [Fact]
        public async Task HotSaleApiFails_ReusesPreviousResult_FlashSaleStillWorks()
        {
            var api = WithHotSales(ApiWithFlashSale());
            var time = new FixedTime { Now = During };
            var source = Source(api, new FakeRenderer(), time);
            await source.GetLiveEventsAsync();

            api.HotSaleFailure = new HttpRequestException("API hot sale đổi");
            time.Now = During.AddMinutes(15);
            var events = await source.GetLiveEventsAsync();

            Assert.Contains(events, e => e.Url.Contains("#hotsale-pk_flash_sale")); // kept, so the job does not delete it by mistake
            Assert.Contains(events, e => e.Url.Contains("#flashsale-461"));

            time.Now = new DateTimeOffset(2026, 10, 24, 22, 5, 0, Vn); // old result expired → dropped
            Assert.DoesNotContain(await source.GetLiveEventsAsync(), e => e.Url.Contains("#hotsale-"));
        }

        [Fact]
        public async Task FlashSaleFromApi_OnlyRunningSlot_DealFromHomePage()
        {
            var renderer = new FakeRenderer();
            var events = await Source(ApiWithFlashSale(), renderer, new FixedTime { Now = During }).GetLiveEventsAsync();

            Assert.Equal(2, events.Count);
            var flash = events[0];
            Assert.Equal("Flashsale Giá Sốc 2h (20-22h 24/10)", flash.Title);
            Assert.Equal("https://cellphones.com.vn/#flashsale-461", flash.Url);
            Assert.Equal(new DateTimeOffset(2026, 10, 24, 22, 0, 0, Vn), flash.EndsAt);
            Assert.Equal(2, flash.Products.Count); // disabled slots and slots without a link are dropped

            var oppo = flash.Products[0];
            Assert.Equal(11990000m, oppo.Price);
            Assert.Equal(15990000m, oppo.OriginalPrice);
            Assert.Equal("Sold 3/10", oppo.Description);
            Assert.Equal("https://cellphones.com.vn/oppo-find-x5-pro.html", oppo.Url);
            Assert.Equal("https://cdn2.cellphones.com.vn/358x/media/catalog/product/o/p/oppo.png", oppo.ImageUrl);
            Assert.Equal(570000m, flash.Products[1].Price); // hidden flash price → special price

            Assert.Equal("DEAL SỐC MỖI NGÀY", events[1].Title);
            Assert.Null(events[1].EndsAt);
            Assert.Equal(1, renderer.Calls);
        }

        [Fact]
        public async Task HomePageRenderedAtMostEveryTwoHours_DealReusedInBetween()
        {
            var renderer = new FakeRenderer();
            var time = new FixedTime { Now = During };
            var source = Source(ApiWithFlashSale(), renderer, time);

            await source.GetLiveEventsAsync();
            time.Now = During.AddMinutes(15);
            var second = await source.GetLiveEventsAsync();
            time.Now = During + CellphoneSEventSource.HomeRenderInterval;
            await source.GetLiveEventsAsync();

            Assert.Contains(second, e => e.Title == "DEAL SỐC MỖI NGÀY"); // reuses the old result, no render
            Assert.Equal(2, renderer.Calls);
        }

        [Fact]
        public async Task ApiFails_FallsBackToHomePageFlashSale()
        {
            var api = ApiWithFlashSale();
            api.Failure = new HttpRequestException("API đổi");
            var renderer = new FakeRenderer { Html = HomeHtml(withFlash: true) };

            var events = await Source(api, renderer, new FixedTime { Now = During }).GetLiveEventsAsync();

            Assert.Contains(events, e => e.Title == "FLASHSALE TỰU TRƯỜNG (20-22h 24/10)" && e.Products.Count == 4);
            Assert.Contains(events, e => e.Title == "DEAL SỐC MỖI NGÀY");
        }

        [Fact]
        public async Task ApiOk_HomePageFails_ReturnsFlashSaleAndPreviousDeal()
        {
            var api = ApiWithFlashSale();
            // The slot lasts until the next morning so it is still running after time moves forward 2 hours
            api.Groups["flashsale_cuoituan1_t7"] = new CellphoneSFlashSaleGroup
            {
                Ud = "flashsale_cuoituan1_t7",
                Title = "Flashsale Giá Sốc 2h",
                Programs = new[] { new CellphoneSFlashSaleProgram { Id = 461, Title = "20h-6h", IsActive = true, StartsAt = new(2026, 10, 24, 20, 0, 0, Vn), EndsAt = new(2026, 10, 25, 6, 0, 0, Vn) } }
            };
            var renderer = new FakeRenderer();
            var time = new FixedTime { Now = During };
            var source = Source(api, renderer, time);
            await source.GetLiveEventsAsync();

            renderer.Failure = new TimeoutException("Playwright timeout");
            time.Now = During + CellphoneSEventSource.HomeRenderInterval;
            var events = await source.GetLiveEventsAsync();

            Assert.Contains(events, e => e.Title.StartsWith("Flashsale"));
            Assert.Contains(events, e => e.Title == "DEAL SỐC MỖI NGÀY");

            // Old result too old → no longer used (rolling events expire on the sync side)
            time.Now = During + CellphoneSEventSource.HomeEventsMaxAge;
            var later = await source.GetLiveEventsAsync();
            Assert.DoesNotContain(later, e => e.Title == "DEAL SỐC MỖI NGÀY");
        }

        [Fact]
        public async Task ApiAndHomePageBothFail_Throws_SoNothingIsDeleted()
        {
            var api = ApiWithFlashSale();
            api.Failure = new HttpRequestException("API đổi");
            var renderer = new FakeRenderer { Failure = new TimeoutException("Playwright timeout") };

            await Assert.ThrowsAsync<TimeoutException>(() => Source(api, renderer, new FixedTime { Now = During }).GetLiveEventsAsync());
        }
    }
}
