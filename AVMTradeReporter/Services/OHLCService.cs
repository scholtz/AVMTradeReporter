using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Model.Data;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Model.DTO.OHLC;
using AVMTradeReporter.Repository;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Options;

namespace AVMTradeReporter.Services
{
    public class OHLCService : IOHLCService
    {
        private readonly ElasticsearchClient _elastic;
        private readonly IAssetRepository _assetRepo;
        private readonly AggregatedPoolRepository _aggRepo;
        private readonly ulong _usdReferenceAssetId;
        private static readonly Dictionary<string, string> _resolutionMap = new(StringComparer.Ordinal)
        {
            {"1","1m"}, {"1m","1m"},
            {"5","5m"}, {"5m","5m"},
            {"15","15m"}, {"15m","15m"},
            {"60","1h"}, {"1h","1h"},
            {"240","4h"}, {"4h","4h"},
            {"D","1d"}, {"1D","1d"}, {"1d","1d"},
            {"W","1w"}, {"1W","1w"}, {"1w","1w"},
            {"M","1M"}, {"1M","1M"}
        };
        private static readonly string[] _supportedResolutions = { "1", "5", "15", "60", "240", "1D", "1W", "1M" };

        public OHLCService(ElasticsearchClient elastic, IAssetRepository assetRepo, AggregatedPoolRepository aggRepo, IOptions<AppConfiguration>? appConfig = null)
        {
            _elastic = elastic;
            _assetRepo = assetRepo;
            _aggRepo = aggRepo;
            _usdReferenceAssetId = appConfig?.Value.UsdReferenceAssetId ?? 31566704UL;
        }

        public object GetConfig() => new OHLCConfigDto
        {
            Supports_Search = true,
            Supports_Group_Request = false,
            Supports_Marks = false,
            Supports_Timescale_Marks = false,
            Supports_Time = true,
            Supports_Countback = true,
            Supported_Resolutions = _supportedResolutions,
            UsdReferenceAssetId = _usdReferenceAssetId
        };

        public long GetTime() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private (ulong a, ulong b)? ParseSymbol(string? symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) return null;
            var parts = symbol.Replace("_", "-").Split('-', '/', ':');
            if (parts.Length < 2) return null;
            if (ulong.TryParse(parts[0], out var a) && ulong.TryParse(parts[1], out var b))
                return (a, b);
            return null;
        }

        public async Task<object?> GetSymbolAsync(string symbol, CancellationToken ct)
        {
            var parsed = ParseSymbol(symbol);
            if (parsed == null) return null;
            var (a, b) = parsed.Value;
            var assetA = await _assetRepo.GetAssetAsync(a, ct);
            var assetB = await _assetRepo.GetAssetAsync(b, ct);
            if (assetA == null || assetB == null) return null;
            var decA = assetA.Params?.Decimals ?? 6;
            var decB = assetB.Params?.Decimals ?? 6;
            var priceScale = (int)Math.Pow(10, Math.Max(decA, decB));
            var name = $"{a}-{b}";
            return new SymbolDto
            {
                Name = name,
                Ticker = name,
                Description = $"{assetA.Params?.UnitName ?? a.ToString()} / {assetB.Params?.UnitName ?? b.ToString()}",
                Pricescale = priceScale,
                Supported_Resolutions = _supportedResolutions
            };
        }

