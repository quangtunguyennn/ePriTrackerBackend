namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// How the app introduces itself to the platforms' servers (HttpClient requests; the Playwright browser is a real Chromium
    /// and keeps its own browser User-Agent).
    /// An honest User-Agent instead of pretending to be Chrome: firewalls notice a "Chrome" UA whose connection is not a browser
    /// and refuse it. Checked 06/12/2026 on the Tiki API: Chrome 120 UA → 403, this UA → 200 (HACOM showed the same on 28/11/2026);
    /// CellphoneS, GearVN and the HACOM deal API answer 200 with it too.
    /// If a platform refuses this UA, it does not allow the app – PlatformBlockTracker pauses it; no workaround.
    /// </summary>
    public static class ScraperIdentity
    {
        public const string UserAgent = "ePriTracker/1.0 (student price-tracking project; +https://github.com/quangtunguyennn/ePriTracker)";
    }
}
