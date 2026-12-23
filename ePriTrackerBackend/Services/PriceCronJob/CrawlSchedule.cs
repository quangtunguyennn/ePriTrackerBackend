using ePriTrackerBackend.Models.Entities;

namespace ePriTrackerBackend.Services.PriceCronJob
{
    /// <summary>
    /// When a tracked product is checked again. Rule: check often enough to report a deal while at least half of it is still
    /// left, and no more often – every check is a request to the store, and stores block clients that ask too often.
    /// So the interval is half of the shortest deal worth catching at that distance from a target:
    /// <code>
    /// Tier  Meaning                                                        Every    Catches a deal lasting
    ///  0    price at or below the highest target (each further drop alerts)  30 min   1 hour or more
    ///  1    highest target within 5%, or more than 50 trackers               1 h      2 hours or more
    ///  2    within 15%, more than 20 trackers, no target set, no price yet   2 h      4 hours or more
    ///  3    every target more than 15% below the price                       12 h     a day or more (night + afternoon)
    ///  4    nobody tracks it                                                 not checked until someone tracks it again
    /// </code>
    /// A user without a target gets no alert, so the price shown on the site is their only signal: kept within 2 hours.
    /// Adjustments: a price unchanged for <see cref="StablePriceAfter"/> → tiers 2–3 half as often (at the slowest once a night);
    /// out of stock → not more often than every <see cref="OutOfStockMinMinutes"/> minutes (nothing to buy; tiers 0–1 slow down to
    /// 2 hours and still see a restock within 2 hours). Deals shorter than an hour (flash sales) are not caught by polling: <see cref="SaleCrawlTrigger"/>
    /// checks a tracked product as soon as a store's sale page lists it at a lower price.
    /// </summary>
    public static class CrawlSchedule
    {
        public const int TargetReachedMinutes = 30;
        public const int VeryCloseMinutes = 60;
        public const int CloseMinutes = 120;
        public const int FarMinutes = 720;

        /// <summary>
        /// Longest interval: every tracked product is checked at least once a day. Daily checks land in <see cref="NightWindow"/>
        /// every night, so two of them are 19 to 30 hours apart (24 on average) – see <see cref="PlanNext"/>.
        /// </summary>
        public const int MaxIntervalMinutes = 1440;

        public const int OutOfStockMinMinutes = 120;

        public const decimal VeryCloseGap = 0.05m;
        public const decimal CloseGap = 0.15m;
        public const int VeryPopularTrackers = 50;
        public const int PopularTrackers = 20;

        public const int UntrackedTier = 4;

        /// <summary>A price unchanged for this long counts as stable (see <see cref="AdjustInterval"/>).</summary>
        public static readonly TimeSpan StablePriceAfter = TimeSpan.FromDays(14);

        /// <summary>
        /// Spread of the next check: ±10% of the interval. Products added or checked together would otherwise stay due in the same
        /// minute forever and reach a store in bursts; a small random offset spreads them out over time.
        /// </summary>
        public const double ScheduleJitter = 0.10;

        /// <summary>
        /// Checks 12 hours or more apart are placed in quiet windows (Vietnam time) instead of at a random hour: at night, when
        /// stores are quietest and right after midnight sales start, and in the afternoon, after the morning price updates and
        /// before the evening shopping peak. Twice-daily checks use both windows, daily checks only the night one.
        /// </summary>
        public static readonly (int StartHour, int EndHour) NightWindow = (1, 6);
        public static readonly (int StartHour, int EndHour) AfternoonWindow = (13, 18);

        private static readonly TimeZoneInfo VietnamTz = FindVietnamTimeZone();

        private static TimeZoneInfo FindVietnamTimeZone()
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
            catch { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
        }

        public static DateTimeOffset ToVietnamTime(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, VietnamTz);

        public static DateTimeOffset NowVietnam() => ToVietnamTime(DateTimeOffset.UtcNow);

        /// <summary>Tier and base interval from the price, the highest target of all trackers and the number of trackers.</summary>
        /// <returns>Interval 0 for tier 4 (not checked).</returns>
        public static (int Tier, int IntervalMinutes) CalculateTier(decimal latestPrice, decimal? highestTarget, int trackers)
        {
            if (trackers <= 0) return (UntrackedTier, 0);

            bool hasTarget = highestTarget > 0 && latestPrice > 0;
            decimal gap = hasTarget ? (latestPrice - highestTarget.Value) / latestPrice : decimal.MaxValue;

            if (hasTarget && gap <= 0) return (0, TargetReachedMinutes);
            if (gap <= VeryCloseGap || trackers > VeryPopularTrackers) return (1, VeryCloseMinutes);
            if (!hasTarget || gap <= CloseGap || trackers > PopularTrackers) return (2, CloseMinutes);
            return (3, FarMinutes);
        }

