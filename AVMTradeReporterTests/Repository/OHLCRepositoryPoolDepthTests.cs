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
                A = (ulong)(realA * 1_000_000m),
                B = (ulong)(realB * 1_000_000m),
            };
            change?.Invoke(pool);
            return _pools.StorePoolAsync(pool);
        }

        private async Task<List<OHLCRepository.BucketSpec>> BucketsAsync(string pool, ulong assetIn, ulong amountIn, ulong assetOut, ulong amountOut, decimal fraction = 0.01m)
        {
            var repo = new OHLCRepository(null!, null!, _assets, Options.Create(new AppConfiguration { OhlcMinPoolDepthFraction = fraction }), null, _pools);
            return (await repo.GetIntervalBuckets(new Trade
            {
                PoolAddress = pool,
                AssetIdIn = assetIn,
                AssetIdOut = assetOut,
                AssetAmountIn = amountIn,
                AssetAmountOut = amountOut,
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
            await AddPoolAsync("NODECIMALS", Algo, 1, Usdc, 1, p => p.AssetBDecimals = null);

            Assert.That(await OffMarketAlgoAsync("UNKNOWN"), Is.Not.Empty);
            Assert.That(await OffMarketAlgoAsync("NODECIMALS"), Is.Not.Empty);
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
