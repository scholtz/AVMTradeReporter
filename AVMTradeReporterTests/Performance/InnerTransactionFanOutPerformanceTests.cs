using Algorand;
using Algorand.Algod.Model.Transactions;
using AVMTradeReporter.Services;
using AVMTradeReporterTests.Processors;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace AVMTradeReporterTests.Performance
{
    /// <summary>
    /// Stage (testnet) stopped indexing on 2026-12-01 at round 69790841 and never recovered (issue #54): application 777733853
    /// filled rounds 69790838-69790855 with 293 calls of 256 inner transactions each. The block processor re-did per-parent
    /// work (block header fill-in and an unused TxID(), a msgpack encoding) for every INNER transaction, so one such block
    /// took ~200 s; the 14 of them in flight at once never finished before the pod died, and every restart began with them
    /// again. Offline and budgeted generously: it catches the per-inner-transaction cost coming back, not jitter.
    /// </summary>
    [Category("Performance")]
    public class InnerTransactionFanOutPerformanceTests
    {
        private const int Calls = 293;
        private const int InnerPerCall = 256;

        private static Algorand.Algod.Model.CertifiedBlock SpamShapedBlock()
        {
            var sender = new Address("2PIFZW53RHCSFSYMCFUBW4XOCXOMB7XOYQSQ6KGT3KVGJTL4HM6COZRNMM");
            var block = new Algorand.Algod.Model.Block
            {
                Round = 69790842,
                GenesisId = "testnet-v1.0",
                GenesisHash = Convert.FromBase64String("SGO1GKSzyE7IEPItTxCByw9x8FmnrCDexi9/cOUJOiI="),
                Transactions = new List<SignedTransaction>(),
            };
            for (var call = 0; call < Calls; call++)
            {
                var inner = Enumerable.Range(0, InnerPerCall).Select(i => new SignedTransaction
                {
                    Tx = new ApplicationNoopTransaction { Sender = sender, ApplicationId = 777733854, ApplicationArgs = new List<byte[]> { new byte[] { 0x01, (byte)i } } },
                }).ToList();
                block.Transactions.Add(new SignedTransaction
                {
                    Tx = new ApplicationNoopTransaction
                    {
                        Sender = sender,
                        ApplicationId = 777733853,
                        FirstValid = 69790840,
                        LastValid = 69791840,
                        Fee = 257_000,
                        // a non-DEX selector with some payload, like the spam calls
                        ApplicationArgs = new List<byte[]> { new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, new byte[512] },
                        Note = new byte[256],
                    },
                    Detail = new SignedTransactionDetail { InnerTxns = inner },
                });
            }
            return new Algorand.Algod.Model.CertifiedBlock { Block = block };
        }

        private sealed class CountingTradeService : AVMTradeReporter.Model.ITradeService
        {
            public int Count;
            public Task RegisterTrade(AVMTradeReporter.Models.Data.Trade trade, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Count);
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// The same fan-out, but each inner call carries a DEX selector (Tiny "swap") after a payment, with Tiny-shaped local
        /// state, so every one of them gets as far as building a trade - and taking its transaction id (issue #56) - when
        /// <paramref name="poolAppId"/> is a Tinyman validator.
        /// </summary>
        internal static Algorand.Algod.Model.CertifiedBlock DexSelectorFanOutBlock(ulong poolAppId)
        {
            var sender = new Address("2PIFZW53RHCSFSYMCFUBW4XOCXOMB7XOYQSQ6KGT3KVGJTL4HM6COZRNMM");
            var block = new Algorand.Algod.Model.Block { Round = 69790842, GenesisId = "testnet-v1.0", GenesisHash = new byte[32], Transactions = new List<SignedTransaction>() };
            for (var call = 0; call < Calls; call++)
            {
                var inner = new List<SignedTransaction>();
                for (var i = 0; i < InnerPerCall / 2; i++)
                {
                    inner.Add(new SignedTransaction { Tx = new PaymentTransaction { Sender = sender, Receiver = sender, Amount = 1 } });
                    inner.Add(new SignedTransaction
                    {
                        Tx = new ApplicationNoopTransaction { Sender = sender, ApplicationId = poolAppId, ApplicationArgs = new List<byte[]> { Convert.FromHexString("73776170"), new byte[] { (byte)i } } },
                        Detail = new SignedTransactionDetail
                        {
                            LocalDelta = new Dictionary<ulong, Dictionary<object, ValueDelta>>
                            {
                                [0] = new() { ["asset_1_reserves"] = new ValueDelta { Uint64 = 1 }, ["asset_2_reserves"] = new ValueDelta { Uint64 = 1 } },
                            },
                            InnerTxns = new List<SignedTransaction> { new() { Tx = new PaymentTransaction { Sender = sender, Receiver = sender, Amount = 1 } } },
                        },
                    });
                }
                block.Transactions.Add(new SignedTransaction
                {
                    Tx = new ApplicationNoopTransaction { Sender = sender, ApplicationId = 777733853, ApplicationArgs = new List<byte[]> { new byte[] { 0xDE, 0xAD } }, Group = new Digest(new byte[32]) },
                    Detail = new SignedTransactionDetail { InnerTxns = inner },
                });
            }
            return new Algorand.Algod.Model.CertifiedBlock { Block = block };
        }

        [Test]
        public async Task BlockOfCallsWithHundredsOfDexSelectorInnerCalls_IsProcessedInSeconds()
        {
            // the Tinyman validator: an event of any other application is dropped before a trade is built (issue #52)
            var block = DexSelectorFanOutBlock(AVMTradeReporter.Processors.Pool.TinymanValidators.MainnetV2);
            var processor = new TransactionProcessor(NullLogger<TransactionProcessor>.Instance);
            var trades = new CountingTradeService();

            var watch = Stopwatch.StartNew();
            var failed = await processor.ProcessBlock(block, trades, new DummyLiquidityService(), default);
            watch.Stop();

            TestContext.Out.WriteLine($"{Calls} calls x {InnerPerCall / 2} DEX-selector inner calls: {watch.ElapsedMilliseconds} ms, {trades.Count} trades built");
            Assert.That(failed, Is.Empty);
            Assert.That(trades.Count, Is.GreaterThan(0), "the inner calls must reach the trade builder, or this measures nothing");
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(10_000),
                "taking a transaction id must not cost milliseconds (the SDK's TxID(): ~97 s for this block, issue #56)");
        }

        [Test]
        public async Task BlockOfCallsWithHundredsOfInnerTransactions_IsProcessedInSeconds()
        {
            var block = SpamShapedBlock();
            var processor = new TransactionProcessor(NullLogger<TransactionProcessor>.Instance);

            var watch = Stopwatch.StartNew();
            var failed = await processor.ProcessBlock(block, new DummyTradeService(), new DummyLiquidityService(), default);
            watch.Stop();

            TestContext.Out.WriteLine($"{Calls} calls x {InnerPerCall} inner transactions: {watch.ElapsedMilliseconds} ms");
            Assert.That(failed, Is.Empty);
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(5_000),
                "per-parent work must not be repeated for every inner transaction (stage stalled on such blocks, issue #54)");
        }
    }
}
