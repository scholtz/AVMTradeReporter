namespace AVMTradeReporter.Model.Configuration
{
    /// <summary>
    /// Fixed 1-minute-window budgets of the global rate limiter. Anonymous buckets are partitioned by client IP, so
    /// they only work per visitor when the real client address reaches the app (Hetzner LB proxy protocol +
    /// ingress-nginx <c>use-proxy-protocol</c>, see docs/CLIENT_IP.md). As of 2026-12-04 that is NOT the case: the API
    /// sees every visitor as the load balancer's address (verified with /api/diagnostics/client-ip, #47), so each
    /// "per-IP" bucket is effectively site-wide. The anonymous and image defaults are sized for that (interim) - lower
    /// them again once the client IP is preserved.
    /// </summary>
    public class RateLimitConfiguration
    {
        /// <summary>
        /// Requests per minute and client IP for unauthenticated traffic (no or invalid ARC-14 token) that has no
        /// dedicated bucket below.
        /// </summary>
        public int AnonymousPerMinute { get; set; } = 600;

        /// <summary>
        /// Requests per minute and Algorand address for callers holding a valid ARC-14 token. Never below
        /// <see cref="AnonymousPerMinute"/>: sending a token must not shrink a caller's budget.
        /// </summary>
        public int AuthenticatedPerMinute { get; set; } = 600;

        /// <summary>
        /// Requests per minute and client IP for <c>/api/asset/image/*</c>. It has its own bucket because a single
        /// page (Assets, Pools, Trades) embeds dozens of icons as plain &lt;img&gt; tags, so sharing the anonymous
        /// budget (60/min at the time of #47) used it up with one page view and the icons came back as 429. The
        /// endpoint serves cache hits from disk; cache misses are bounded separately by
        /// <see cref="AssetImageResolvesPerMinute"/>.
        /// </summary>
        public int AssetImagePerMinute { get; set; } = 20000;

        /// <summary>
        /// Process-wide budget of upstream icon resolutions per minute for ids that have no cache file yet
        /// (Tinyman/Pera requests, asset lookups, cache writes). Over budget, requests get a placeholder and nothing
        /// is persisted, so a client walking random asset ids can't turn the generous image budget into
        /// provider traffic (getting our egress IP throttled) or volume growth. A cold cache fills at up to this many
        /// icons a minute.
        /// </summary>
        public int AssetImageResolvesPerMinute { get; set; } = 300;

        /// <summary>
        /// Separate process-wide budget for re-resolving ids that already have a cache file (stale icons, expired
        /// misses). Kept apart from <see cref="AssetImageResolvesPerMinute"/> so never-seen (e.g. random) ids can't
        /// starve the refresh of real assets - random unknown ids never get a cache file.
        /// </summary>
        public int AssetImageRefreshesPerMinute { get; set; } = 300;
    }
}
