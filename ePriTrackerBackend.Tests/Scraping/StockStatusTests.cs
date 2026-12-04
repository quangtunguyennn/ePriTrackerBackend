using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Tiki;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>Agreed in-stock/out-of-stock rules (20/10/2026).</summary>
    public class StockStatusTests
    {
        [Theory]
        [InlineData(1000, true, true)]
        [InlineData(1000, null, true)]   // platform gives no status + has a price → in stock
        [InlineData(1000, false, false)] // platform says out of stock even with a price
        [InlineData(0, true, false)]     // no price → out of stock
        [InlineData(null, null, false)]
        public void ScrapedProduct_IsInStock(int? price, bool? available, bool expected)
        {
            Assert.Equal(expected, new ScrapedProduct { Price = price, IsAvailable = available }.IsInStock);
        }

        [Theory]
        [InlineData("available", true)]
        [InlineData("AVAILABLE", true)]
        [InlineData("out_of_stock", false)]
        [InlineData("discontinue", false)]
        [InlineData("discontinued", false)]
        [InlineData("upcoming", false)] // coming soon – agreed to count as out of stock
        [InlineData("gia_tri_la", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void Tiki_InventoryStatus(string? status, bool? expected)
        {
            Assert.Equal(expected, TikiScraper.ParseInventoryStatus(status!));
        }

        [Theory]
        [InlineData("https://schema.org/InStock", true)]
        [InlineData("http://schema.org/InStock", true)]
        [InlineData("InStock", true)]
        [InlineData("https://schema.org/LimitedAvailability", true)]
        [InlineData("https://schema.org/OutOfStock", false)]
        [InlineData("https://schema.org/SoldOut", false)]
        [InlineData("https://schema.org/Discontinued", false)]
        [InlineData("https://schema.org/PreOrder", false)] // pre-order = not in stock yet (like Tiki's "upcoming")
        [InlineData("https://schema.org/GiaTriLa", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void CellphoneS_Availability(string? availability, bool? expected)
        {
            Assert.Equal(expected, CellphoneSScraper.ParseAvailability(availability!));
        }
    }
}