        /// <summary>
        /// Stable price → tiers 2–3 half as often (tiers 0–1 keep their pace: an alert is due or close, it must not come late).
        /// Out of stock → not more often than <see cref="OutOfStockMinMinutes"/>. Never more than <see cref="MaxIntervalMinutes"/>.
        /// </summary>
        public static int AdjustInterval(int tier, int intervalMinutes, bool inStock, TimeSpan sinceLastPriceChange)
        {
            if (tier == UntrackedTier) return intervalMinutes;

            int minutes = intervalMinutes;
            if (tier is 2 or 3 && sinceLastPriceChange >= StablePriceAfter) minutes *= 2;
            if (!inStock) minutes = Math.Max(minutes, OutOfStockMinMinutes);
            return Math.Min(minutes, MaxIntervalMinutes);
        }

        /// <summary>Tier and adjusted interval of a product, from its stored price, highest target and tracker count.</summary>
        public static (int Tier, int IntervalMinutes) For(Product product, DateTimeOffset now)
        {
            var (tier, interval) = CalculateTier(product.LatestPrice ?? 0, product.MaxTargetPrice, product.ActiveTrackersCount);
            return (tier, AdjustInterval(tier, interval, product.IsInStock, now - LastPriceChange(product, now)));
        }

        /// <summary>Product just checked at <paramref name="now"/> (Vietnam time): stores its tier, interval and next check.</summary>
        public static void ApplyAfterCheck(Product product, DateTimeOffset now)
        {
            var (tier, interval) = For(product, now);
            product.CurrentTier = tier;
            product.CrawlIntervalMinutes = interval; // the interval actually used
            product.NextCrawlAt = tier == UntrackedTier ? null : PlanNext(now, interval);
        }

        /// <summary>A check placed in a quiet window is never sooner than this after the previous check.</summary>
        public static readonly TimeSpan MinGapToWindowCheck = TimeSpan.FromHours(6);

        /// <summary>
        /// Next check after a check at <paramref name="from"/> (Vietnam time): interval ± <see cref="ScheduleJitter"/>. From 12 hours
        /// on, a random time inside a quiet window instead: the last window that opens by the time the check is due (and ends at least
        /// <see cref="MinGapToWindowCheck"/> after this check), or the first one after that time when none does. So twice-daily checks
        /// take turns between the night and the afternoon (6 to 18 hours apart) and daily checks land in the next night, whatever the
        /// hour of this check – no night is skipped (at most 30 hours apart).
        /// </summary>
        public static DateTimeOffset PlanNext(DateTimeOffset from, int intervalMinutes)
        {
            if (intervalMinutes < FarMinutes)
                return from.AddMinutes(Jittered(intervalMinutes));

            var windows = intervalMinutes >= MaxIntervalMinutes
                ? new[] { NightWindow }
                : new[] { NightWindow, AfternoonWindow };
            var due = from.AddMinutes(intervalMinutes);
            var earliest = from + MinGapToWindowCheck;
            var fromDay = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, from.Offset);

            (DateTimeOffset Start, DateTimeOffset End)? lastByDue = null, firstAfterDue = null;
            for (int day = -1; day <= 2; day++)
            {
                foreach (var (startHour, endHour) in windows)
                {
                    var start = fromDay.AddDays(day).AddHours(startHour);
                    var end = fromDay.AddDays(day).AddHours(endHour);
                    if (end <= earliest) continue; // too soon after this check

                    if (start <= due)
                    {
                        if (lastByDue == null || start > lastByDue.Value.Start) lastByDue = (start, end);
                    }
                    else if (firstAfterDue == null || start < firstAfterDue.Value.Start)
                    {
                        firstAfterDue = (start, end);
                    }
                }
            }

            var (windowStart, windowEnd) = lastByDue ?? firstAfterDue!.Value; // days up to +2 always hold a window after the due time
            var lower = windowStart < earliest ? earliest : windowStart;
            return lower.AddMinutes(Random.Shared.NextDouble() * (windowEnd - lower).TotalMinutes);
        }

        /// <summary><paramref name="minutes"/> ± <see cref="ScheduleJitter"/> (uniform).</summary>
        public static double Jittered(double minutes)
            => minutes * (1 + (Random.Shared.NextDouble() * 2 - 1) * ScheduleJitter);

        // Last price change; products that never changed count from when they were added (AddedAt is stored in Vietnam time)
        private static DateTimeOffset LastPriceChange(Product product, DateTimeOffset now)
            => product.LastUpdatedAt
               ?? (product.AddedAt is { } added ? new DateTimeOffset(DateTime.SpecifyKind(added, DateTimeKind.Unspecified), now.Offset) : now);
    }
}
