using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;

namespace AVMTradeReporter.Repository
{
    /// <summary>
    /// Decides whether a pool is big enough for its trades to write OHLC candles (issue #64,
    /// <see cref="Model.Configuration.AppConfiguration.OhlcMinPoolDepthFraction"/>).
    ///
    /// A pool is measured by what cannot be faked: for the USD series of an asset, the USD value of the TRUSTED asset on the
    /// other side of the pool; for the pair series, the geometric mean of both real reserves (no price needed, both pools hold
    /// the same two assets). The biggest pools come from one scan of the pool cache per <see cref="MaxAge"/>, so a trade costs
    /// dictionary lookups only - the indexer replays tens of thousands of trades when it catches up.
    ///
    /// Whatever cannot be measured passes: an unknown pool, unresolved decimals, no bigger pool to compare with.
    /// </summary>
    internal sealed class PoolDepthIndex
    {
        internal readonly record struct Gate(bool UsdA, bool UsdB, bool Pair)
        {
            public static readonly Gate Open = new(true, true, true);
        }

        private sealed record Snapshot(DateTimeOffset BuiltAt, Dictionary<ulong, decimal> AnchorPrices, Dictionary<ulong, decimal> BiggestByAsset, Dictionary<(ulong, ulong), double> BiggestByPair);

        internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

        private readonly IPoolRepository _pools;
        private readonly decimal _minFraction;
        private readonly IReadOnlyCollection<ulong> _trustedAssetIds;
        private readonly Func<ulong, Task<decimal?>> _anchorPrice;
        private readonly SemaphoreSlim _buildLock = new(1, 1);
        private volatile Snapshot? _snapshot;

        public PoolDepthIndex(IPoolRepository pools, decimal minFraction, IReadOnlyCollection<ulong> trustedAssetIds, Func<ulong, Task<decimal?>> anchorPrice)
        {
            _pools = pools;
            _minFraction = minFraction;
            _trustedAssetIds = trustedAssetIds;
            _anchorPrice = anchorPrice;
        }

        /// <summary>Which series of the pair <paramref name="aId"/> &lt; <paramref name="bId"/> a trade in the pool may write.</summary>
        public async Task<Gate> CheckAsync(string poolAddress, ulong aId, ulong bId)
        {
            var pool = _pools.GetCachedPool(poolAddress);
            if (pool == null || !TryGetReserves(pool, out var first, out var second, out var realFirst, out var realSecond)) return Gate.Open;
            // the trade's assets are not the pool's: nothing to compare
            if (Math.Min(first, second) != aId || Math.Max(first, second) != bId) return Gate.Open;
            var (realA, realB) = first == aId ? (realFirst, realSecond) : (realSecond, realFirst);

            var snapshot = await GetSnapshotAsync();
            return new Gate(
                UsdA: IsUsdDeepEnough(snapshot, aId, bId, realB),
                UsdB: IsUsdDeepEnough(snapshot, bId, aId, realA),
                Pair: !snapshot.BiggestByPair.TryGetValue((aId, bId), out var biggestPair) || PairDepth(realA, realB) >= biggestPair * (double)_minFraction);
        }

        private bool IsUsdDeepEnough(Snapshot snapshot, ulong assetId, ulong counterId, decimal realCounter)
        {
            if (!snapshot.AnchorPrices.TryGetValue(counterId, out var counterPrice)) return true; // writes no USD candle anyway
            return !snapshot.BiggestByAsset.TryGetValue(assetId, out var biggest) || realCounter * counterPrice >= biggest * _minFraction;
        }

        private async Task<Snapshot> GetSnapshotAsync()
        {
            var current = _snapshot;
            if (current != null && DateTimeOffset.UtcNow - current.BuiltAt < MaxAge) return current;
            // one builder at a time; the others go on with the previous snapshot, only the very first build is waited for
            if (current != null)
            {
                if (!await _buildLock.WaitAsync(0)) return current;
            }
            else
            {
                await _buildLock.WaitAsync();
            }
            try
            {
                current = _snapshot;
                if (current != null && DateTimeOffset.UtcNow - current.BuiltAt < MaxAge) return current;
                return _snapshot = await BuildAsync();
            }
            finally
            {
                _buildLock.Release();
            }
        }

        private async Task<Snapshot> BuildAsync()
        {
            var prices = new Dictionary<ulong, decimal>();
            foreach (var id in _trustedAssetIds)
            {
                if (await _anchorPrice(id) is > 0 and var price) prices[id] = price;
            }

            var byAsset = new Dictionary<ulong, decimal>();
            var byPair = new Dictionary<(ulong, ulong), double>();
            foreach (var address in _pools.GetAllPoolAddresses())
            {
                var pool = _pools.GetCachedPool(address);
                // a price wall or an out-of-range pool holds its whole balance on one side: it is no market to measure others by
                if (pool == null || pool.HasZeroWidthPriceRange || pool.IsDepletedSingleSided) continue;
                if (!TryGetReserves(pool, out var first, out var second, out var realFirst, out var realSecond)) continue;

                RaiseTo(byAsset, first, second, realSecond);
                RaiseTo(byAsset, second, first, realFirst);
                var pair = first < second ? (first, second) : (second, first);
                var depth = PairDepth(realFirst, realSecond);
                if (depth > 0 && (!byPair.TryGetValue(pair, out var biggest) || depth > biggest)) byPair[pair] = depth;
            }
            return new Snapshot(DateTimeOffset.UtcNow, prices, byAsset, byPair);

            void RaiseTo(Dictionary<ulong, decimal> target, ulong assetId, ulong counterId, decimal realCounter)
            {
                if (!prices.TryGetValue(counterId, out var price)) return;
                var usd = realCounter * price;
                if (usd > 0 && (!target.TryGetValue(assetId, out var biggest) || usd > biggest)) target[assetId] = usd;
            }
        }

        private static bool TryGetReserves(Pool pool, out ulong first, out ulong second, out decimal realFirst, out decimal realSecond)
        {
            first = pool.AssetIdA ?? 0;
            second = pool.AssetIdB ?? 0;
            realFirst = realSecond = 0;
            if (!pool.AssetIdA.HasValue || !pool.AssetIdB.HasValue || first == second) return false;
            // Biatec keeps its amounts in a fixed scale; elsewhere amounts without decimals are off by powers of ten
            if (pool.Protocol != DEXProtocol.Biatec && (!pool.AssetADecimals.HasValue || !pool.AssetBDecimals.HasValue)) return false;
            realFirst = pool.RealAmountA;
            realSecond = pool.RealAmountB;
            return true;
        }

        private static double PairDepth(decimal realA, decimal realB) => Math.Sqrt((double)realA * (double)realB);
    }
}
