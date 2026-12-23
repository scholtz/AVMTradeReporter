using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Repository;
using Microsoft.Extensions.Options;
using PoolModel = AVMTradeReporter.Models.Data.Pool;

namespace AVMTradeReporterTests.Repository
{
    /// <summary>
    /// Issue #64: a trade in a pool below 1 % of the biggest pool (AppConfiguration.OhlcMinPoolDepthFraction) writes no candle.
    /// </summary>
    public class OHLCRepositoryPoolDepthTests
    {
        private const ulong Algo = 0UL;
        private const ulong Usdc = 31566704UL;
        private const ulong Folks = 3203964481UL;
        private const ulong Vote = 452399768UL;

        private MockAssetRepository _assets = null!;
        private MockPoolRepository _pools = null!;

        [SetUp]
        public async Task SetUp()
        {
            _assets = new MockAssetRepository();
            _pools = new MockPoolRepository();
            await SetAssetAsync(Algo, 0.1m);
            await SetAssetAsync(Usdc, 1m);
            await SetAssetAsync(Folks, 2.4m);
            await SetAssetAsync(Vote, 0.016m);
            // the deployed program of every pool here is a common one
            for (var i = 0UL; i < PoolDepthIndex.MinPoolsOfYardstickProgram; i++)
            {
                await AddPoolAsync($"OTHER{i}", 7_000_000_000 + 2 * i, 1, 7_000_000_001 + 2 * i, 1);
            }
        }

        private async Task SetAssetAsync(ulong id, decimal price)
        {
            var asset = await _assets.GetAssetAsync(id);
            asset!.Params.Decimals = 6;
            asset.PriceUSD = price;
            await _assets.SetAssetAsync(asset);
        }

        private Task AddPoolAsync(string address, ulong assetA, decimal realA, ulong assetB, decimal realB, Action<PoolModel>? change = null)
        {
            var pool = new PoolModel
            {
                PoolAddress = address,
                Protocol = DEXProtocol.Tiny,
                AMMType = AMMType.OldAMM,
                AssetIdA = assetA,
                AssetIdB = assetB,
                AssetADecimals = 6,
                AssetBDecimals = 6,
                ApprovalProgramHash = "common",
                A = (ulong)(realA * 1_000_000m),
                B = (ulong)(realB * 1_000_000m),
            };
            change?.Invoke(pool);
            return _pools.StorePoolAsync(pool);
        }

        private async Task<List<OHLCRepository.BucketSpec>> BucketsAsync(string pool, ulong assetIn, ulong amountIn, ulong assetOut, ulong amountOut, decimal fraction = 0.01m, ulong reserveA = 0, ulong reserveB = 0)
        {
            var repo = new OHLCRepository(null!, null!, _assets, Options.Create(new AppConfiguration { OhlcMinPoolDepthFraction = fraction }), null, _pools);
            return (await repo.GetIntervalBuckets(new Trade
            {
                PoolAddress = pool,
                AssetIdIn = assetIn,
                AssetIdOut = assetOut,
                AssetAmountIn = amountIn,
                AssetAmountOut = amountOut,
                A = reserveA,
                B = reserveB,
                Timestamp = DateTimeOffset.Parse("2026-12-22T02:30:00Z"),
                TradeState = TxState.Confirmed,
            })).ToList();
        }

        private static bool Usd(IEnumerable<OHLCRepository.BucketSpec> b, ulong asset) => b.Any(x => x.InUsdValuation && x.AssetIdA == asset);
        private static bool PairSeries(IEnumerable<OHLCRepository.BucketSpec> b) => b.Any(x => !x.InUsdValuation);

        // 1 ALGO = 0.112 USDC: 12 % off the market, inside the +-50 % price band
        private Task<List<OHLCRepository.BucketSpec>> OffMarketAlgoAsync(string pool, decimal fraction = 0.01m) =>
            BucketsAsync(pool, Algo, 1_000_000, Usdc, 112_000, fraction);

        [Test]
        public async Task DustPool_WritesNoCandle()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("DUST", Algo, 9_000, Usdc, 990);