        public async Task<IEnumerable<object>> SearchAsync(string query, int limit, CancellationToken ct)
        {
            query = query?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(query)) return Array.Empty<object>();
            var assets = await _assetRepo.GetAssetsAsync(null, query, 0, limit, ct);
            return assets.Select(a => (object)new SearchSymbolDto
            {
                Symbol = a.Index.ToString(),
                Full_Name = a.Index.ToString(),
                Description = a.Params?.Name ?? a.Params?.UnitName ?? a.Index.ToString(),
                Ticker = a.Index.ToString(),
            });
        }

        public object GetMarks() => Array.Empty<object>();
        public object GetTimescaleMarks() => Array.Empty<object>();

        public object GetQuotes(string symbols)
        {
            var list = symbols?.Trim().Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
            var resp = new QuotesResponseDto();
            foreach (var raw in list)
            {
                var sym = raw.Replace("\"", "").Trim();
                var parsed = ParseSymbol(sym);
                if (parsed == null) continue;
                var (a, b) = parsed.Value;
                var pool = _aggRepo.GetAggregatedPool(a, b);
                if (pool == null) continue;
                var oriented = pool;
                if (pool.AssetIdA != a || pool.AssetIdB != b)
                    oriented = (pool.AssetIdA == b && pool.AssetIdB == a) ? pool.Reverse() : pool;
                decimal price = oriented.VirtualSumALevel1ForPrice > 0 ? oriented.VirtualSumBLevel1ForPrice ?? 0 / (oriented.VirtualSumALevel1ForPrice ?? 0) : 0m;
                resp.D.Add(new QuoteEntryDto
                {
                    S = "ok",
                    N = sym,
                    V = new QuoteValueDto
                    {
                        Short_Name = sym,
                        Description = sym,
                        Price = price,
                        Volume = oriented.TVL_A + oriented.TVL_B,
                        Bid = price,
                        Ask = price,
                        High_Price = price,
                        Low_Price = price
                    }
                });
            }
            return resp;
        }

        /// <summary>Most bars one history request returns (the Elasticsearch page size).</summary>
        internal const int MaxHistoryBars = 5000;

        /// <summary>
        /// The series a history request reads: the stored pair of a candle document and whether
        /// its prices must be inverted for the requested orientation. Null when the request has
        /// no series (a pair of an asset with itself).
        /// </summary>
        internal static (ulong a, ulong b, bool invert)? ResolveHistorySeries(ulong assetA, ulong assetB, bool wantsUsd, ulong usdReferenceAssetId)
        {
            if (wantsUsd)
            {
                // USD-valuation candles are stored as (baseAsset, usdReferenceAsset)
                // without id ordering (see OHLCRepository.GetIntervalBuckets), so the
                // pair must NOT be canonicalized by min/max here. The base asset is
                // whichever side of the request is not the USD reference asset; when
                // the USD reference asset itself is charted both sides are equal.
                var baseAsset = (assetA == usdReferenceAssetId && assetB != usdReferenceAssetId) ? assetB : assetA;
                return (baseAsset, usdReferenceAssetId, false);
            }
            if (assetA == assetB) return null;
            var a = Math.Min(assetA, assetB);
            var b = Math.Max(assetA, assetB);
            return (a, b, a != assetA);
        }

        /// <summary>
        /// The Elasticsearch request of a history call.
        /// <para>
        /// Without <paramref name="countback"/>: the bars that start in [<paramref name="fromDt"/>,
        /// <paramref name="toDt"/>], oldest first.
        /// </para>
        /// <para>
        /// With <paramref name="countback"/> (UDF: it has priority over <c>from</c>): the newest
        /// <paramref name="countback"/> bars that start before <paramref name="toDt"/>, however far
        /// back they lie - <paramref name="fromDt"/> is not part of the query. A chart needs a
        /// number of bars, not a time window: a sparsely traded pair has a few bars per day, so a
        /// window sized "bars wanted x resolution" returned a fraction of them and the library
        /// asked again and again (60 requests for one chart load of VOTE/FOLKS, until the rate
        /// limit answered 429 and the chart showed no data).
        /// </para>
        /// </summary>
        internal static SearchRequest<OHLC> BuildHistoryRequest(ulong a, ulong b, string interval, bool wantsUsd, DateTime fromDt, DateTime toDt, int? countback)
        {
            var byCount = countback is > 0;
            // Explicit request object to avoid deep descriptor graphs
            return new SearchRequest<OHLC>("ohlc")
            {
                Size = byCount ? Math.Min(countback!.Value, MaxHistoryBars) : MaxHistoryBars,
                Sort = new List<SortOptions>
                {
                    // Newest first when counting back: the page must hold the bars next to `to`,
                    // not the oldest ones of the series. The response is put in time order again.
                    new SortOptions { Field = new FieldSort { Field = Infer.Field<OHLC>(f => f.StartTime), Order = byCount ? SortOrder.Desc : SortOrder.Asc } }
                },
                Query = new BoolQuery
                {
                    Filter = new List<Query>
                    {
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.AssetIdA), Value = a },
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.AssetIdB), Value = b },
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.Interval), Value = interval },
                        // If documents were created before `InUSDValuation` existed, they will not have the field.
                        // Such documents are treated as asset-valuation candles.
                        wantsUsd
                            ? new TermQuery { Field = Infer.Field<OHLC>(f => f.InUSDValuation), Value = true }
                            : new BoolQuery
                            {
                                Should = new List<Query>
                                {
                                    new TermQuery { Field = Infer.Field<OHLC>(f => f.InUSDValuation), Value = false },
                                    new BoolQuery { MustNot = new List<Query> { new ExistsQuery { Field = Infer.Field<OHLC>(f => f.InUSDValuation) } } }
                                },
                                MinimumShouldMatch = 1
                            },
                        // `to` is exclusive when counting back (UDF), so a client that drops the
                        // bar starting at `to` still holds the number of bars it asked for.
                        byCount
                            ? new DateRangeQuery { Field = Infer.Field<OHLC>(f => f.StartTime), Lt = toDt }
                            : new DateRangeQuery { Field = Infer.Field<OHLC>(f => f.StartTime), Gte = fromDt, Lte = toDt }
                    }
                }
            };
        }

        /// <summary>
        /// The UDF history answer for candle documents in any order: bars in time order, prices
        /// inverted (and high / low swapped, volume in the other asset) when the request charts
        /// the pair the other way round than it is stored. "no_data" when no document has prices.
        /// </summary>
        internal static HistoryResponseDto BuildHistoryResponse(IEnumerable<OHLC> documents, bool invert)
        {
            var resp = new HistoryResponseDto { S = "ok", T = new(), O = new(), H = new(), L = new(), C = new(), V = new() };

            foreach (var doc in documents.OrderBy(d => d.StartTime))
            {
                if (doc.Open == null || doc.High == null || doc.Low == null || doc.Close == null) continue;
                var ts = doc.StartTime.ToUnixTimeSeconds();
                resp.T.Add(ts);
                if (!invert)
                {
                    resp.O.Add(doc.Open.Value); resp.H.Add(doc.High.Value); resp.L.Add(doc.Low.Value); resp.C.Add(doc.Close.Value);
                    resp.V.Add(doc.VolumeBase ?? 0);
                }
                else
                {
                    decimal SafeInv(decimal x) => x == 0 ? 0 : 1 / x;
                    resp.O.Add(SafeInv(doc.Open.Value));
                    resp.H.Add(SafeInv(doc.Low.Value));
                    resp.L.Add(SafeInv(doc.High.Value));
                    resp.C.Add(SafeInv(doc.Close.Value));
                    resp.V.Add(doc.VolumeQuote ?? 0);
                }
            }
            if (resp.T.Count == 0) return new HistoryResponseDto { S = "no_data" };
            return resp;
        }

        public async Task<object> GetHistoryAsync(ulong assetA, ulong assetB, string resolution, long from, long to, int? countback, CancellationToken ct)
        {
            if (_elastic == null) return new HistoryResponseDto { S = "no_data" };

            var wantsUsd = false;
            var rawResolution = (resolution ?? string.Empty).Trim();
            if (rawResolution.EndsWith("-usd", StringComparison.OrdinalIgnoreCase))
            {
                wantsUsd = true;
                rawResolution = rawResolution[..^4];
            }
            else if (rawResolution.EndsWith("-asset", StringComparison.OrdinalIgnoreCase))
            {
                wantsUsd = false;
                rawResolution = rawResolution[..^6];
            }

            if (!_resolutionMap.TryGetValue(rawResolution, out var interval)) return new HistoryResponseDto { S = "error", Error = "Unsupported resolution" };

            // A count of 0 or less is no count: the request is a plain time window.
            var byCount = countback is > 0;
            var rejected = ResolveHistoryWindow(from, to, byCount, out var fromDt, out var toDt);
            if (rejected != null) return rejected;

            var series = ResolveHistorySeries(assetA, assetB, wantsUsd, _usdReferenceAssetId);
            if (series == null) return new HistoryResponseDto { S = "no_data" };
            var (a, b, invert) = series.Value;

            var request = BuildHistoryRequest(a, b, interval, wantsUsd, fromDt, toDt, countback);
            var search = await _elastic.SearchAsync<OHLC>(request, ct);

            if (!search.IsValidResponse)
                return FailedSearchResponse(byCount, search.ApiCallDetails?.HttpStatusCode);
            if (search.Hits.Count == 0)
                return new HistoryResponseDto { S = "no_data" };

            return BuildHistoryResponse(search.Documents, invert);
        }

        /// <summary>
        /// The time bounds of a history request, or the answer that ends it early (the return
        /// value): an error for a time a date cannot hold, "no_data" for an empty window.
        /// <paramref name="from"/> is not looked at when counting back - the client's window is
        /// only its guess of where the bars are, and it may lie anywhere.
        /// </summary>
        internal static HistoryResponseDto? ResolveHistoryWindow(long from, long to, bool byCount, out DateTime fromDt, out DateTime toDt)
        {
            fromDt = DateTime.MinValue;
            if (!TryFromUnixSeconds(to, out toDt)) return new HistoryResponseDto { S = "error", Error = "Invalid time range" };
            if (byCount) return null;
            if (!TryFromUnixSeconds(from, out fromDt)) return new HistoryResponseDto { S = "error", Error = "Invalid time range" };
            if (toDt <= fromDt) return new HistoryResponseDto { S = "no_data" };
            return null;
        }

        /// <summary>
        /// The answer when Elasticsearch did not answer the search.
        /// <para>
        /// Counting back, "no_data" means "no bar before <c>to</c>: the history ends here", and a
        /// chart stops asking. A search that failed (timeout, 429, 503) must not say that, or one
        /// hiccup shows "No data here" / cuts the older history off until the page is reloaded:
        /// it is an error. Only a missing index (404: a network that never stored a candle) is
        /// really no data.
        /// </para>
        /// <para>
        /// A time window request keeps answering "no_data", as it always did: its clients look
        /// for older bars themselves after an empty window.
        /// </para>
        /// </summary>
        internal static HistoryResponseDto FailedSearchResponse(bool byCount, int? httpStatusCode)
        {
            if (!byCount || httpStatusCode == 404) return new HistoryResponseDto { S = "no_data" };
            return new HistoryResponseDto { S = "error", Error = "History search failed" };
        }

        /// <summary>False for a value outside the range a date can hold (it used to throw: HTTP 500).</summary>
        internal static bool TryFromUnixSeconds(long seconds, out DateTime utc)
        {
            try
            {
                utc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                utc = default;
                return false;
            }
        }

        public async Task<SymbolInfoDto> GetSymbolInfoAsync(string symbols, CancellationToken ct)
        {
            var list = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var symList = new List<string>();
            var tickers = new List<string>();
            var desc = new List<string>();
            var types = new List<string>();
            var exchListed = new List<string>();
            var exchTraded = new List<string>();
            var sessions = new List<string>();
            var timezones = new List<string>();
            var minmov = new List<int>();
            var pricescales = new List<int>();
            var hasIntraday = new List<bool>();
            var supportedRes = new List<string[]>();

            foreach (var raw in list)
            {
                var parsed = ParseSymbol(raw);
                if (parsed == null) continue;
                var (a, b) = parsed.Value;
                var assetA = await _assetRepo.GetAssetAsync(a, ct);
                var assetB = await _assetRepo.GetAssetAsync(b, ct);
                if (assetA == null || assetB == null) continue;
                var decA = assetA.Params?.Decimals ?? 6;
                var decB = assetB.Params?.Decimals ?? 6;
                var priceScale = (int)Math.Pow(10, Math.Max(decA, decB));

                symList.Add(raw);
                tickers.Add(raw);
                desc.Add($"{assetA.Params?.UnitName ?? a.ToString()} / {assetB.Params?.UnitName ?? b.ToString()}");
                types.Add("crypto");
                exchListed.Add("AVM");
                exchTraded.Add("AVM");
                sessions.Add("24x7");
                timezones.Add("UTC");
                minmov.Add(1);
                pricescales.Add(priceScale);
                hasIntraday.Add(true);
                supportedRes.Add(_supportedResolutions);
            }
            return new SymbolInfoDto
            {
                Symbols = symList.ToArray(),
                Tickers = tickers.ToArray(),
                Description = desc.ToArray(),
                Type = types.ToArray(),
                ExchangeListed = exchListed.ToArray(),
                ExchangeTraded = exchTraded.ToArray(),
                Session = sessions.ToArray(),
                Timezone = timezones.ToArray(),
                Minmov = minmov.ToArray(),
                Pricescale = pricescales.ToArray(),
                HasIntraday = hasIntraday.ToArray(),
                SupportedResolutions = supportedRes.ToArray()
            };
        }

        public async Task<decimal?> GetHistoricalPriceAsync(ulong assetId, TimeSpan ago, CancellationToken ct)
        {
            if (_elastic == null) return null;

            var now = DateTimeOffset.UtcNow;
            var targetTime = now - ago;
            var fromDt = targetTime.UtcDateTime;
            var toDt = now.UtcDateTime;

            var usdcAssetId = _usdReferenceAssetId;

            var request = new SearchRequest<OHLC>("ohlc")
            {
                Size = 1,
                Sort = new List<SortOptions>
                {
                    new SortOptions { Field = new FieldSort { Field = Infer.Field<OHLC>(f => f.StartTime), Order = SortOrder.Desc } }
                },
                Query = new BoolQuery
                {
                    Filter = new List<Query>
                    {
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.AssetIdA), Value = assetId },
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.AssetIdB), Value = usdcAssetId },
                        // 1h, not 1m: these baselines feed PriceUSD1H/24H/7D and the Top
                        // gainers/losers percentages. The 1h USD series is the one covered by the
                        // one-shot historical repair (OhlcUsdRepairService) and is far less noisy
                        // than a single 1m trade print; polluted legacy 1m candles (pre
                        // trusted-anchor fix) are never rebuilt and must not anchor any metric.
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.Interval), Value = "1h" },
                        new TermQuery { Field = Infer.Field<OHLC>(f => f.InUSDValuation), Value = true },
                        new DateRangeQuery { Field = Infer.Field<OHLC>(f => f.StartTime), Lte = fromDt }
                    }
                }
            };

            var search = await _elastic.SearchAsync<OHLC>(request, ct);

            if (!search.IsValidResponse || search.Hits.Count == 0 || search.Documents.FirstOrDefault()?.Close == null)
                return null;

            var doc = search.Documents.First();
            if(doc.StartTime > targetTime) return null;

            return doc.Close;
        }
    }
}
