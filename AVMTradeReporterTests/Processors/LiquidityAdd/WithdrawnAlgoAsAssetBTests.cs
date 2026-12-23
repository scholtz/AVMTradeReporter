using Algorand;
using Algorand.Algod.Model.Transactions;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.Liqudity;
using AVMTradeReporter.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AVMTradeReporterTests.Processors.LiquidityAdd
{
    /// <summary>
    /// ALGO paid out second is asset B: its amount was written over the amount of asset A, and B kept 0.
    /// </summary>
    public class WithdrawnAlgoAsAssetBTests
    {
        private static readonly Address Provider = new("Q6WW3COZ5CIBLXF3F6ULOW3DTV3APR32FTSGGIXCSFIJRSDNFSU2P6PBP4");
        private static readonly Address PoolAddress = new("GRBADGJPWTG5LRGEICN3OJJ3PHNCY5Y5DV3D5LF4C2WJWLLZFCCWRW7ECA");

        [TestCase("Biatec")]
        [TestCase("Pact")]
        [TestCase("Tiny")]
        public void EachAmountGoesToItsAsset(string dex)
        {
            var logger = NullLogger<TransactionProcessor>.Instance;
            ILiquidityProcessor processor = dex switch
            {
                "Biatec" => new BiatecLiquidityRemoveProcessor(logger),
                "Pact" => new PactLiquidityRemoveProcessor(logger),
                _ => new TinyLiquidityRemoveProcessor(logger),
            };
            var group = new Digest(new byte[32]);
            var lp = new SignedTransaction { Tx = new AssetTransferTransaction { Sender = Provider, AssetReceiver = PoolAddress, XferAsset = 77, AssetAmount = 5, Group = group } };
            var call = new SignedTransaction
            {
                Tx = new ApplicationNoopTransaction { Sender = Provider, ApplicationId = 1, Group = group },
                Detail = new SignedTransactionDetail
                {
                    InnerTxns = new List<SignedTransaction>
                    {
                        new() { Tx = new AssetTransferTransaction { Sender = PoolAddress, AssetReceiver = Provider, XferAsset = 31566704, AssetAmount = 100 } },
                        new() { Tx = new PaymentTransaction { Sender = PoolAddress, Receiver = Provider, Amount = 900 } },
                    },
                },
            };

            var liquidity = processor.GetLiquidityUpdate(call, lp, null, null, group, "TOP", Provider, TxState.Confirmed);

            Assert.That(liquidity, Is.Not.Null);
            Assert.That((liquidity!.AssetIdA, liquidity.AssetAmountA), Is.EqualTo((31566704UL, 100UL)));
            Assert.That((liquidity.AssetIdB, liquidity.AssetAmountB), Is.EqualTo((0UL, 900UL)));
        }
    }
}
