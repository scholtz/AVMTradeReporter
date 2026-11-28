using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Services;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;

namespace AVMTradeReporterTests.Services
{
    /// <summary>
    /// <c>GET /api/OHLC/history</c> with the UDF <c>countback</c> parameter (issue #45).
    ///
    /// A chart asks its datafeed for a number of bars. The endpoint only knew a time window, so
    /// for a sparsely traded pair (VOTE/FOLKS: 10-15 % of the 15 minute slots hold a trade) each
    /// answer carried a fraction of the bars and the library asked again - 60 requests for one
    /// chart load, until the anonymous rate limit answered 429 and the chart showed "No data
    /// here". With <c>countback</c> one request returns the newest N bars before <c>to</c>.
    /// </summary>
    [TestFixture]
    public class OhlcHistoryCountbackTests
    {
        private const ulong Vote = 452399768UL;
        private const ulong Folks = 3203964481UL;
        private const ulong Usdc = 31566704UL;

        private static readonly DateTime From = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime To = new(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

        private static DateRangeQuery RangeOf(SearchRequest<OHLC> request)
        {
            var filters = ((BoolQuery)request.Query!.Bool!).Filter!;
            foreach (var filter in filters)
            {
                if (filter.Range is DateRangeQuery range) return range;
            }
            throw new AssertionException("The history request has no date range filter");
        }

        private static SortOrder? SortOrderOf(SearchRequest<OHLC> request)
        {
            var field = request.Sort!.Single().Field;
            Assert.That(field, Is.Not.Null, "sorted by a field");
            return field!.Order;
        }

        [Test]
        public void WithCountback_ReturnsTheNewestBarsBeforeTo_WhateverFromSays()
        {
            var request = OHLCService.BuildHistoryRequest(Vote, Folks, "15m", false, From, To, 329);
            var range = RangeOf(request);

            Assert.That(request.Size, Is.EqualTo(329));
            Assert.That(SortOrderOf(request), Is.EqualTo(SortOrder.Desc), "newest first, so the page holds the bars next to `to`");
            Assert.That(range.Gte, Is.Null, "`from` must not limit a countback request");
            Assert.That(range.Gt, Is.Null);
            Assert.That(range.Lte, Is.Null, "`to` is exclusive when counting back");
            Assert.That(range.Lt, Is.Not.Null);
        }

        [Test]
        public void WithoutCountback_IsThePlainTimeWindow()
        {
            foreach (var countback in new int?[] { null, 0, -5 })
            {
                var request = OHLCService.BuildHistoryRequest(Vote, Folks, "15m", false, From, To, countback);
                var range = RangeOf(request);

                Assert.That(request.Size, Is.EqualTo(OHLCService.MaxHistoryBars), $"countback {countback}");
                Assert.That(SortOrderOf(request), Is.EqualTo(SortOrder.Asc), $"countback {countback}");
                Assert.That(range.Gte, Is.Not.Null, $"countback {countback}");
                Assert.That(range.Lte, Is.Not.Null, $"countback {countback}");
                Assert.That(range.Lt, Is.Null, $"countback {countback}");
            }
        }

        [Test]
        public void Countback_IsCappedAtThePageSize()
        {
            var request = OHLCService.BuildHistoryRequest(Vote, Folks, "1m", false, From, To, int.MaxValue);

            Assert.That(request.Size, Is.EqualTo(OHLCService.MaxHistoryBars));
        }

        [Test]
        public void Response_IsInTimeOrder_WhenTheDocumentsComeNewestFirst()
        {
            // A countback search returns the newest document first.
            var newestFirst = new[]
            {
                Bar(To.AddMinutes(-15), 3m),
                Bar(To.AddHours(-9), 2m),
                Bar(To.AddDays(-4), 1m)
            };

            var response = OHLCService.BuildHistoryResponse(newestFirst, invert: false);

            Assert.That(response.S, Is.EqualTo("ok"));
            Assert.That(response.T, Is.Ordered.Ascending);
            Assert.That(response.C, Is.EqualTo(new[] { 1m, 2m, 3m }));
        }

        [Test]
        public void Response_InvertsThePair_WhenChartedTheOtherWayRound()
        {
            var doc = new OHLC
            {
                StartTime = To.AddMinutes(-15),
                Open = 200m,
                High = 250m,
                Low = 100m,
                Close = 125m,
                VolumeBase = 7m,
                VolumeQuote = 1400m
            };

            var response = OHLCService.BuildHistoryResponse(new[] { doc }, invert: true);

            Assert.That(response.O, Is.EqualTo(new[] { 1m / 200m }));
            Assert.That(response.H, Is.EqualTo(new[] { 1m / 100m }), "the stored low is the inverted high");
            Assert.That(response.L, Is.EqualTo(new[] { 1m / 250m }));
            Assert.That(response.C, Is.EqualTo(new[] { 1m / 125m }));
            Assert.That(response.V, Is.EqualTo(new[] { 1400m }), "volume of the asset that is now the base");
        }

        [Test]
        public void Response_IsNoData_WhenNoDocumentHasPrices()
        {
            var empty = OHLCService.BuildHistoryResponse(Array.Empty<OHLC>(), invert: false);
            var withoutPrices = OHLCService.BuildHistoryResponse(new[] { new OHLC { StartTime = To } }, invert: false);

            Assert.That(empty.S, Is.EqualTo("no_data"));
            Assert.That(withoutPrices.S, Is.EqualTo("no_data"));
        }

        [Test]
        public void Series_OfACrossPair_IsStoredLowerIdFirst_AndInvertedForTheOtherOrder()
        {
            // VOTE (452399768) < FOLKS (3203964481): stored as FOLKS per VOTE.
            Assert.That(OHLCService.ResolveHistorySeries(Vote, Folks, false, Usdc), Is.EqualTo((Vote, Folks, false)));
            Assert.That(OHLCService.ResolveHistorySeries(Folks, Vote, false, Usdc), Is.EqualTo((Vote, Folks, true)));
            Assert.That(OHLCService.ResolveHistorySeries(Vote, Vote, false, Usdc), Is.Null, "an asset has no pair with itself");
        }

        [Test]
        public void Series_InUsd_IsTheAssetAgainstTheUsdReference_NeverInverted()
        {
            Assert.That(OHLCService.ResolveHistorySeries(Folks, Usdc, true, Usdc), Is.EqualTo((Folks, Usdc, false)));
            Assert.That(OHLCService.ResolveHistorySeries(Usdc, Folks, true, Usdc), Is.EqualTo((Folks, Usdc, false)));
            Assert.That(OHLCService.ResolveHistorySeries(Usdc, Usdc, true, Usdc), Is.EqualTo((Usdc, Usdc, false)));
        }

        [Test]
        public void UnixSeconds_OutsideTheDateRange_AreRejected_NotThrown()
        {
            Assert.That(OHLCService.TryFromUnixSeconds(1795895658, out var utc), Is.True);
            Assert.That(utc.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(OHLCService.TryFromUnixSeconds(long.MaxValue, out _), Is.False);
            Assert.That(OHLCService.TryFromUnixSeconds(long.MinValue, out _), Is.False);
        }

        [Test]
        public void Config_AdvertisesCountback()
        {
            var service = new OHLCService(null!, null!, null!);

            var config = (AVMTradeReporter.Model.DTO.OHLC.OHLCConfigDto)service.GetConfig();

            Assert.That(config.Supports_Countback, Is.True);
        }

        private static OHLC Bar(DateTime start, decimal price) => new()
        {
            StartTime = start,
            Open = price,
            High = price,
            Low = price,
            Close = price,
            VolumeBase = 1m,
            VolumeQuote = price
        };
    }
}
