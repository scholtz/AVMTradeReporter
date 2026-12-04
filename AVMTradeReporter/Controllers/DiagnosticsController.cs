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
        /// every visitor shares one rate limit bucket. See docs/CLIENT_IP.md. Deliberately returns only the caller's
        /// own resolved address, never the raw forwarded-for chain (that would expose internal proxy addresses).
        /// </summary>
        [HttpGet("client-ip")]
        [AllowAnonymous]
        public IActionResult GetClientIp()
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(new ClientIpDiagnostics { ClientIp = ApiRateLimitPartitioner.ClientIp(HttpContext) });
        }

        public sealed class ClientIpDiagnostics
        {
            /// <summary>Resolved client address (after forwarded-header processing).</summary>
            public string ClientIp { get; init; } = string.Empty;
        }
    }
}
