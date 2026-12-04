using AVMTradeReporter.Model.Configuration;
using System.Threading.RateLimiting;

namespace AVMTradeReporter.Middleware
{
    /// <summary>
    /// Chooses the global rate limiter bucket for a request. All buckets are fixed 1-minute windows:
    /// <list type="bullet">
    /// <item><c>/health</c> - unlimited (polled every few seconds by k8s probes and the uptime monitor).</item>
    /// <item><c>/api/coingecko/*</c> - own large per-IP bucket (CoinGecko's indexer polls every ~2 s).</item>
    /// <item><c>/api/asset/image/*</c> - own large per-IP bucket (pages embed dozens of icons as &lt;img&gt;).</item>
    /// <item>valid ARC-14 token - per Algorand address, so one busy caller can't starve another.</item>
    /// <item>everything else - per client IP.</item>
    /// </list>
    /// Public endpoints with their own bucket are checked before the authenticated tier, so a caller that happens
    /// to send a token never lands in a smaller bucket.
    /// </summary>
    public static class ApiRateLimitPartitioner
    {
        public static RateLimitPartition<string> GetPartition(HttpContext httpContext, AppConfiguration? appConfig)
        {
            var path = httpContext.Request.Path;
            if (path.StartsWithSegments("/health"))
            {
                return RateLimitPartition.GetNoLimiter("health");
            }

            var clientIp = ClientIp(httpContext);
            var limits = appConfig?.RateLimit ?? new RateLimitConfiguration();

            if (path.StartsWithSegments("/api/coingecko"))
            {
                return FixedWindow($"coingecko:{clientIp}", appConfig?.CoinGecko?.RateLimitPerMinute ?? 1200);
            }

            if (path.StartsWithSegments("/api/asset/image"))
            {
                return FixedWindow($"image:{clientIp}", limits.AssetImagePerMinute);
            }

            // AlgorandAuthenticationHandlerV2 only succeeds (IsAuthenticated == true) for a
            // validly signed ARC-14 transaction - EmptySuccessOnFailure (which would instead
            // return a "successful" ticket with an empty identity on a missing/bad token) is
            // not set in appsettings.json and defaults to false, so this is a reliable signal
            // here. On success ClaimTypes.Name is the caller's Algorand address (see
            // AlgorandAuthenticationHandlerV2.VerifyCommon in the AlgorandAuthenticationDotNet
            // package source).
            var address = httpContext.User?.Identity?.IsAuthenticated == true
                ? httpContext.User.Identity.Name
                : null;
            if (!string.IsNullOrWhiteSpace(address))
            {
                // sending a token must never shrink a caller's budget, whatever the configuration says
                return FixedWindow($"auth:{address}", Math.Max(limits.AuthenticatedPerMinute, limits.AnonymousPerMinute));
            }

            return FixedWindow($"anon:{clientIp}", limits.AnonymousPerMinute);
        }

        /// <summary>
        /// The client address after <c>UseForwardedHeaders</c> has applied <c>X-Forwarded-For</c>.
        /// </summary>
        public static string ClientIp(HttpContext httpContext) =>
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        private static RateLimitPartition<string> FixedWindow(string key, int permitsPerMinute) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, permitsPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });
    }
}
