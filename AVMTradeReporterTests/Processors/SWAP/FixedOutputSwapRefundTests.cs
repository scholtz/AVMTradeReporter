using Algorand;
using Algorand.Algod.Model.Transactions;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.SWAP;
using AVMTradeReporter.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AVMTradeReporterTests.Processors.SWAP
{
    /// <summary>
    /// Issue #64: a fixed-output swap returns the unspent part of its deposit in the first inner transaction. For ALGO the
    /// refund was never subtracted (operator precedence), so the trade was priced off by the trader's slippage setting.
    /// </summary>
    public class FixedOutputSwapRefundTests
    {
        private const ulong Folks = 3203964481UL;
        private static readonly Address Trader = new("Q6WW3COZ5CIBLXF3F6ULOW3DTV3APR32FTSGGIXCSFIJRSDNFSU2P6PBP4");
        private static readonly Address PoolAddress = new("GRBADGJPWTG5LRGEICN3OJJ3PHNCY5Y5DV3D5LF4C2WJWLLZFCCWRW7ECA");

        private static ISwapProcessor Processor(string dex) => dex == "Tiny"
            ? new TinySwapProcessor(NullLogger<TransactionProcessor>.Instance)
            : new PactSwapProcessor(NullLogger<TransactionProcessor>.Instance);

        private static SignedTransaction Pay(ulong amount) => new() { Tx = new PaymentTransaction { Sender = Trader, Receiver = PoolAddress, Amount = amount } };

        private static SignedTransaction Asa(ulong asset, ulong amount) => new() { Tx = new AssetTransferTransaction { Sender = Trader, AssetReceiver = PoolAddress, XferAsset = asset, AssetAmount = amount } };

        private static AVMTradeReporter.Models.Data.Trade Swap(string dex, SignedTransaction deposit, params SignedTransaction[] inner)
        {
            var call = new SignedTransaction
            {
                Tx = new ApplicationNoopTransaction { Sender = Trader, ApplicationId = 1002541853 },
                Detail = new SignedTransactionDetail
                {
                    InnerTxns = inner.ToList(),
                    LocalDelta = new Dictionary<ulong, Dictionary<object, ValueDelta>>
                    {
                        [1] = new() { ["asset_1_reserves"] = new ValueDelta { Uint64 = 14_789_553_656 }, ["asset_2_reserves"] = new ValueDelta { Uint64 = 354_610_427_616 } },
                    },
                },
            };
            var trade = Processor(dex).GetTrade(call, deposit, null, new Digest(new byte[32]), "top", Trader, TxState.Confirmed);
            Assert.That(trade, Is.Not.Null);
            return trade!;
        }

        [TestCase("Tiny")]
        [TestCase("Pact")]
        public void AlgoDeposit_WithChange_CountsOnlyWhatWasSpent(string dex)
        {
            // mainnet 5NBDOBAWJJOLVJNYVLRT2Y6OMEDVYNFANHXPOXBDZY6OONORF3KQ, round 68087042
            var trade = Swap(dex, Pay(145_134_456), Pay(14_516_558), Asa(Folks, 5_430_000));

            Assert.That(trade.AssetAmountIn, Is.EqualTo(130_617_898UL));
            Assert.That(trade.AssetAmountOut, Is.EqualTo(5_430_000UL));
            // the pool's own reserves say 23.98 ALGO per FOLKS; the deposit would say 26.73
            Assert.That((double)trade.AssetAmountIn / trade.AssetAmountOut, Is.EqualTo(23.98).Within(0.1));
        }

        [TestCase("Tiny")]
        [TestCase("Pact")]
        public void AsaDeposit_WithChange_CountsOnlyWhatWasSpent(string dex)
        {
            var trade = Swap(dex, Asa(Folks, 1_000), Asa(Folks, 100), Pay(21_000));

            Assert.That(trade.AssetAmountIn, Is.EqualTo(900UL));
            Assert.That(trade.AssetAmountOut, Is.EqualTo(21_000UL));
        }

        [TestCase("Tiny")]
        [TestCase("Pact")]
        public void FixedInputSwap_KeepsTheWholeDeposit(string dex)
        {
            var trade = Swap(dex, Pay(24_000_000), Asa(Folks, 1_000_000));

            Assert.That(trade.AssetAmountIn, Is.EqualTo(24_000_000UL));
        }

        [Test]
        public void RefundThatIsNoChange_IsIgnored()
        {
            Assert.That(SwapDeposit.Net(100, 100), Is.EqualTo(100UL));
            Assert.That(SwapDeposit.Net(100, 101), Is.EqualTo(100UL));
        }
    }
}
