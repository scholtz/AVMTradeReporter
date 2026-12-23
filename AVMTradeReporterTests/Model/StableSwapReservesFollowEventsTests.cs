using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using PoolModel = AVMTradeReporter.Models.Data.Pool;

namespace AVMTradeReporterTests.Model
{
    /// <summary>
    /// Issue #64: a stable swap pool is priced from StableA/StableB, which only the daily chain refresh wrote. Trades moved A/B
    /// alone, so the pool kept yesterday's price (Pact mALGO/ALGO, UA5STOUU...).
    /// </summary>
    public class StableSwapReservesFollowEventsTests
    {
        private static PoolModel StablePool(ulong a, ulong b) => new()
        {
            PoolAddress = "UA5STOUU",
            Protocol = DEXProtocol.Pact,
            AMMType = AMMType.StableSwap,
            AssetIdA = 0,
            AssetIdB = 1185173782,
            AssetADecimals = 6,
            AssetBDecimals = 6,
            // as PactPoolProcessor leaves a stable pool after a chain refresh
            A = 0,
            B = 0,
            StableA = a,
            StableB = b,
            Amplifier = 10000,
        };

        private static decimal Price(PoolModel pool) => pool.VirtualAmountBForPrice / pool.VirtualAmountAForPrice;

        [Test]
        public void Trade_MovesTheStableReservesAndThePrice()
        {
            var pool = StablePool(131_271_694_974, 46_384_777_907);

            PoolReserveUpdater.ApplyTrade(pool, new Trade { A = 46_384_777_907, B = 131_271_694_974, L = 0 });

            Assert.That(pool.StableA, Is.EqualTo(46_384_777_907UL));
            Assert.That(pool.StableB, Is.EqualTo(131_271_694_974UL));
            Assert.That(pool.RealAmountA, Is.EqualTo(46_384.777907m));
            Assert.That(Price(pool), Is.EqualTo(Price(WithLiveReserves(46_384_777_907, 131_271_694_974))));
        }

        [Test]
        public void Liquidity_MovesTheStableReserves()
        {
            var pool = StablePool(1_000_000_000, 1_000_000_000);

            PoolReserveUpdater.ApplyLiquidity(pool, new Liquidity { A = 2_000_000_000, B = 3_000_000_000, L = 5 });

            Assert.That(pool.StableA, Is.EqualTo(2_000_000_000UL));
            Assert.That(pool.StableB, Is.EqualTo(3_000_000_000UL));
        }

        [Test]
        public void OneSidedLiquidity_KeepsTheOtherReserve()
        {
            var pool = new PoolModel { AMMType = AMMType.ConcentratedLiquidityAMM, Protocol = DEXProtocol.Biatec, A = 700, B = 900 };

            PoolReserveUpdater.ApplyLiquidity(pool, new Liquidity { A = 0, B = 1_000, AssetAmountB = 100 });
            Assert.That((pool.A, pool.B), Is.EqualTo(((ulong?)700, (ulong?)1_000)));

            // a withdrawal that really empties a side
            PoolReserveUpdater.ApplyLiquidity(pool, new Liquidity { A = 0, B = 500, AssetAmountA = 700, AssetAmountB = 500, Direction = LiquidityDirection.WithdrawLiquidity });
            Assert.That((pool.A, pool.B), Is.EqualTo(((ulong?)0, (ulong?)500)));
        }

        [Test]
        public void WithdrawalOfTheSecondAssetOnly_KeepsTheFirstReserve()
        {
            var pool = new PoolModel { AMMType = AMMType.OldAMM, Protocol = DEXProtocol.Tiny, AssetIdA = 77, AssetIdB = 0, A = 700, B = 900 };

            // the only payout stands first
            PoolReserveUpdater.ApplyLiquidity(pool, new Liquidity { A = 0, B = 800, AssetIdA = 0, AssetAmountA = 100, Direction = LiquidityDirection.WithdrawLiquidity });

            Assert.That((pool.A, pool.B), Is.EqualTo(((ulong?)700, (ulong?)800)));
        }

        [Test]
        public void ReserveMissingInTheEvent_KeepsTheStableOne()
        {
            var pool = StablePool(1_000_000_000, 1_000_000_000);

            PoolReserveUpdater.ApplyTrade(pool, new Trade { A = 2_000_000_000, B = 0 });

            Assert.That(pool.StableA, Is.EqualTo(2_000_000_000UL));
            Assert.That(pool.StableB, Is.EqualTo(1_000_000_000UL));
        }

        [Test]
        public void ConstantProductPool_GetsNoStableReserves()
        {
            var pool = StablePool(1, 1);
            pool.AMMType = AMMType.OldAMM;
            pool.StableA = pool.StableB = null;

            PoolReserveUpdater.ApplyTrade(pool, new Trade { A = 5, B = 6 });

            Assert.That(pool.StableA, Is.Null);
            Assert.That(pool.StableB, Is.Null);
        }

        private static PoolModel WithLiveReserves(ulong a, ulong b)
        {
            var pool = StablePool(a, b);
            pool.A = a;
            pool.B = b;
            return pool;
        }
    }
}
