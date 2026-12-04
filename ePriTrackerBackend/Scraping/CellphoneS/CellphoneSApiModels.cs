namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>A product returned by the CellphoneS search / category API.</summary>
    public sealed class CellphoneSApiProduct
    {
        public long ProductId { get; init; }
        public string Name { get; init; }
        /// <summary>Relative path, e.g. "laptop-asus-tuf-gaming-a16-fa607nuq-rl007w.html".</summary>
        public string UrlPath { get; init; }
        /// <summary>Displayed selling price. 0 = not for sale (out of stock / discontinued).</summary>
        public decimal DisplayPrice { get; init; }
        /// <summary>Original price (before discount).</summary>
        public decimal RootPrice { get; init; }
        /// <summary>Relative image path, e.g. "/t/e/text_d_i_9_23.png".</summary>
        public string Thumbnail { get; init; }
        /// <summary>"Mới" (new) / "Cũ" (used). Null when the API does not return it.</summary>
        public string Condition { get; init; }
    }

    public sealed class CellphoneSFlashSaleProgram
    {
        public int Id { get; init; }
        /// <summary>Slot name, e.g. "20-22h 24/10".</summary>
        public string Title { get; init; }
        public bool IsActive { get; init; }
        public DateTimeOffset StartsAt { get; init; }
        public DateTimeOffset EndsAt { get; init; }
    }

    public sealed class CellphoneSFlashSaleGroup
    {
        public string Ud { get; init; }
        /// <summary>Program name, e.g. "Flashsale Giá Sốc 2h".</summary>
        public string Title { get; init; }
        public IReadOnlyList<CellphoneSFlashSaleProgram> Programs { get; init; } = Array.Empty<CellphoneSFlashSaleProgram>();
    }

    public sealed class CellphoneSFlashSaleSlot
    {
        public long ProductId { get; init; }
        public string Name { get; init; }
        public string Thumbnail { get; init; }
        public bool IsActive { get; init; }
        public int Sold { get; init; }
        public int MaxSlot { get; init; }
        public decimal NormalPrice { get; init; }
        public decimal SpecialPrice { get; init; }
        /// <summary>Flash sale price. 0 before the slot opens (CellphoneS hides the price until the slot starts).</summary>
        public decimal FlashPrice { get; init; }
    }

    /// <summary>A hot sale group on the home page (tabs "BẮT NHỊP SĂN DEAL", "HOT SALE CUỐI TUẦN" – config config_hotsale_flashsale).</summary>
    public sealed class CellphoneSHotSaleGroupRef
    {
        /// <summary>Group ID for sale_off_group, e.g. "pk_flash_sale".</summary>
        public string GroupUd { get; init; }

        /// <summary>Display name, e.g. "HOT SALE CUỐI TUẦN – Phụ kiện, PC" or "BẮT NHỊP SĂN DEAL".</summary>
        public string Title { get; init; }
    }

    /// <summary>sale_off_group: time-limited discounted products (hot sale), priced per region.</summary>
    public sealed class CellphoneSSaleOffGroup
    {
        public string Ud { get; init; }
        public string Name { get; init; }
        public DateTimeOffset? FromDate { get; init; }
        public DateTimeOffset? ToDate { get; init; }
        public IReadOnlyList<CellphoneSSaleOffItem> Items { get; init; } = Array.Empty<CellphoneSSaleOffItem>();
    }

    public sealed class CellphoneSSaleOffItem
    {
        public long ProductId { get; init; }

        /// <summary>Hot sale price for the default province's region (HCMC → South), falling back to the North.</summary>
        public decimal SalePrice { get; init; }

        /// <summary>Note / gift (usually empty).</summary>
        public string Note { get; init; }
    }
}
