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

        /// <summary>
        /// A Pact or Biatec shaped application can claim any reserves (issue #59), and as the yardstick one such fake would stop the
        /// candles of every real pool. Its own program sets it apart: genuine deployments run the same program many times over
        /// (mainnet: all pools that are the biggest of a major asset share theirs with 40 to 9 000 others).
        /// </summary>
        internal const int MinPoolsOfYardstickProgram = 10;

        /// <summary>How far the cached price of a trusted asset may be from its own main market to value yardsticks with (+-50 %).</summary>
        private const double MaxAnchorDisagreement = 1.5;

        internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

        private readonly IPoolRepository _pools;
        private readonly double _minFraction;
        private readonly IReadOnlySet<ulong> _trustedAssetIds;
        private readonly ulong _usdReferenceAssetId;
        private readonly Func<ulong, Task<decimal?>> _anchorPrice;
        private readonly SemaphoreSlim _buildLock = new(1, 1);
        private volatile Snapshot? _snapshot;

        public PoolDepthIndex(IPoolRepository pools, decimal minFraction, IReadOnlySet<ulong> trustedAssetIds, ulong usdReferenceAssetId, Func<ulong, Task<decimal?>> anchorPrice)
        {
            _pools = pools;
            _minFraction = (double)minFraction;
            _trustedAssetIds = trustedAssetIds;
            _usdReferenceAssetId = usdReferenceAssetId;
            _anchorPrice = anchorPrice;
        }

        /// <summary>Which series of the pair <paramref name="aId"/> &lt; <paramref name="bId"/> a trade in the pool may write.</summary>
        /// <param name="trade">The trade.</param>
        /// <param name="anchors">USD price of A and of B where they are trusted anchors, as the candles of this trade use them.</param>
        /// <param name="aId">Lower asset id of the pair.</param>
        /// <param name="bId">Higher asset id of the pair.</param>
        /// <param name="decimalsA">Decimals of A, for a pool stored without them: a new pool is cached before they are resolved.</param>
        /// <param name="decimalsB">Decimals of B.</param>
        public async Task<Gate> CheckAsync(Trade trade, ulong aId, ulong bId, (decimal? A, decimal? B) anchors, ulong? decimalsA, ulong? decimalsB)
        {
            var snapshot = await GetSnapshotAsync(anchors.A.HasValue ? aId : null, anchors.B.HasValue ? bId : null);
            var pool = _pools.GetCachedPool(trade.PoolAddress);
            // The caller waits for the creation of a new pool, so this one could not be loaded. A high or low once written
            // stays: nothing is written where an established pool exists - a new asset or pair has none.
            if (pool == null) return Judge(default);
            if (ScamRatingPolicy.ShouldZeroBalances(pool.ScamRating)) return Gate.Closed;
            // the trade's assets are not the pool's: nothing to judge by
            if (PairOf(pool) != (aId, bId)) return Gate.Open;

            // Big enough when it traded or big enough today. After an outage hours of old trades are replayed against pools already
            // refreshed from the chain, and a candle not written now never is: a pool drained since was no dust then, and the
            // early trades of a pool that has grown into the biggest one must not be measured against its present size.
            var decimals = pool.AssetIdA == aId ? (decimalsA, decimalsB) : (decimalsB, decimalsA);
            Gate? today = !ReservesMayBeMissing(pool) && TryMeasure(WithReserves(pool, null, decimals), out _, out var depthToday) ? Judge(depthToday) : null;
            Gate? then = ReportsReserves(pool, trade) && TryMeasure(WithReserves(pool, trade, decimals), out _, out var depthThen) ? Judge(depthThen) : null;
            if (today is not { } a) return then ?? Gate.Open; // no size known at all: nothing to judge by
            if (then is not { } b) return a;
            return new Gate(a.UsdA || b.UsdA, a.UsdB || b.UsdB, a.Pair || b.Pair);

            Gate Judge(Depth depth) => new(
                UsdA: IsUsdDeepEnough(snapshot, aId, anchors.B, depth.InB),
                UsdB: IsUsdDeepEnough(snapshot, bId, anchors.A, depth.InA),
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

        private bool IsUsdDeepEnough(Snapshot snapshot, ulong assetId, decimal? counterPrice, double depthInCounter)
        {
            if (counterPrice is not { } price) return true; // writes no USD candle anyway
            return !snapshot.BiggestByAsset.TryGetValue(assetId, out var biggest) || depthInCounter * (double)price >= biggest * _minFraction;
        }

        private async Task<Snapshot> GetSnapshotAsync(ulong? anchorA, ulong? anchorB)
        {
            // an anchor priced after the build has no yardsticks in it yet
            bool Knows(Snapshot s, ulong? anchor) => anchor is not { } id || s.AnchorPrices.ContainsKey(id);
            bool Fresh(Snapshot s) => DateTimeOffset.UtcNow - s.BuiltAt < MaxAge && Knows(s, anchorA) && Knows(s, anchorB);

            var current = _snapshot;
            if (current != null && Fresh(current)) return current;
            // one builder at a time; the others go on with the previous snapshot, only a build the trade cannot do without is waited for
            if (current != null && Knows(current, anchorA) && Knows(current, anchorB))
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
                if (current != null && Fresh(current)) return current;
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
            var pools = _pools.GetAllPoolAddresses().Select(_pools.GetCachedPool).OfType<Pool>().ToList();
            var genuine = pools.Where(p => !string.IsNullOrEmpty(p.ApprovalProgramHash)).GroupBy(p => p.ApprovalProgramHash)
                .Where(g => g.Count() >= MinPoolsOfYardstickProgram).Select(g => g.Key).ToHashSet();
            var measured = new List<((ulong A, ulong B) Pair, Depth Smaller)>();
            foreach (var pool in pools)
            {
                // a price wall is an order, not a market
                if (pool.HasZeroWidthPriceRange || !genuine.Contains(pool.ApprovalProgramHash) || PairOf(pool) is not { } pair) continue;
                if (!TryMeasure(WithReserves(pool, null, default), out var smaller, out _)) continue;
                measured.Add((pair, smaller));
            }

            var wrong = MispricedAnchors(prices, measured);
            foreach (var (pair, smaller) in measured)
            {
                if (prices.TryGetValue(pair.B, out var priceB) && !wrong.Contains(pair.B)) RaiseTo(byAsset, pair.A, smaller.InB * priceB);
                if (prices.TryGetValue(pair.A, out var priceA) && !wrong.Contains(pair.A)) RaiseTo(byAsset, pair.B, smaller.InA * priceA);
                var rank = PairRank(pair, smaller);
                if (rank > 0 && (!byPair.TryGetValue(pair, out var biggest) || rank > PairRank(pair, biggest))) byPair[pair] = smaller;
            }
            return new Snapshot(DateTimeOffset.UtcNow, prices, byAsset, byPair);
        }

        /// <summary>
        /// The trusted assets whose cached price is far from the price of their biggest pool with ALGO or the USD reference. One
        /// priced too high would make each of its pools the yardstick of the other asset, and stop the candles of the real pools.
        /// </summary>
        private HashSet<ulong> MispricedAnchors(Dictionary<ulong, double> prices, List<((ulong A, ulong B) Pair, Depth Smaller)> measured)
        {
            bool IsCore(ulong id) => id == 0UL || id == _usdReferenceAssetId;

            var main = new Dictionary<ulong, (double Usd, double Amount)>();
            foreach (var (pair, smaller) in measured)
            {
                if (IsCore(pair.A) == IsCore(pair.B)) continue;
                var (anchor, core, amount, inCore) = IsCore(pair.A) ? (pair.B, pair.A, smaller.InB, smaller.InA) : (pair.A, pair.B, smaller.InA, smaller.InB);
                if (!prices.ContainsKey(anchor) || !prices.TryGetValue(core, out var corePrice) || amount <= 0) continue;
                var usd = inCore * corePrice;
                if (usd > 0 && (!main.TryGetValue(anchor, out var biggest) || usd > biggest.Usd)) main[anchor] = (usd, amount);
            }
            return main.Where(m => prices[m.Key] * m.Value.Amount / m.Value.Usd is > MaxAnchorDisagreement or < 1 / MaxAnchorDisagreement)
                .Select(m => m.Key).ToHashSet();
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
        /// A tick pool without liquidity ranges: its boxes were not read yet, or a liquidity event outdated them. In the first case
        /// it holds just the sum of its swaps, so it must not be judged by it. As a yardstick it stays: too small does no harm,
        /// while skipping the biggest pool for the time of a reload would let dust in.
        /// </summary>
        private static bool ReservesMayBeMissing(Pool pool) => pool.AMMType == AMMType.TickBasedCLAMM && pool.LiquidityRanges == null;

        /// <summary>
        /// Whether the trade carries the reserves it left behind. Tick pools never do; a lone 0 is a real state only of a
        /// concentrated pool, swapped to the bound of its range.
        /// </summary>
        private static bool ReportsReserves(Pool pool, Trade trade) => pool.AMMType switch
        {
            AMMType.TickBasedCLAMM => false,
            AMMType.ConcentratedLiquidityAMM => trade.A > 0 || trade.B > 0,
            _ => trade.A > 0 && trade.B > 0,
        };

        /// <summary>
        /// The pool with the reserves of the trade (null: its own), and with the given decimals where it has none. Without the
        /// unclaimed protocol fees (AF, BF), which the real amounts include: nobody can trade against them.
        /// </summary>
        private static Pool WithReserves(Pool pool, Trade? trade, (ulong? First, ulong? Second) decimals)
        {
            return new Pool
            {
                AssetIdA = pool.AssetIdA,
                AssetIdB = pool.AssetIdB,
                AssetADecimals = pool.AssetADecimals ?? decimals.First,
                AssetBDecimals = pool.AssetBDecimals ?? decimals.Second,
                Protocol = pool.Protocol,
                AMMType = pool.AMMType,
                A = trade?.A ?? pool.A,
                B = trade?.B ?? pool.B,
                StableA = trade?.A ?? pool.StableA,
                StableB = trade?.B ?? pool.StableB,
                LiquidityRanges = pool.LiquidityRanges,
                CurrentPrice = TickPrice(pool, pool.AssetADecimals ?? decimals.First, pool.AssetBDecimals ?? decimals.Second),
                Amplifier = pool.Amplifier,
                WeightA = pool.WeightA,
                WeightB = pool.WeightB,
                PMin = pool.PMin,
                PMax = pool.PMax,
            };
        }

        /// <summary>
        /// The price of a tick pool, read from its square root with the decimals known now: <see cref="Pool.CurrentPrice"/> was
        /// computed as if they were 0 when the pool was cached before they were resolved, and stays so until its next swap.
        /// </summary>
        private static decimal? TickPrice(Pool pool, ulong? decimalsFirst, ulong? decimalsSecond)
        {
            if (pool.SqrtPriceX64 is not (> 0 and var sqrtPrice)) return pool.CurrentPrice;
            try
            {
                return TickMath.SqrtPriceX64ToPrice(sqrtPrice, decimalsFirst ?? 0, decimalsSecond ?? 0, pool.EffectiveTickOrigin);
            }
            catch (OverflowException)
            {
                return null; // beyond decimal: not measurable
            }
        }

        /// <summary>
        /// Values both sides of the pool at its own price. False when that is not possible: unresolved decimals, or reserves that
        /// are not known. See <see cref="ReservesMayBeMissing"/> for tick pools.
        /// </summary>
        private static bool TryMeasure(Pool pool, out Depth smaller, out Depth larger)
        {
            smaller = larger = default;
            // Biatec keeps its amounts in a fixed scale; elsewhere amounts without decimals are off by powers of ten
            if (pool.Protocol != DEXProtocol.Biatec && (!pool.AssetADecimals.HasValue || !pool.AssetBDecimals.HasValue)) return false;
            var first = (double)pool.RealAmountA;
            var second = (double)pool.RealAmountB;
            // both 0: a tick pool with its ranges read is known to be empty, elsewhere the reserves are just not known
            if (first <= 0 && second <= 0) return pool.AMMType == AMMType.TickBasedCLAMM && pool.LiquidityRanges != null;
            var virtualFirst = (double)pool.VirtualAmountA;
            var virtualSecond = (double)pool.VirtualAmountB;
            if (pool.AMMType == AMMType.TickBasedCLAMM)
            {
                if (pool.CurrentPrice is not (> 0 and var tickPrice)) return false;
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
