using AVMTradeReporter.Middleware;
using AVMTradeReporter.Model.Data;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.Pool;
using AVMTradeReporter.Repository;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AVMTradeReporter.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/pool")]
    public class PoolController : ControllerBase
    {
        private readonly IPoolRepository _poolRepository;
        private readonly ILogger<PoolController> _logger;

        public PoolController(IPoolRepository poolRepository, ILogger<PoolController> logger)
        {
            _poolRepository = poolRepository;
            _logger = logger;
        }

        /// <summary>
        /// Get all pools or filter by protocol
        /// </summary>
        /// <param name="assetIdA">Filter by asset A ID. When used alone, matches pools where this asset is either A or B.</param>
        /// <param name="assetIdB">Filter by asset B ID. When used with assetIdA, requires exact asset pair match.</param>
        /// <param name="address">Filter by pool escrow address.</param>
        /// <param name="protocol">Optional protocol filter (Pact, Tiny, Biatec)</param>
        /// <param name="size">Number of pools to return (default: 100)</param>
        /// <param name="orderBy">Optional server-side ordering (TVL, Volume1H, Volume24H, Volume7D, LastUpdated). Defaults to LastUpdated (timestamp descending)</param>
        /// <param name="direction">Sort direction (default: Desc)</param>
        /// <returns>List of pools</returns>
        [HttpGet]
        public async Task<ActionResult<List<Pool>>> GetPools([FromQuery] ulong? assetIdA, [FromQuery] ulong? assetIdB, [FromQuery] string? address, [FromQuery] DEXProtocol? protocol = null, [FromQuery] int size = 100, [FromQuery] PoolOrderBy? orderBy = null, [FromQuery] SortDirection direction = SortDirection.Desc)
        {
            try
            {
                var pools = await _poolRepository.GetPoolsAsync(assetIdA, assetIdB, address, protocol, size, orderBy, direction, HttpContext.RequestAborted);
                return Ok(pools);
            }
            catch (Exception ex) when (!ClientDisconnectMiddleware.IsClientAbort(ex, HttpContext))
            {
                _logger.LogError(ex, "Failed to get pools");
                return StatusCode(500, new { error = "Failed to retrieve pools" });
            }
        }

        /// <summary>
        /// Get pool statistics
        /// </summary>
        /// <returns>Pool statistics</returns>
        [HttpGet("stats")]
        public async Task<ActionResult<object>> GetPoolStats([FromQuery] ulong? assetIdA, [FromQuery] ulong? assetIdB)
        {
            try
            {
                var totalCount = await _poolRepository.GetPoolCountAsync(HttpContext.RequestAborted);
                var allPools = await _poolRepository.GetPoolsAsync(assetIdA, assetIdB, null, size: int.MaxValue, cancellationToken: HttpContext.RequestAborted);

                var stats = new
                {
                    TotalPools = totalCount,
                    ProtocolStats = allPools
                        .GroupBy(p => p.Protocol)
                        .ToDictionary(g => g.Key.ToString(), g => g.Count()),
                    LastUpdated = allPools
                        .Where(p => p.Timestamp.HasValue)
                        .Max(p => p.Timestamp)
                };

                return Ok(stats);
            }
            catch (Exception ex) when (!ClientDisconnectMiddleware.IsClientAbort(ex, HttpContext))
            {
                _logger.LogError(ex, "Failed to get pool statistics");
                return StatusCode(500, new { error = "Failed to retrieve pool statistics" });
            }
        }
        /// <summary>
        /// Refresh a pool the indexer already knows from its on-chain state.
        /// </summary>
        /// <remarks>
        /// An address that cannot be the escrow of the application is a 400: for Biatec and Pact pools it must be the
        /// application address. Such a pool is read from chain even when it is not cached yet. A Tiny pool's address
        /// cannot be derived from an application id, so only a Tiny pool the indexer already knows, with the application
        /// id it is stored with, is refreshed (404 otherwise). A protocol that cannot be the known pool's is a 400.
        /// </remarks>
        /// <param name="protocol">Protocol whose pool processor reads the pool (Pact, Tiny, Biatec)</param>
        /// <param name="poolId">Application id of the pool</param>
        /// <param name="poolAddress">Escrow address of the pool</param>
        /// <returns>The refreshed pool</returns>
        /// <summary>
        /// Which processor may read a known pool. Its own protocol's - another one fails on the state layout after its
        /// algod reads. A pool labelled Scam (no processor) is never relabelled by the protocol it imitates. The stored
        /// label is not always right though, so the two corrections the periodic refresh makes are allowed here too:
        /// Tiny and Pact pools are read by each other's processor (old pools were registered under the wrong one), and a
        /// pool labelled with an application protocol whose address is not the application's can only be a Tiny pool.
        /// </summary>
        private static bool MayReloadAs(Pool known, DEXProtocol protocol)
        {
            if (known.Protocol == DEXProtocol.Scam || protocol == DEXProtocol.Scam) return false;
            if (known.Protocol == protocol) return true;
            if (known.Protocol == DEXProtocol.Tiny && protocol == DEXProtocol.Pact) return true;
            return protocol == DEXProtocol.Tiny && PoolAddressValidator.GetViolation(known) != null;
        }

        [HttpGet("reload")]
        public async Task<ActionResult<object>> Reload([FromQuery] DEXProtocol protocol, [FromQuery] ulong poolId, [FromQuery] string poolAddress)
        {
            try
            {
                // Everything below is caller input (any ARC-14 session may call this). Until issue #50 the address went
                // straight to the processor, which stored the application's state under whatever string was given.
                var violation = PoolAddressValidator.GetViolation(protocol, poolAddress, poolId);
                if (violation != null)
                {
                    return BadRequest(new { error = "Invalid pool: " + violation });
                }
                var known = _poolRepository.GetCachedPool(poolAddress);
                if (known == null)
                {
                    // An application pool is proven by the check above (the address IS the application's), so reading it
                    // from chain cannot store anything under a made up key - and a real pool may be missing from this
                    // pod's cache. Nothing proves a Tiny address: only known Tiny pools are refreshed.
                    if (!PoolAddressValidator.IsApplicationEscrowProtocol(protocol))
                    {
                        return NotFound(new { error = "Pool not found" });
                    }
                }
                else
                {
                    // with the application id of the cached pool, so that one pool's record can never be filled with the
                    // state of another application
                    if (known.PoolAppId != poolId)
                    {
                        return NotFound(new { error = "Pool not found" });
                    }
                    if (!MayReloadAs(known, protocol))
                    {
                        return BadRequest(new { error = "The pool is not a pool of the given protocol" });
                    }
                }
                var processor = _poolRepository.GetPoolProcessor(protocol);
                if (processor == null)
                {
                    return BadRequest(new { error = "No pool processor for the protocol" });
                }
                return Ok(await processor.LoadPoolAsync(poolAddress, poolId));
            }
            catch (InvalidPoolAddressException ex)
            {
                return BadRequest(new { error = "Invalid pool: " + ex.Message });
            }
            catch (Exception ex) when (!ClientDisconnectMiddleware.IsClientAbort(ex, HttpContext))
            {
                _logger.LogError(ex, "Failed to reload pool");
                return StatusCode(500, new { error = "Failed to reload pool" });
            }
        }
    }
}