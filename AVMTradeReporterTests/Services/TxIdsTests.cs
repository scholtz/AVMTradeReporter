using Algorand;
using Algorand.Algod.Model;
using Algorand.Algod.Model.Transactions;
using AVMTradeReporter.Services;
using System.Diagnostics;
using System.Text;

namespace AVMTradeReporterTests.Services
{
    /// <summary>
    /// <see cref="TxIds.Of"/> must be <c>Transaction.TxID()</c> byte for byte - the ids are the document ids of every trade
    /// and liquidity event - only fast (issue #56: the SDK re-reflects every type on every call, ~2-3 ms per id).
    /// </summary>
    public class TxIdsTests
    {
        private static readonly Address Sender = new("2PIFZW53RHCSFSYMCFUBW4XOCXOMB7XOYQSQ6KGT3KVGJTL4HM6COZRNMM");
        private static readonly Address Other = Address.ForApplication(1002541853);

        private static Block Header() => new()
        {
            Round = 69790842,
            GenesisId = "mainnet-v1.0",
            GenesisHash = Convert.FromBase64String("wGHE2Pwdvd7S12BL5FaOP20EGYesN73ktiC1qzkkit8="),
        };

        private static IEnumerable<TestCaseData> Transactions()
        {
            yield return new TestCaseData(new PaymentTransaction { Sender = Sender, Receiver = Other, Amount = 1_000_000, Fee = 1000, FirstValid = 100, LastValid = 1100, Note = Encoding.UTF8.GetBytes("note") }).SetName("payment");
            yield return new TestCaseData(new PaymentTransaction { Sender = Sender, Receiver = Other, Amount = 0, CloseRemainderTo = Other, FirstValid = 1, LastValid = 2 }).SetName("payment closing");
            yield return new TestCaseData(new AssetTransferTransaction { Sender = Sender, AssetReceiver = Other, XferAsset = 31566704, AssetAmount = 123456789, FirstValid = 1, LastValid = 2 }).SetName("asset transfer");
            yield return new TestCaseData(new AssetTransferTransaction { Sender = Sender, AssetReceiver = Sender, XferAsset = 452399768, AssetAmount = 0, FirstValid = 1, LastValid = 2 }).SetName("asset opt-in");
            yield return new TestCaseData(new ApplicationNoopTransaction
            {
                Sender = Sender,
                ApplicationId = 1002541853,
                ApplicationArgs = new List<byte[]> { Encoding.ASCII.GetBytes("swap"), Encoding.ASCII.GetBytes("fixed-input"), BitConverter.GetBytes(42UL) },
                Accounts = new List<Address> { Other },
                ForeignAssets = new List<ulong> { 31566704, 452399768 },
                ForeignApps = new List<ulong> { 3725020876 },
                Fee = 3000,
                FirstValid = 1,
                LastValid = 2,
                Group = new Digest(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()),
                Lease = Enumerable.Range(0, 32).Select(i => (byte)(255 - i)).ToArray(),
            }).SetName("application call with arguments, references, group and lease");
            yield return new TestCaseData(new ApplicationNoopTransaction { Sender = Sender, ApplicationId = 777733853, ApplicationArgs = new List<byte[]> { new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, new byte[512] }, Note = new byte[256], FirstValid = 1, LastValid = 2 }).SetName("application call with a big payload");
            yield return new TestCaseData(new ApplicationNoopTransaction { Sender = Sender, ApplicationId = 5, RekeyTo = Other, FirstValid = 1, LastValid = 2 }).SetName("rekey");
        }

        [TestCaseSource(nameof(Transactions))]
        public void Of_IsTheSdkTxId(Transaction transaction)
        {
            Assert.That(TxIds.Of(transaction), Is.EqualTo(transaction.TxID()));
        }

        [TestCaseSource(nameof(Transactions))]
        public void Of_IsTheSdkTxId_AfterTheBlockHeaderIsFilledIn(Transaction transaction)
        {
            // what the block processor does before it takes an id: genesis id / hash from the block
            transaction.FillInParamsFromBlockHeader(Header());
            Assert.That(TxIds.Of(transaction), Is.EqualTo(transaction.TxID()));
        }

        [Test]
        public void Of_FromManyThreads_IsAlwaysTheSdkTxId()
        {
            // the block tasks run concurrently and share the resolver
            var transactions = Transactions().Select(t => (Transaction)t.Arguments[0]!).ToList();
            var expected = transactions.Select(t => t.TxID()).ToList();
            var mismatches = 0;
            Parallel.For(0, 4_000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
            {
                var index = i % transactions.Count;
                if (TxIds.Of(transactions[index]) != expected[index]) Interlocked.Increment(ref mismatches);
            });
            Assert.That(mismatches, Is.Zero);
        }

        [Test]
        public void Of_IsFast()
        {
            // the SDK: ~2-3 ms per id; 37 500 of them made one forged block take ~97 s
            var transaction = new ApplicationNoopTransaction { Sender = Sender, ApplicationId = 777733854, ApplicationArgs = new List<byte[]> { Encoding.ASCII.GetBytes("swap") }, FirstValid = 1, LastValid = 2 };
            TxIds.Of(transaction);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 10_000; i++) TxIds.Of(transaction);
            watch.Stop();
            TestContext.Out.WriteLine($"10 000 ids: {watch.ElapsedMilliseconds} ms");
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(5_000), "the SDK takes ~25 s for these");
        }

        [TestCase("", "")]
        [TestCase("f", "MY")]
        [TestCase("fo", "MZXQ")]
        [TestCase("foo", "MZXW6")]
        [TestCase("foob", "MZXW6YQ")]
        [TestCase("fooba", "MZXW6YTB")]
        [TestCase("foobar", "MZXW6YTBOI")]
        public void Base32NoPadding_IsRfc4648WithoutPadding(string input, string expected)
        {
            Assert.That(TxIds.Base32NoPadding(Encoding.ASCII.GetBytes(input)), Is.EqualTo(expected));
        }
    }
}
