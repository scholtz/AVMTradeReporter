using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.Pool;
using AVMTradeReporter.Services;
using Microsoft.Extensions.Logging;

namespace AVMTradeReporterTests.Processors.LiquidityAdd
{
    /// <summary>
    /// Mainnet application 1385499515 (created by the Tinyman deployer, global state tinyman_app_id = 1002541853 and
    /// folks_manager_app_id) is Tinyman's lending-pool liquidity router: its "add_liquidity" call wraps Folks deposits and
    /// an inner add_liquidity call of the Tinyman v2 validator. Its outer call carries the Tiny liquidity argument, so it
    /// was also indexed as a Tiny liquidity event of application 1385499515 at the router's own escrow (the receiver of the
    /// deposit) - mainnet stored a "Tiny pool" OGB5PTID... (the escrow of 1385499515) of xALGO/USDC with made up reserves (#52).
    /// </summary>
    public class TinyLendingPoolLiquidityTests
    {
        private const ulong LendingPoolRouterAppId = 1385499515;
        // Address.ForApplication(1385499515)
        private const string RouterEscrow = "OGB5PTIDWUQD7SJ5YKRQDJNIMHXO6H6XP3OZ52G4JZJ6ZNLLEDEL2NUL74";

        private static async Task<DummyLiquidityService> ProcessRouterBlockAsync()
        {
            // the block as a mainnet archival relay serves it (GET /v1/mainnet-v1.0/block/14ap8s): CI runs offline
            var block = Algorand.Utils.Encoder.DecodeFromMsgPack<Algorand.Algod.Model.CertifiedBlock>(await File.ReadAllBytesAsync(Path.Combine(TestContext.CurrentContext.TestDirectory, "Data", "block-mainnet-67683916.msgpack")));
            Assert.That(block.Block.Round, Is.EqualTo(67683916UL));
            var txProcessor = new TransactionProcessor(new LoggerFactory().CreateLogger<TransactionProcessor>());
            var liquidity = new DummyLiquidityService();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var failed = await txProcessor.ProcessBlock(block, new DummyTradeService(), liquidity, cancel.Token);
            Assert.That(failed, Is.Empty);
            return liquidity;
        }

        [Test]
        public async Task ALendingPoolDeposit_IsALiquidityEventOfTheValidatorPool_NotOfTheRouter()
        {
            var liquidity = await ProcessRouterBlockAsync();

            var tiny = liquidity.list.Where(l => l.Protocol == DEXProtocol.Tiny).ToList();
            Assert.That(tiny.Select(l => l.PoolAppId), Has.None.EqualTo(LendingPoolRouterAppId));
            Assert.That(tiny.Select(l => l.PoolAddress), Has.None.EqualTo(RouterEscrow));
            // the deposit itself still counts: the inner call of the validator, at the real pool
            Assert.That(tiny.Where(l => l.PoolAppId == TinymanValidators.MainnetV2 && l.TopTxId == "HL6EY7JA5ZP72N4D2I6OPO5JAVSFR7ZBEBTAUZYKY62QWMQERTTA"), Is.Not.Empty);
        }

        [Test]
        public async Task WithoutTheValidatorCheck_TheRouterCallWasAPoolAtTheRoutersEscrow()
        {
            // shows what the check removes: the router's own call, a "Tiny pool" at the router's escrow
            try
            {
                TinymanValidators.Configure("mainnet-v1.0", TinymanValidators.DefaultsFor("mainnet-v1.0").Append(LendingPoolRouterAppId));
                var liquidity = await ProcessRouterBlockAsync();

                Assert.That(liquidity.list.Where(l => l.PoolAppId == LendingPoolRouterAppId).Select(l => l.PoolAddress), Has.Member(RouterEscrow));
            }
            finally
            {
                TinymanValidators.Configure("mainnet-v1.0", null);
            }
        }
    }
}