            Assert.That(await OffMarketAlgoAsync("DUST"), Is.Empty);
        }

        [Test]
        public async Task PoolAtTheThresholdAndTheBiggestPool_WriteEverySeries()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("SMALL", Algo, 10_000, Usdc, 1_000);

            foreach (var pool in new[] { "BIG", "SMALL" })
            {
                Assert.That((await OffMarketAlgoAsync(pool)).Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length), pool);
            }
        }

        [Test]
        public async Task ThePoolIsMeasuredPerAsset()
        {
            // FOLKS/ALGO is the biggest FOLKS pool and dust for ALGO: it prices FOLKS, not ALGO
            await AddPoolAsync("ALGOUSDC", Algo, 100_000_000, Usdc, 10_000_000);
            await AddPoolAsync("FOLKSALGO", Algo, 350_000, Folks, 14_800);

            var buckets = await BucketsAsync("FOLKSALGO", Folks, 1_000_000, Algo, 24_000_000);

            Assert.That(Usd(buckets, Folks), Is.True);
            Assert.That(Usd(buckets, Algo), Is.False);
            Assert.That(PairSeries(buckets), Is.True);
        }

        [Test]
        public async Task PairOfTwoUntrustedAssets_IsMeasuredByItsReserves()
        {
            await AddPoolAsync("BIG", Vote, 1_000_000, Folks, 6_700);
            await AddPoolAsync("DUST", Vote, 100, Folks, 0.6m);

            Assert.That(PairSeries(await BucketsAsync("BIG", Vote, 1_000_000, Folks, 6_700)), Is.True);
            Assert.That(PairSeries(await BucketsAsync("DUST", Vote, 1_000_000, Folks, 7_700)), Is.False);
        }

        [TestCase(Algo, 200_000_000)]
        [TestCase(Folks, 200_000_000)]
        [TestCase(Folks, 9_000_000_000_000)]
        public async Task PoolOfWorthlessTokens_IsNoYardstickForThePair(ulong counter, long worthless)
        {
            const ulong token = 9_999_999_999UL;
            await SetAssetAsync(token, 0m);
            await AddPoolAsync("REAL", counter, 10_000, token, 1_000_000);
            // equal sides at its own absurd price
            await AddPoolAsync("ABSURD", counter, 0.01m, token, worthless);

            Assert.That(PairSeries(await BucketsAsync("REAL", counter, 1_000_000, token, 100_000_000)), Is.True);
        }

        [Test]
        public async Task UsedUpDustTickPool_WritesNoCandle()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("USEDUP", Algo, 0, Usdc, 0.05m, TickPool(0.112m));

            Assert.That(await OffMarketAlgoAsync("USEDUP"), Is.Empty);
        }

        [Test]
        public async Task EmptiedTickPool_WritesNoCandle()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("EMPTY", Algo, 0, Usdc, 0, TickPool(0.112m));

            Assert.That(await OffMarketAlgoAsync("EMPTY"), Is.Empty);
        }

        [Test]
        public async Task ReplayedTrade_IsJudgedByTheReservesOfItsTime()
        {
            await AddPoolAsync("NEWMAIN", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("DRAINED", Algo, 1, Usdc, 0.1m);

            var then = await BucketsAsync("DRAINED", Algo, 1_000_000, Usdc, 100_000, reserveA: 900_000_000_000, reserveB: 90_000_000_000);
            var now = await BucketsAsync("DRAINED", Algo, 1_000_000, Usdc, 100_000, reserveA: 1_000_000, reserveB: 100_000);

            Assert.That(then.Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
            Assert.That(now, Is.Empty);
        }

        [Test]
        public async Task ReversedPool_IsMeasuredTheSame()
        {
            await AddPoolAsync("BIG", Usdc, 100_000, Algo, 1_000_000);
            await AddPoolAsync("DUST", Usdc, 990, Algo, 9_000);

            Assert.That(await OffMarketAlgoAsync("DUST"), Is.Empty);
            Assert.That(await OffMarketAlgoAsync("BIG"), Is.Not.Empty);
        }

        [Test]
        public async Task WhatCannotBeMeasured_Passes()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            // a tick pool whose boxes could not be read
            await AddPoolAsync("NORESERVES", Algo, 0, Usdc, 0, p => p.AMMType = AMMType.TickBasedCLAMM);

            // ... and after its first swap, which is all it knows of its reserves
            await AddPoolAsync("ONESWAP", Algo, 1, Usdc, 0, p => p.AMMType = AMMType.TickBasedCLAMM);

            Assert.That(await OffMarketAlgoAsync("NORESERVES"), Is.Not.Empty);
            Assert.That(await OffMarketAlgoAsync("ONESWAP"), Is.Not.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task PoolStoredWithoutDecimals_IsMeasuredWithThoseOfItsAssets(bool reversed)
        {
            // a new pool is cached before its decimals are resolved
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            var (first, second) = reversed ? (Usdc, Algo) : (Algo, Usdc);
            await AddPoolAsync("DUST", first, 1, second, 1, p => p.AssetADecimals = p.AssetBDecimals = null);
            await AddPoolAsync("DEEP", first, 90_000, second, 90_000, p => p.AssetADecimals = p.AssetBDecimals = null);

            Assert.That(await OffMarketAlgoAsync("DUST"), Is.Empty);
            Assert.That(await OffMarketAlgoAsync("DEEP"), Is.Not.Empty);
        }

        [Test]
        public async Task ReplayedDustTradeOfAPoolEmptiedSince_WritesNoCandle()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("EMPTIED", Algo, 0, Usdc, 0);

            Assert.That(await BucketsAsync("EMPTIED", Algo, 100_000, Usdc, 11_200, reserveA: 1_000_000, reserveB: 100_000), Is.Empty);
        }

        [Test]
        public async Task UnclaimedProtocolFees_AreNoDepth()
        {
            await AddPoolAsync("BIG", Algo, 50_000, Usdc, 5_000);
            await AddPoolAsync("FEES", Algo, 1, Usdc, 0.1m, p => { p.AF = 600_000_000; p.BF = 60_000_000; });

            Assert.That(await OffMarketAlgoAsync("FEES"), Is.Empty);
        }

        [Test]
        public async Task ReplayedEarlyTradeOfAPoolThatGrew_WritesItsCandles()
        {
            await AddPoolAsync("GREW", Algo, 1_000_000, Usdc, 100_000);

            var buckets = await BucketsAsync("GREW", Algo, 1_000_000, Usdc, 100_000, reserveA: 100_000_000, reserveB: 10_000_000);

            Assert.That(buckets.Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
        }

        [Test]
        public async Task ReplayedTradeThatEmptiedOneSideOfAConcentratedPool_IsJudgedByItsReserves()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("DRAINED", Algo, 0, Usdc, 0, Biatec(0.001m, 0.001m, 0.09m, 0.12m));

            var buckets = await BucketsAsync("DRAINED", Usdc, 100_000, Algo, 1_000_000, reserveA: 1_000_000_000_000_000, reserveB: 0);

            Assert.That(buckets.Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
        }

        [Test]
        public async Task PoolNotLoadedYet_WaitsWhereAnEstablishedPoolExists()
        {
            // the first trade of a new pool runs beside the pool's creation
            Assert.That(await OffMarketAlgoAsync("NEW"), Is.Not.Empty, "no other pool: this is price discovery");

            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            Assert.That(await OffMarketAlgoAsync("NEW"), Is.Empty);

            // a new asset is discovered, ALGO is not repriced by it
            var buckets = await BucketsAsync("NEW", Folks, 1_000_000, Algo, 24_000_000);
            Assert.That(Usd(buckets, Folks), Is.True);
            Assert.That(PairSeries(buckets), Is.True);
            Assert.That(Usd(buckets, Algo), Is.False);
        }

        [Test]
        public async Task ScamZeroedPool_WritesNoCandle()
        {
            await AddPoolAsync("SCAM", Algo, 0, Usdc, 0, p => p.ScamRating = 100);

            Assert.That(await OffMarketAlgoAsync("SCAM"), Is.Empty);
        }

        private static Action<PoolModel> Biatec(decimal realA, decimal realB, decimal min, decimal max) => p =>
        {
            p.Protocol = DEXProtocol.Biatec;
            p.AMMType = AMMType.ConcentratedLiquidityAMM;
            p.PMin = min;
            p.PMax = max;
            p.A = (ulong)(realA * 1_000_000_000m);
            p.B = (ulong)(realB * 1_000_000_000m);
        };

        private static Action<PoolModel> TickPool(decimal price) => p =>
        {
            p.Protocol = DEXProtocol.Pact;
            p.AMMType = AMMType.TickBasedCLAMM;
            p.CurrentPrice = price;
            p.LiquidityRanges = new();
        };

        [Test]
        public async Task DeepPoolAtTheEdgeOfItsRange_IsNoDustPool()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("EDGE", Algo, 0, Usdc, 0, Biatec(1_000_000, 5, 0.09m, 0.12m));

            Assert.That((await OffMarketAlgoAsync("EDGE")).Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task OneSidedPool_IsNoYardstick(bool tickBased)
        {
            await AddPoolAsync("REAL", Algo, 10_000, Usdc, 1_000);
            // a million USDC waiting below the market
            if (tickBased) await AddPoolAsync("ORDER", Algo, 0.01m, Usdc, 1_000_000, TickPool(0.05m));
            else await AddPoolAsync("ORDER", Algo, 0, Usdc, 0, Biatec(0.01m, 1_000_000, 0.04m, 0.05m));

            Assert.That((await OffMarketAlgoAsync("REAL")).Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
        }

        [Test]
        public async Task PoolWithUnresolvedDecimals_IsNoYardstick()
        {
            await AddPoolAsync("REAL", Algo, 10_000, Usdc, 1_000);
            // without decimals its amounts read a million times too big
            await AddPoolAsync("NODECIMALS", Algo, 10_000, Usdc, 1_000, p => p.AssetADecimals = p.AssetBDecimals = null);

            Assert.That(await OffMarketAlgoAsync("REAL"), Is.Not.Empty);
        }

        [Test]
        public async Task PoolOfAnUncommonProgram_IsNoYardstick()
        {
            // a look-alike contract claims whatever reserves it likes (issue #59)
            await AddPoolAsync("REAL", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("FAKE", Algo, 1_000_000_000, Usdc, 100_000_000, p => p.ApprovalProgramHash = "own");
            await AddPoolAsync("DUST", Algo, 100, Usdc, 10);

            Assert.That((await OffMarketAlgoAsync("REAL")).Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
            Assert.That(await OffMarketAlgoAsync("DUST"), Is.Empty, "the real pool stays the yardstick");
        }

        [Test]
        public async Task AnchorPricedAfterTheScan_IsJudgedAtOnce()
        {
            await AddPoolAsync("BIG", Folks, 14_800, Algo, 350_000);
            await AddPoolAsync("DUST", Folks, 0.01m, Algo, 0.24m);
            await SetAssetAsync(Algo, 0m);
            var repo = new OHLCRepository(null!, null!, _assets, Options.Create(new AppConfiguration()), null, _pools);
            var trade = new Trade
            {
                PoolAddress = "DUST",
                AssetIdIn = Folks,
                AssetIdOut = Algo,
                AssetAmountIn = 1_000,
                AssetAmountOut = 27_000,
                Timestamp = DateTimeOffset.Parse("2026-12-22T02:30:00Z"),
            };

            Assert.That(await repo.GetIntervalBuckets(trade), Is.Empty);
            await SetAssetAsync(Algo, 0.1m);
            Assert.That(await repo.GetIntervalBuckets(trade), Is.Empty);
        }

        [Test]
        public async Task BiggestPoolWhoseRangesAreBeingReloaded_StaysTheYardstick()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000, p => { TickPool(0.1m)(p); p.LiquidityRanges = null; });
            await AddPoolAsync("DUST", Algo, 100, Usdc, 10);

            Assert.That(await OffMarketAlgoAsync("DUST"), Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task TickPoolCachedWithoutDecimals_IsMeasuredAtItsRealPrice(bool resolvedLater)
        {
            const ulong eight = 5_000_000_000UL;
            await SetAssetAsync(eight, 0m);
            var asset = await _assets.GetAssetAsync(eight);
            asset!.Params.Decimals = 8;
            await _assets.SetAssetAsync(asset);
            await AddPoolAsync("BIG", Folks, 10_000, eight, 0, p => { p.AssetBDecimals = 8; p.B = 1_000_000_000_000; });
            // 0.02 % of BIG; its price was computed with both decimals taken as 0 and is 100x too high (really 1)
            await AddPoolAsync("DUST", Folks, 2, eight, 0, p =>
            {
                TickPool(100m)(p);
                p.SqrtPriceX64 = 1_844_674_407_370_955_161; // 2^64 / 10, inverted by origin 0: 100 in base units
                p.TickOrigin = 0;
                p.AssetBDecimals = 8;
                if (!resolvedLater) p.AssetADecimals = p.AssetBDecimals = null;
                p.B = 200_000_000;
            });

            Assert.That(PairSeries(await BucketsAsync("DUST", Folks, 1_000_000, eight, 110_000_000)), Is.False);
            Assert.That(PairSeries(await BucketsAsync("BIG", Folks, 1_000_000, eight, 100_000_000)), Is.True);
        }

        [Test]
        public async Task TickPoolWithoutAUsablePrice_IsNoYardstick()
        {
            await AddPoolAsync("REAL", Algo, 10_000, Usdc, 1_000);
            await AddPoolAsync("EXTREME", Algo, 0.000001m, Usdc, 1_000_000, p => { TickPool(1m)(p); p.CurrentPrice = null; });

            Assert.That((await OffMarketAlgoAsync("REAL")).Count, Is.EqualTo(3 * OHLCRepository.Intervals.Length));
        }

        [Test]
        public async Task PoolOfAMispricedAnchor_IsNoYardstick()
        {
            const ulong goBtc = 386192725UL; // trusted
            await SetAssetAsync(goBtc, 60_000_000m); // cached 1000x too high
            await AddPoolAsync("REAL", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("BTC", Algo, 600_000, goBtc, 1);

            Assert.That(Usd(await OffMarketAlgoAsync("REAL"), Algo), Is.True);
        }

        [TestCase(Folks)]
        [TestCase(Vote)]
        public async Task PoolOfAMispricedAnchor_IsNoYardstickForAnyAsset(ulong asset)
        {
            const ulong goBtc = 386192725UL; // trusted
            await SetAssetAsync(goBtc, 60_000_000m); // cached 1000x too high
            await SetAssetAsync(asset, 2.4m);
            await AddPoolAsync("BTCMAIN", Algo, 6_000_000, goBtc, 10);
            await AddPoolAsync("REAL", Algo, 350_000, asset, 14_800);
            // off its own market, so that it agrees with the wrong price as well
            await AddPoolAsync("BTC", asset, 1_000_000, goBtc, 0.04m);

            Assert.That(Usd(await BucketsAsync("REAL", asset, 1_000_000, Algo, 24_000_000), asset), Is.True);
        }

        [Test]
        public async Task PriceWall_IsNoYardstick()
        {
            await AddPoolAsync("REAL", Algo, 10_000, Usdc, 1_000);
            await AddPoolAsync("WALL", Algo, 0, Usdc, 0, p =>
            {
                p.Protocol = DEXProtocol.Biatec;
                p.AMMType = AMMType.ConcentratedLiquidityAMM;
                p.PMin = p.PMax = 0.2m;
                p.A = 5_000_000_000_000_000;
                p.B = 5_000_000_000_000_000;
            });

            Assert.That(await OffMarketAlgoAsync("REAL"), Is.Not.Empty);
        }

        [Test]
        public async Task ZeroFraction_DisablesTheRule()
        {
            await AddPoolAsync("BIG", Algo, 1_000_000, Usdc, 100_000);
            await AddPoolAsync("DUST", Algo, 90, Usdc, 9.9m);

            Assert.That(await OffMarketAlgoAsync("DUST", fraction: 0m), Is.Not.Empty);
        }
    }
}
