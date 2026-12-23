using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Services.ScamRating;

namespace AVMTradeReporter.Repository
{
    /// <summary>
    /// Decides whether a pool is big enough for its trades to write OHLC candles (issue #64,
    /// <see cref="Model.Configuration.AppConfiguration.OhlcMinPoolDepthFraction"/>).
    ///
    /// Both sides of a pool are valued at the pool's own price: in the TRUSTED asset of the other side (times its USD price)
    /// for the USD series of an asset; see <see cref="IsPairDeepEnough"/> for the pair series. In a full-range pool the two sides are
    /// worth the same; a concentrated pool near the edge of its range, or a price wall, holds nearly everything on one side.
    /// Hence the two readings:
    /// - the pool of the trade counts with its LARGER side: a million ALGO waiting at the range edge is no dust pool;
    /// - the yardstick ("the biggest pool") counts with its SMALLER side: a one-sided order must not silence the real market.
    ///
    /// The yardsticks come from one scan of the pool cache per <see cref="MaxAge"/>, so a trade costs dictionary lookups only -
    /// the indexer replays tens of thousands of trades when it catches up.
    /// </summary>
    internal sealed class PoolDepthIndex
    {
        internal readonly record struct Gate(bool UsdA, bool UsdB, bool Pair)
        {
            public static readonly Gate Open = new(true, true, true);
            public static readonly Gate Closed = new(false, false, false);
        }

        /// <summary>The value of both sides of a pool (or of one of them), once in units of asset A, once in units of asset B.</summary>
        private readonly record struct Depth(double InA, double InB);

        private sealed record Snapshot(DateTimeOffset BuiltAt, Dictionary<ulong, double> AnchorPrices, Dictionary<ulong, double> BiggestByAsset, Dictionary<(ulong, ulong), Depth> BiggestByPair);

        internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

        private readonly IPoolRepository _pools;
        private readonly double _minFraction;
        private readonly IReadOnlySet<ulong> _trustedAssetIds;
        private readonly Func<ulong, Task<decimal?>> _anchorPrice;
        private readonly SemaphoreSlim _buildLock = new(1, 1);
        private volatile Snapshot? _snapshot;

        public PoolDepthIndex(IPoolRepository pools, decimal minFraction, IReadOnlySet<ulong> trustedAssetIds, Func<ulong, Task<decimal?>> anchorPrice)
        {
            _pools = pools;
            _minFraction = (double)minFraction;
            _trustedAssetIds = trustedAssetIds;
            _anchorPrice = anchorPrice;
        }

        /// <summary>Which series of the pair <paramref name="aId"/> &lt; <paramref name="bId"/> a trade in the pool may write.</summary>
        /// <param name="trade">The trade.</param>
        /// <param name="aId">Lower asset id of the pair.</param>
        /// <param name="bId">Higher asset id of the pair.</param>
        /// <param name="decimalsA">Decimals of A, for a pool stored without them: a new pool is cached before they are resolved.</param>
        /// <param name="decimalsB">Decimals of B.</param>
        public async Task<Gate> CheckAsync(Trade trade, ulong aId, ulong bId, ulong? decimalsA, ulong? decimalsB)
        {
            var snapshot = await GetSnapshotAsync();
            Depth depth;
            var pool = _pools.GetCachedPool(trade.PoolAddress);
            if (pool == null)
            {
                // Not loaded yet: the first trades of a new pool run beside its creation. Its size is unknown, and a high or low
                // once written stays, so it has to wait where an established pool exists - a new asset or pair has none.
                depth = default;
            }
            else
            {
                if (ScamRatingPolicy.ShouldZeroBalances(pool.ScamRating)) return Gate.Closed;
                // the trade's assets are not the pool's, or its size cannot be told: nothing to judge by
                if (PairOf(pool) != (aId, bId) || !TryMeasure(AtTradeTime(pool, trade, pool.AssetIdA == aId ? (decimalsA, decimalsB) : (decimalsB, decimalsA)), out _, out depth)) return Gate.Open;
            }

            return new Gate(
                UsdA: IsUsdDeepEnough(snapshot, aId, bId, depth.InB),
                UsdB: IsUsdDeepEnough(snapshot, bId, aId, depth.InA),
                Pair: !snapshot.BiggestByPair.TryGetValue((aId, bId), out var biggestPair) || IsPairDeepEnough((aId, bId), depth, biggestPair));
        }

        /// <summary>
        /// A pair with a trusted asset is measured in it. Of two untrusted assets neither amount alone proves anything - anyone
        /// can pool billions of a worthless token - so there a pool is dust only when the biggest one dwarfs it on BOTH sides.
        /// </summary>
        private bool IsPairDeepEnough((ulong A, ulong B) pair, Depth depth, Depth biggest)
        {
            var enoughOfA = depth.InA >= biggest.InA * _minFraction;
            var enoughOfB = depth.InB >= biggest.InB * _minFraction;
            if (_trustedAssetIds.Contains(pair.A)) return enoughOfA;
            if (_trustedAssetIds.Contains(pair.B)) return enoughOfB;
            return enoughOfA || enoughOfB;
        }

        /// <summary>One number to find the biggest pool of a pair by: the trusted side, else the geometric mean of both.</summary>
        private double PairRank((ulong A, ulong B) pair, Depth depth)
        {
            if (_trustedAssetIds.Contains(pair.A)) return depth.InA;
            if (_trustedAssetIds.Contains(pair.B)) return depth.InB;
            return Math.Sqrt(depth.InA) * Math.Sqrt(depth.InB);
        }

