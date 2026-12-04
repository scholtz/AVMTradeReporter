using AVMTradeReporter.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AVMTradeReporter.Controllers
{
    /// <summary>
    /// Operational diagnostics. Not part of the public API contract (hidden from Swagger).
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class DiagnosticsController : ControllerBase
    {
        /// <summary>
        /// Echoes the client address the app resolved for this request: the address the per-IP rate limit buckets
        /// are keyed by. Open it from two different networks: if both show the same (private / load balancer)
        /// address instead of each caller's public IP, the real client IP is lost before it reaches the app and
        /// every visitor shares one rate limit bucket. See docs/CLIENT_IP.md.
        /// </summary>
        [HttpGet("client-ip")]
        [AllowAnonymous]
        public IActionResult GetClientIp()
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(new ClientIpDiagnostics
            {
                ClientIp = ApiRateLimitPartitioner.ClientIp(HttpContext),
                // UseForwardedHeaders moves the X-Forwarded-For entries it consumed into X-Original-For
                OriginalForwardedFor = Request.Headers["X-Original-For"].ToString(),
                ForwardedFor = Request.Headers["X-Forwarded-For"].ToString(),
                Scheme = Request.Scheme,
            });
        }

        public sealed class ClientIpDiagnostics
        {
            /// <summary>Resolved client address (after forwarded-header processing).</summary>
            public string ClientIp { get; init; } = string.Empty;
            /// <summary>X-Forwarded-For value the proxy sent, as consumed by the forwarded-headers middleware.</summary>
            public string OriginalForwardedFor { get; init; } = string.Empty;
            /// <summary>Remaining (unconsumed) X-Forwarded-For entries, if any.</summary>
            public string ForwardedFor { get; init; } = string.Empty;
            /// <summary>Request scheme after X-Forwarded-Proto processing.</summary>
            public string Scheme { get; init; } = string.Empty;
        }
    }
}
