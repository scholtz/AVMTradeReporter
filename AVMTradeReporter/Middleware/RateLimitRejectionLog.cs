namespace AVMTradeReporter.Middleware
{
    /// <summary>
    /// Logs rate-limit rejections with the resolved client IP and the forwarded-for chain the proxy sent, so it is
    /// visible when every visitor appears under the same address (load balancer not passing the client IP, see
    /// docs/CLIENT_IP.md). Sampled: at most one line per <see cref="Interval"/>, carrying the number of rejections
    /// suppressed since the previous line, so a flood can't grow the logs at the attacker's request rate.
    /// </summary>
    public sealed class RateLimitRejectionLog
    {
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

        private readonly TimeProvider _timeProvider;
        private long _nextLogTicks;
        private long _suppressed;

        public RateLimitRejectionLog(TimeProvider? timeProvider = null)
        {
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Records a rejection; returns true (and the number suppressed since the last logged one) when this one
        /// should be logged.
        /// </summary>
        public bool ShouldLog(out long suppressedSinceLast)
        {
            var now = _timeProvider.GetUtcNow().UtcTicks;
            var next = Interlocked.Read(ref _nextLogTicks);
            if (now >= next && Interlocked.CompareExchange(ref _nextLogTicks, now + Interval.Ticks, next) == next)
            {
                suppressedSinceLast = Interlocked.Exchange(ref _suppressed, 0);
                return true;
            }
            Interlocked.Increment(ref _suppressed);
            suppressedSinceLast = 0;
            return false;
        }

        /// <param name="httpContext">The rejected request.</param>
        /// <param name="loggerFactory">Only invoked when this rejection is actually logged.</param>
        public void Record(HttpContext httpContext, Func<ILogger> loggerFactory)
        {
            if (!ShouldLog(out var suppressed))
            {
                return;
            }
            // After UseForwardedHeaders: RemoteIpAddress is the client address taken from X-Forwarded-For,
            // X-Original-For holds the connection's own peer (the ingress-nginx pod), and X-Forwarded-For keeps any
            // entries beyond ForwardLimit (e.g. a client-supplied value nginx appended to).
            loggerFactory().LogWarning(
                "Rate limit exceeded for {Path} from {ClientIp} (proxy peer: {ProxyPeer}, unconsumed X-Forwarded-For: {ForwardedFor}); {Suppressed} more rejections since the last report",
                httpContext.Request.Path.Value,
                ApiRateLimitPartitioner.ClientIp(httpContext),
                httpContext.Request.Headers["X-Original-For"].ToString(),
                httpContext.Request.Headers["X-Forwarded-For"].ToString(),
                suppressed);
        }
    }
}