        private bool IsUsdDeepEnough(Snapshot snapshot, ulong assetId, ulong counterId, double depthInCounter)
        {
            if (!snapshot.AnchorPrices.TryGetValue(counterId, out var counterPrice)) return true; // writes no USD candle anyway
            return !snapshot.BiggestByAsset.TryGetValue(assetId, out var biggest) || depthInCounter * counterPrice >= biggest * _minFraction;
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
            var prices = new Dictionary<ulong, double>();
            foreach (var id in _trustedAssetIds)
            {
                if (await _anchorPrice(id) is > 0 and var price) prices[id] = (double)price;
            }

            var byAsset = new Dictionary<ulong, double>();
            var byPair = new Dictionary<(ulong, ulong), Depth>();
            foreach (var address in _pools.GetAllPoolAddresses())
            {
                var pool = _pools.GetCachedPool(address);
                // a price wall is an order, not a market
                if (pool == null || pool.HasZeroWidthPriceRange || PairOf(pool) is not { } pair) continue;
                if (!TryMeasure(pool, out var smaller, out _)) continue;

                if (prices.TryGetValue(pair.B, out var priceB)) RaiseTo(byAsset, pair.A, smaller.InB * priceB);
                if (prices.TryGetValue(pair.A, out var priceA)) RaiseTo(byAsset, pair.B, smaller.InA * priceA);
                var rank = PairRank(pair, smaller);
                if (rank > 0 && (!byPair.TryGetValue(pair, out var biggest) || rank > PairRank(pair, biggest))) byPair[pair] = smaller;
            }
            return new Snapshot(DateTimeOffset.UtcNow, prices, byAsset, byPair);
        }

        private static void RaiseTo(Dictionary<ulong, double> target, ulong key, double value)
        {
            if (value > 0 && (!target.TryGetValue(key, out var biggest) || value > biggest)) target[key] = value;
        }

        /// <summary>The pool's assets in the order the candles use (lower id first), null when it has no two distinct assets.</summary>
        private static (ulong A, ulong B)? PairOf(Pool pool)
        {
            if (pool.AssetIdA is not { } first || pool.AssetIdB is not { } second || first == second) return null;
            return first < second ? (first, second) : (second, first);
        }

        /// <summary>
        /// The pool with the reserves the trade left behind. After an outage hours of old trades are replayed against pools
        /// already refreshed from the chain: a pool drained since was no dust pool then, and a candle not written now never is.
        /// Where the trade does not report them (always 0 / 0 for tick pools) the pool's present ones stand in. A lone 0 is a real
        /// state only of a concentrated pool, swapped to the bound of its range.
        /// </summary>
        private static Pool AtTradeTime(Pool pool, Trade trade, (ulong? First, ulong? Second) decimals)
        {
            var reported = pool.AMMType switch
            {
                AMMType.TickBasedCLAMM => false,
                AMMType.ConcentratedLiquidityAMM => trade.A > 0 || trade.B > 0,
                _ => trade.A > 0 && trade.B > 0,
            };
            if (!reported && pool.AssetADecimals.HasValue && pool.AssetBDecimals.HasValue) return pool;
            return new Pool
            {
                AssetIdA = pool.AssetIdA,
                AssetIdB = pool.AssetIdB,
                AssetADecimals = pool.AssetADecimals ?? decimals.First,
                AssetBDecimals = pool.AssetBDecimals ?? decimals.Second,
                Protocol = pool.Protocol,
                AMMType = pool.AMMType,
                A = reported ? trade.A : pool.A,
                B = reported ? trade.B : pool.B,
                StableA = reported ? trade.A : pool.StableA,
                StableB = reported ? trade.B : pool.StableB,
                CurrentPrice = pool.CurrentPrice,
                Amplifier = pool.Amplifier,
                WeightA = pool.WeightA,
                WeightB = pool.WeightB,
                PMin = pool.PMin,
                PMax = pool.PMax,
            };
        }

        /// <summary>
        /// Values both sides of the pool at its own price. False when that is not possible: unresolved decimals, or reserves that
        /// are not known (a tick pool whose boxes could not be read is stored with 0 / 0).
        /// </summary>
        private static bool TryMeasure(Pool pool, out Depth smaller, out Depth larger)
        {
            smaller = larger = default;
            // Biatec keeps its amounts in a fixed scale; elsewhere amounts without decimals are off by powers of ten
            if (pool.Protocol != DEXProtocol.Biatec && (!pool.AssetADecimals.HasValue || !pool.AssetBDecimals.HasValue)) return false;
            var first = (double)pool.RealAmountA;
            var second = (double)pool.RealAmountB;
            if (first <= 0 && second <= 0) return false;
            var virtualFirst = (double)pool.VirtualAmountA;
            var virtualSecond = (double)pool.VirtualAmountB;
            if (pool.AMMType == AMMType.TickBasedCLAMM && pool.CurrentPrice is > 0 and var tickPrice)
            {
                // its virtual amounts are products of the real ones: 0 once a side is used up, while the price is still known
                (virtualFirst, virtualSecond) = (1, (double)tickPrice);
            }
            if (virtualFirst <= 0 || virtualSecond <= 0) return false;

            var reversed = pool.AssetIdA > pool.AssetIdB;
            var (realA, realB) = reversed ? (second, first) : (first, second);
            var priceOfA = reversed ? virtualFirst / virtualSecond : virtualSecond / virtualFirst; // B per A
            var sideAInB = realA * priceOfA;
            var (low, high) = sideAInB < realB ? (sideAInB, realB) : (realB, sideAInB);
            smaller = new Depth(low / priceOfA, low);
            larger = new Depth(high / priceOfA, high);
            return true;
        }
    }
}
