using AVMTradeReporter.Controllers;
using AVMTradeReporter.Model.DTO.OHLC;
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
            Assert.That(Serialize(request), Does.Contain("\"lt\":\"2026-11-28T00:00:00"), "the upper bound is `to`");
            Assert.That(Serialize(request), Does.Not.Contain("2026-11-25"), "`from` is not in the query");
        }

        [Test]
        public void BothModes_FilterTheSeries_PairIntervalAndValuation()
        {
            foreach (var countback in new int?[] { null, 329 })
            {
                var pair = Serialize(OHLCService.BuildHistoryRequest(Vote, Folks, "15m", false, From, To, countback));
                Assert.That(pair, Does.Contain($"\"assetIdA\":{{\"value\":{Vote}}}"), $"countback {countback}");
                Assert.That(pair, Does.Contain($"\"assetIdB\":{{\"value\":{Folks}}}"), $"countback {countback}");
                Assert.That(pair, Does.Contain("\"interval\":{\"value\":\"15m\"}"), $"countback {countback}");
                Assert.That(pair, Does.Contain("\"inUSDValuation\":{\"value\":false}"), $"countback {countback}");
                Assert.That(pair, Does.Contain("\"exists\""), "candles older than the valuation flag are pair candles");

                var usd = Serialize(OHLCService.BuildHistoryRequest(Folks, Usdc, "1d", true, From, To, countback));
                Assert.That(usd, Does.Contain("\"inUSDValuation\":{\"value\":true}"), $"countback {countback}");
                Assert.That(usd, Does.Not.Contain("\"exists\""), $"countback {countback}");
            }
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
                var json = Serialize(request);
                Assert.That(json, Does.Contain("\"gte\":\"2026-11-25T00:00:00"), $"countback {countback}: lower bound is `from`");
                Assert.That(json, Does.Contain("\"lte\":\"2026-11-28T00:00:00"), $"countback {countback}: upper bound is `to`");
            }
        }

        [Test]
        public void Window_OfACountbackRequest_IgnoresFrom()
        {
            var to = new DateTimeOffset(To).ToUnixTimeSeconds();

            // `from` after `to`, and a `from` no date can hold: neither matters when counting back.
            Assert.That(OHLCService.ResolveHistoryWindow(to + 1000, to, true, out _, out var toDt), Is.Null);
            Assert.That(toDt, Is.EqualTo(To));
            Assert.That(OHLCService.ResolveHistoryWindow(long.MaxValue, to, true, out _, out _), Is.Null);
            Assert.That(OHLCService.ResolveHistoryWindow(0, long.MaxValue, true, out _, out _)!.S, Is.EqualTo("error"));
        }

        [Test]
        public void Window_OfATimeWindowRequest_NeedsFromBeforeTo()
        {
            var from = new DateTimeOffset(From).ToUnixTimeSeconds();
            var to = new DateTimeOffset(To).ToUnixTimeSeconds();

            Assert.That(OHLCService.ResolveHistoryWindow(from, to, false, out var fromDt, out var toDt), Is.Null);
            Assert.That(fromDt, Is.EqualTo(From));
            Assert.That(toDt, Is.EqualTo(To));
            Assert.That(OHLCService.ResolveHistoryWindow(to, to, false, out _, out _)!.S, Is.EqualTo("no_data"));
            Assert.That(OHLCService.ResolveHistoryWindow(to + 1, to, false, out _, out _)!.S, Is.EqualTo("no_data"));
            Assert.That(OHLCService.ResolveHistoryWindow(long.MaxValue, to, false, out _, out _)!.S, Is.EqualTo("error"));
            Assert.That(OHLCService.ResolveHistoryWindow(from, long.MinValue, false, out _, out _)!.S, Is.EqualTo("error"));
        }

        [Test]
        public void FailedSearch_OfACountbackRequest_IsAnError_NotTheEndOfTheHistory()
        {
            // "no_data" tells a chart that counts back to stop asking: a search that failed must not say it.
            Assert.That(OHLCService.FailedSearchResponse(true, 503).S, Is.EqualTo("error"));
            Assert.That(OHLCService.FailedSearchResponse(true, 429).S, Is.EqualTo("error"));
            Assert.That(OHLCService.FailedSearchResponse(true, null).S, Is.EqualTo("error"), "no HTTP answer at all (timeout)");
            Assert.That(OHLCService.FailedSearchResponse(true, 404).S, Is.EqualTo("no_data"), "no index: nothing was ever stored");
        }

        [Test]
        public void FailedSearch_OfATimeWindowRequest_StaysNoData()
        {
            Assert.That(OHLCService.FailedSearchResponse(false, 503).S, Is.EqualTo("no_data"));
            Assert.That(OHLCService.FailedSearchResponse(false, null).S, Is.EqualTo("no_data"));
        }

        [Test]
        public async Task Controller_PassesCountbackOn()
        {
            var service = new RecordingOhlcService();
            var controller = new OHLCController(service, null!, null!);

            await controller.GetHistory(Vote, Folks, "15", 100, 200, 329, CancellationToken.None);
            await controller.GetHistory(Vote, Folks, "15", 100, 200, null, CancellationToken.None);

            Assert.That(service.Calls, Is.EqualTo(new (ulong, ulong, string, long, long, int?)[]
            {
                (Vote, Folks, "15", 100, 200, 329),
                (Vote, Folks, "15", 100, 200, null)
            }));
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

            var config = (OHLCConfigDto)service.GetConfig();

            Assert.That(config.Supports_Countback, Is.True);
        }

        /// <summary>The request as Elasticsearch receives it.</summary>
        private static string Serialize(SearchRequest<OHLC> request)
        {
            var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://localhost:9200")));
            using var stream = new MemoryStream();
            client.RequestResponseSerializer.Serialize(request, stream);
            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }

        private sealed class RecordingOhlcService : IOHLCService
        {
            public List<(ulong, ulong, string, long, long, int?)> Calls { get; } = new();

            public Task<object> GetHistoryAsync(ulong assetA, ulong assetB, string resolution, long from, long to, int? countback, CancellationToken ct)
            {
                Calls.Add((assetA, assetB, resolution, from, to, countback));
                return Task.FromResult<object>(new HistoryResponseDto { S = "no_data" });
            }

            public object GetConfig() => throw new NotImplementedException();
            public long GetTime() => throw new NotImplementedException();
            public Task<object?> GetSymbolAsync(string symbol, CancellationToken ct) => throw new NotImplementedException();
            public Task<IEnumerable<object>> SearchAsync(string query, int limit, CancellationToken ct) => throw new NotImplementedException();
            public object GetMarks() => throw new NotImplementedException();
            public object GetTimescaleMarks() => throw new NotImplementedException();
            public object GetQuotes(string symbols) => throw new NotImplementedException();
            public Task<SymbolInfoDto> GetSymbolInfoAsync(string symbols, CancellationToken ct) => throw new NotImplementedException();
            public Task<decimal?> GetHistoricalPriceAsync(ulong assetId, TimeSpan ago, CancellationToken ct) => throw new NotImplementedException();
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
