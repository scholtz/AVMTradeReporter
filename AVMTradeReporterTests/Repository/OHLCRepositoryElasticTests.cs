using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Repository;
using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Logging.Abstractions;

namespace AVMTradeReporterTests.Repository
{
    /// <summary>
    /// The candle update script against a real, EMPTY Elasticsearch - a script error would stop every candle and only log:
    /// docker run -d -p 9299:9200 -e discovery.type=single-node -e xpack.security.enabled=false docker.elastic.co/elasticsearch/elasticsearch:9.2.0
    /// OHLC_TEST_ELASTIC=http://localhost:9299 dotnet test --filter OHLCRepositoryElasticTests
    /// </summary>
    [Explicit("needs a throwaway Elasticsearch (OHLC_TEST_ELASTIC)")]
    public class OHLCRepositoryElasticTests
    {
        private const ulong Usdc = 31566704UL;
        private static readonly DateTimeOffset Hour = DateTimeOffset.Parse("2026-12-22T10:00:00Z");

        private static Trade At(ulong asset, int minute, ulong price) => new()
        {
            AssetIdIn = asset,
            AssetIdOut = Usdc,
            AssetAmountIn = 1,
            AssetAmountOut = price,
            Timestamp = Hour.AddMinutes(minute),
            BlockId = 68_000_000UL + 20 * (ulong)minute,
            TradeState = TxState.Confirmed,
        };

        private static ElasticsearchClient Client()
        {
            var url = Environment.GetEnvironmentVariable("OHLC_TEST_ELASTIC");
            Assume.That(url, Is.Not.Null.And.Not.Empty);
            return new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(url!)));
        }

        private static async Task<OHLC> CandleAsync(ElasticsearchClient client, ulong asset)
        {
            var doc = await client.GetAsync<OHLC>("ohlc", $"{asset}-{Usdc}-1h-usd-{Hour:yyyyMMddHHmmss}");
            Assert.That(doc.Found, Is.True, doc.DebugInformation);
            return doc.Source!;
        }

        [Test]
        public async Task TradesWrittenOutOfOrder_KeepOpenAndCloseByTime()
        {
            var client = Client();
            var repo = new OHLCRepository(client, NullLogger<OHLCRepository>.Instance);
            var asset = (ulong)Random.Shared.Next(1, 30_000_000);

            foreach (var (minute, price) in new[] { (20, 105UL), (50, 110UL), (5, 100UL), (30, 200UL), (40, 90UL) })
            {
                await repo.UpdateFromTradeAsync(At(asset, minute, price), CancellationToken.None);
            }

            var candle = await CandleAsync(client, asset);
            Assert.That((candle.Open, candle.High, candle.Low, candle.Close, candle.Trades), Is.EqualTo(((decimal?)100, (decimal?)200, (decimal?)90, (decimal?)110, (long?)5)));
        }

        [Test]
        public async Task TradesWrittenAtTheSameTime_AreAllCounted()
        {
            var client = Client();
            var repo = new OHLCRepository(client, NullLogger<OHLCRepository>.Instance);
            var asset = (ulong)Random.Shared.Next(1, 30_000_000);

            await Parallel.ForEachAsync(Enumerable.Range(0, 160), new ParallelOptions { MaxDegreeOfParallelism = 16 },
                async (i, token) => await repo.UpdateFromTradeAsync(At(asset, i % 60, 100), token));

            Assert.That((await CandleAsync(client, asset)).Trades, Is.EqualTo(160));
        }

        [Test]
        public async Task TradesOfOneBlock_KeepTheOrderOfTheBlock()
        {
            var client = Client();
            var repo = new OHLCRepository(client, NullLogger<OHLCRepository>.Instance);
            var asset = (ulong)Random.Shared.Next(1, 30_000_000);

            foreach (var (txn, price) in new[] { (40UL, 100UL), (3UL, 104UL), (20UL, 102UL) })
            {
                var trade = At(asset, 10, price);
                trade.TxnIndex = txn;
                await repo.UpdateFromTradeAsync(trade, CancellationToken.None);
            }

            var candle = await CandleAsync(client, asset);
            Assert.That((candle.Open, candle.Close, candle.Trades), Is.EqualTo(((decimal?)104, (decimal?)100, (long?)3)));
        }

        [Test]
        public async Task CandleWithoutTradeTimes_KeepsItsOpenAndTakesTheNextClose()
        {
            var client = Client();
            var repo = new OHLCRepository(client, NullLogger<OHLCRepository>.Instance);
            var asset = (ulong)Random.Shared.Next(1, 30_000_000);
            var old = new OHLC { AssetIdA = asset, AssetIdB = Usdc, Interval = "1h", InUSDValuation = true, StartTime = Hour, Open = 100, High = 101, Low = 99, Close = 100, VolumeBase = 1, VolumeQuote = 100, Trades = 1 };
            await client.IndexAsync(old, i => i.Index("ohlc").Id(old.Id));

            await repo.UpdateFromTradeAsync(At(asset, 30, 105), CancellationToken.None);
            await repo.UpdateFromTradeAsync(At(asset, 10, 95), CancellationToken.None);

            var candle = await CandleAsync(client, asset);
            Assert.That((candle.Open, candle.High, candle.Low, candle.Close, candle.Trades), Is.EqualTo(((decimal?)100, (decimal?)105, (decimal?)95, (decimal?)105, (long?)3)));
        }
    }
}
