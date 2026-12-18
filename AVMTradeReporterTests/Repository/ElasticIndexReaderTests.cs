using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Algorand;
using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Repository;
using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PoolModel = AVMTradeReporter.Models.Data.Pool;

namespace AVMTradeReporterTests.Repository
{
    /// <summary>
    /// Issue #53: a start loaded the pools (and asset snapshots) with ONE search, which returns at most 10 000 documents -
    /// Algorand mainnet had 12 232 pools. These tests drive the REAL client (Program.cs settings) against a local server that
    /// pages a point in time like Elasticsearch does.
    /// </summary>
    public class ElasticIndexReaderTests
    {
        private sealed class Doc
        {
            public string? Name { get; set; }
        }

        /// <summary>
        /// A local stand-in for Elasticsearch: <c>POST /{index}/_pit</c> opens a point in time, <c>POST /_search</c> with that
        /// point in time pages the documents in <c>_shard_doc</c> order after <c>search_after</c>, <c>POST /{index}/_search</c>
        /// is a plain search (at most 10 000 hits) and <c>DELETE /_pit</c> closes it.
        /// </summary>
        private sealed class PagingElastic : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly Task _serve;
            private readonly string _index;
            private readonly IReadOnlyList<Dictionary<string, object>> _sources;
            private int _pitGeneration;

            public Uri Url { get; }
            /// <summary>Status and body of the open-point-in-time answer; null = open it.</summary>
            public (int Status, string Body)? PitAnswer { get; set; }
            public ConcurrentQueue<string> Requests { get; } = new();
            public ConcurrentQueue<string> PitIdsSearched { get; } = new();
            public ConcurrentQueue<string> PitIdsClosed { get; } = new();
            public ConcurrentQueue<string> SearchBodies { get; } = new();
            /// <summary>The point-in-time page (1-based) answered with a 503.</summary>
            public int? FailingPage { get; set; }
            /// <summary>Closing the point in time hangs (an overloaded node): never answered while the test runs.</summary>
            public bool HangOnClose { get; set; }
            /// <summary>Every point-in-time page from this one (1-based) on is answered with a 503.</summary>
            public int? FailingFromPage { get; set; }
            /// <summary>The point-in-time page (1-based) answered 200 with one failed shard and half of its documents.</summary>
            public int? ShardFailurePage { get; set; }
            private int _pagesServed;

            public PagingElastic(string index, IReadOnlyList<Dictionary<string, object>> sources)
            {
                _index = index;
                _sources = sources;
                for (var attempt = 0; ; attempt++)
                {
                    var probe = new TcpListener(IPAddress.Loopback, 0);
                    probe.Start();
                    var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                    probe.Stop();
                    try
                    {
                        _listener.Prefixes.Clear();
                        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                        _listener.Start();
                        Url = new Uri($"http://127.0.0.1:{port}");
                        break;
                    }
                    catch (HttpListenerException) when (attempt < 5)
                    {
                    }
                }
                _serve = Task.Run(async () =>
                {
                    while (_listener.IsListening)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await _listener.GetContextAsync(); } catch { return; }
                        try
                        {
                            await AnswerAsync(ctx);
                        }
                        catch (Exception ex)
                        {
                            Requests.Enqueue("fake failed: " + ex.Message);
                            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                        }
                    }
                });
            }

            private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
            {
                // the client compresses request bodies
                var gzip = string.Equals(request.Headers["Content-Encoding"], "gzip", StringComparison.OrdinalIgnoreCase);
                using var input = gzip ? new System.IO.Compression.GZipStream(request.InputStream, System.IO.Compression.CompressionMode.Decompress) : request.InputStream;
                using var reader = new StreamReader(input, Encoding.UTF8);
                return await reader.ReadToEndAsync();
            }

            private string Hits(IEnumerable<(int Position, Dictionary<string, object> Source)> page, string? pitId, int failedShards = 0)
            {
                var hits = page.Select(p => new Dictionary<string, object>
                {
                    ["_index"] = _index,
                    ["_id"] = "doc-" + p.Position,
                    ["_score"] = (object?)null!,
                    ["_source"] = p.Source,
                    ["sort"] = new object[] { p.Position },
                }).ToList();
                var body = new Dictionary<string, object>
                {
                    ["took"] = 1,
                    ["timed_out"] = false,
                    ["_shards"] = new Dictionary<string, object> { ["total"] = 2, ["successful"] = 2 - failedShards, ["skipped"] = 0, ["failed"] = failedShards },
                    ["hits"] = new Dictionary<string, object>
                    {
                        ["total"] = new Dictionary<string, object> { ["value"] = Math.Min(_sources.Count, 10_000), ["relation"] = _sources.Count > 10_000 ? "gte" : "eq" },
                        ["max_score"] = (object?)null!,
                        ["hits"] = hits,
                    },
                };
                if (pitId != null) body["pit_id"] = pitId;
                return JsonSerializer.Serialize(body);
            }

            private async Task AnswerAsync(HttpListenerContext ctx)
            {
                var path = ctx.Request.Url!.AbsolutePath;
                var method = ctx.Request.HttpMethod;
                Requests.Enqueue(method + " " + ctx.Request.RawUrl);
                var status = 200;
                string body;
                if (method == "POST" && path == $"/{_index}/_pit")
                {
                    if (PitAnswer is { } answer)
                    {
                        status = answer.Status;
                        body = answer.Body;
                    }
                    else
                    {
                        body = JsonSerializer.Serialize(new Dictionary<string, object> { ["id"] = "pit-" + Interlocked.Increment(ref _pitGeneration) });
                    }
                }
                else if (method == "DELETE" && path == "/_pit" && HangOnClose)
                {
                    // never answered: the serve loop goes on with the next request
                    _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => { try { ctx.Response.Abort(); } catch { } });
                    return;
                }
                else if (method == "DELETE" && path == "/_pit")
                {
                    using var closed = JsonDocument.Parse(await ReadBodyAsync(ctx.Request));
                    PitIdsClosed.Enqueue(closed.RootElement.GetProperty("id").GetString()!);
                    body = "{\"succeeded\":true,\"num_freed\":1}";
                }
                else if (path == "/_search")
                {
                    var raw = await ReadBodyAsync(ctx.Request);
                    SearchBodies.Enqueue(raw);
                    using var request = JsonDocument.Parse(raw);
                    var root = request.RootElement;
                    PitIdsSearched.Enqueue(root.GetProperty("pit").GetProperty("id").GetString()!);
                    var size = root.GetProperty("size").GetInt32();
                    var after = root.TryGetProperty("search_after", out var sa) ? sa[0].GetInt32() : -1;
                    var page = _sources.Select((s, i) => (i, s)).Where(p => p.i > after).Take(size).ToList();
                    var pageNumber = Interlocked.Increment(ref _pagesServed);
                    if (pageNumber == FailingPage || pageNumber >= FailingFromPage)
                    {
                        status = 503;
                        body = "{\"error\":{\"type\":\"search_phase_execution_exception\",\"reason\":\"all shards failed\"},\"status\":503}";
                    }
                    else if (pageNumber == ShardFailurePage)
                    {
                        // what a 200 with allow_partial_search_results looks like: fewer documents, one failed shard
                        body = Hits(page.Take(page.Count / 2), "pit-" + Interlocked.Increment(ref _pitGeneration), failedShards: 1);
                    }
                    else
                    {
                        // Elasticsearch may hand out a new id with any page: the next page must use it
                        body = Hits(page, "pit-" + Interlocked.Increment(ref _pitGeneration));
                    }
                }
                else if (path == $"/{_index}/_search")
                {
                    SearchBodies.Enqueue(await ReadBodyAsync(ctx.Request));
                    body = Hits(_sources.Select((s, i) => (i, s)).Take(10_000), null);
                }
                else if (path.EndsWith("/_search", StringComparison.Ordinal))
                {
                    body = Hits(Enumerable.Empty<(int, Dictionary<string, object>)>(), null);
                }
                else
                {
                    body = "{\"acknowledged\":true}";
                }
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.Headers.Set("X-Elastic-Product", "Elasticsearch");
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }

            public ElasticsearchClient CreateClient() => new(new ElasticsearchClientSettings(Url)
                // the settings of Program.cs that decide how an error is reported
                .ThrowExceptions()
                .EnableDebugMode()
                .PrettyJson()
                .RequestTimeout(TimeSpan.FromSeconds(30)));

            public void Dispose()
            {
                _listener.Stop();
                _serve.Wait(TimeSpan.FromSeconds(5));
            }
        }

        private const int MainnetSizedCount = 12_345;

        private static List<Dictionary<string, object>> Docs(int count) =>
            Enumerable.Range(0, count).Select(i => new Dictionary<string, object> { ["name"] = "d" + i }).ToList();

        [Test]
        public async Task ReadAll_ReturnsEveryDocumentOnce_BeyondTheSingleSearchWindow()
        {
            using var elastic = new PagingElastic("docs", Docs(MainnetSizedCount));
            var fellBack = false;

            var hits = await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 5_000, onFallback: _ => fellBack = true);

            Assert.That(fellBack, Is.False, string.Join(" | ", elastic.Requests));
            Assert.That(hits.Select(h => h.Source!.Name), Is.EqualTo(Enumerable.Range(0, MainnetSizedCount).Select(i => "d" + i)));
            // 5000 + 5000 + 2345: the short page ends the read
            Assert.That(elastic.PitIdsSearched, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task ReadAll_UsesThePointInTimeIdOfThePreviousPage_AndClosesTheLastOne()
        {
            using var elastic = new PagingElastic("docs", Docs(25));

            var hits = await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 10);

            Assert.That(hits, Has.Count.EqualTo(25));
            // opened as pit-1; every page answer carries a new id that the next request must send
            Assert.That(elastic.PitIdsSearched, Is.EqualTo(new[] { "pit-1", "pit-2", "pit-3" }));
            Assert.That(elastic.PitIdsClosed, Is.EqualTo(new[] { "pit-4" }));
        }

        [Test]
        public async Task ReadAll_AHangingClose_DoesNotHoldTheStart()
        {
            // the start awaits the read: closing the point in time is best effort and short, not the request timeout
            using var elastic = new PagingElastic("docs", Docs(25)) { HangOnClose = true };
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var hits = await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 10);

            Assert.That(hits, Has.Count.EqualTo(25));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)));
        }

        [Test]
        public async Task ReadAll_AnExactMultipleOfThePageSize_EndsOnTheEmptyPage()
        {
            using var elastic = new PagingElastic("docs", Docs(20));

            var hits = await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 10);

            Assert.That(hits, Has.Count.EqualTo(20));
            Assert.That(elastic.PitIdsSearched, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task ReadAll_PassesTheCallersSourceFilter_OnEveryPage()
        {
            using var elastic = new PagingElastic("docs", Docs(25));

            await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", s => s.SourceIncludes(new Field[] { "name" }), CancellationToken.None, pageSize: 10);

            Assert.That(elastic.SearchBodies, Has.Count.EqualTo(3));
            foreach (var body in elastic.SearchBodies)
            {
                using var json = JsonDocument.Parse(body);
                Assert.That(json.RootElement.GetProperty("sort").GetRawText(), Does.Contain("_shard_doc"), body);
            }
            // SourceIncludes travels as the _source_includes query parameter
            var pages = elastic.Requests.Where(r => r.StartsWith("POST /_search", StringComparison.Ordinal)).ToList();
            Assert.That(pages, Has.Count.EqualTo(3));
            Assert.That(pages, Has.All.Contains("_source_includes=name"));
        }

        [TestCase(400, "{\"error\":\"no handler found for uri [/docs/_pit?keep_alive=2m] and method [POST]\",\"status\":400}")]
        [TestCase(405, "{\"error\":\"Incorrect HTTP method for uri [/docs/_pit] and method [POST], allowed: [GET]\",\"status\":405}")]
        [TestCase(501, "{\"error\":{\"type\":\"exception\",\"reason\":\"not implemented\"},\"status\":501}")]
        [TestCase(403, "{\"error\":{\"type\":\"security_exception\",\"reason\":\"action [indices:data/read/open_point_in_time] is unauthorized\"},\"status\":403}")]
        public async Task ReadAll_OnAClusterWithoutPointsInTime_FallsBackToTheSingleSearch(int status, string body)
        {
            // never less than what every caller loaded before: one plain search
            using var elastic = new PagingElastic("docs", Docs(MainnetSizedCount)) { PitAnswer = (status, body) };
            Exception? reported = null;

            var hits = await ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, onFallback: ex => reported = ex);

            Assert.That(reported, Is.Not.Null);
            Assert.That(hits, Has.Count.EqualTo(10_000));
            Assert.That(elastic.PitIdsClosed, Is.Empty);
        }

        [TestCase(500, "{\"error\":{\"type\":\"exception\",\"reason\":\"boom\"},\"status\":500}")]
        [TestCase(503, "{\"error\":{\"type\":\"exception\",\"reason\":\"busy\"},\"status\":503}")]
        [TestCase(429, "{\"error\":{\"type\":\"es_rejected_execution_exception\",\"reason\":\"queue full\"},\"status\":429}")]
        // a cluster WITH points in time that rejects this one (keep_alive above search.max_keep_alive): a real error
        [TestCase(400, "{\"error\":{\"type\":\"illegal_argument_exception\",\"reason\":\"Keep alive for request (2m) is too large. It must be less than (1m)\"},\"status\":400}")]
        [TestCase(200, "{}")]
        public async Task ReadAll_ATransientFailureOpeningThePointInTime_IsThrown_NotA10000Fallback(int status, string body)
        {
            // a "successful" load of the first 10 000 would never be retried: the load must fail and be retried instead
            using var elastic = new PagingElastic("docs", Docs(MainnetSizedCount)) { PitAnswer = (status, body) };
            var fellBack = false;

            await Assert.CatchAsync(() => ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, onFallback: _ => fellBack = true));

            Assert.That(fellBack, Is.False);
            Assert.That(elastic.Requests.Any(r => r.StartsWith("POST /docs/_search", StringComparison.Ordinal)), Is.False, "no single-search fallback");
        }

        [Test]
        public async Task ReadAll_AsksForNoPartialResults_AndAFailedShardFailsThePage()
        {
            using var elastic = new PagingElastic("docs", Docs(25)) { ShardFailurePage = 2 };

            var ex = await Assert.CatchAsync(() => ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 10));

            Assert.That(ex!.Message, Does.Contain("shard"));
            Assert.That(elastic.Requests.Where(r => r.StartsWith("POST /_search", StringComparison.Ordinal)), Has.All.Contains("allow_partial_search_results=false"));
            Assert.That(elastic.PitIdsClosed, Has.Count.EqualTo(1), "the point in time is closed after a failure too");
        }

        [Test]
        public async Task ReadAll_AFailedPage_IsThrown()
        {
            using var elastic = new PagingElastic("docs", Docs(25)) { FailingPage = 2 };

            await Assert.CatchAsync(() => ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, pageSize: 10));

            Assert.That(elastic.PitIdsClosed, Has.Count.EqualTo(1));
        }

        private static AssetRepository Assets(PagingElastic elastic) =>
            new(null!, new LoggerFactory().CreateLogger<AssetRepository>(), elasticClient: elastic.CreateClient())
            {
                SnapshotLoadRetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero },
            };

        [Test]
        public async Task AnAssetHydrationWithOneFailedPage_IsReadAgain_AndComplete()
        {
            // the hydration runs once per start: a blip must not leave the pod without a token list
            using var elastic = new PagingElastic("assets", Docs(MainnetSizedCount)) { FailingPage = 2 };

            var snapshots = await Assets(elastic).LoadSnapshotsFromElasticsearchAsync(CancellationToken.None);

            Assert.That(snapshots, Has.Count.EqualTo(MainnetSizedCount));
        }

        [Test]
        public async Task AnAssetHydrationAgainstAMissingIndex_IsEmpty_WithoutRetrying()
        {
            const string missing = "{\"error\":{\"root_cause\":[{\"type\":\"index_not_found_exception\",\"reason\":\"no such index [assets]\",\"index\":\"assets\"}],\"type\":\"index_not_found_exception\",\"reason\":\"no such index [assets]\",\"index\":\"assets\"},\"status\":404}";
            using var elastic = new PagingElastic("assets", Docs(3)) { PitAnswer = (404, missing) };

            var snapshots = await Assets(elastic).LoadSnapshotsFromElasticsearchAsync(CancellationToken.None);

            Assert.That(snapshots, Is.Empty);
            Assert.That(elastic.Requests.Count(r => r.StartsWith("POST /assets/_pit", StringComparison.Ordinal)), Is.EqualTo(1));
        }

        [Test]
        public async Task TheAssetHydration_ReadsEverySnapshot()
        {
            using var elastic = new PagingElastic("assets", Docs(MainnetSizedCount));

            var snapshots = await Assets(elastic).LoadSnapshotsFromElasticsearchAsync(CancellationToken.None);

            Assert.That(snapshots, Has.Count.EqualTo(MainnetSizedCount));
        }

        [Test]
        public async Task AnAssetHydrationWhoseSecondPageFails_HydratesNothing_NotAPartialSet()
        {
            // a partial set would be written to Redis, and every later start would trust Redis over Elasticsearch
            using var elastic = new PagingElastic("assets", Docs(MainnetSizedCount)) { FailingFromPage = 2 };

            var snapshots = await Assets(elastic).LoadSnapshotsFromElasticsearchAsync(CancellationToken.None);

            Assert.That(snapshots, Is.Empty);
            Assert.That(elastic.Requests.Count(r => r.StartsWith("POST /assets/_pit", StringComparison.Ordinal)), Is.EqualTo(3), "three attempts");
        }

        [Test]
        public async Task ReadAll_AMissingIndex_IsThrownAsTheRecognisableAnswer_NotAFallback()
        {
            const string missing = "{\"error\":{\"root_cause\":[{\"type\":\"index_not_found_exception\",\"reason\":\"no such index [docs]\",\"index\":\"docs\"}],\"type\":\"index_not_found_exception\",\"reason\":\"no such index [docs]\",\"index\":\"docs\"},\"status\":404}";
            using var elastic = new PagingElastic("docs", Docs(3)) { PitAnswer = (404, missing) };
            var fellBack = false;

            var ex = await Assert.CatchAsync(() => ElasticIndexReader.ReadAllAsync<Doc>(elastic.CreateClient(), "docs", null, CancellationToken.None, onFallback: _ => fellBack = true));

            Assert.That(ElasticErrors.IsIndexNotFound(ex, "docs"), Is.True, $"recognised: {ex}");
            Assert.That(fellBack, Is.False);
        }

        // ------------------------------------------------------------------ the pool load of a start

        private const ulong FirstAppId = 7_000_000;

        private static IEnumerable<string> PoolAddresses() =>
            Enumerable.Range(0, MainnetSizedCount).Select(i => Address.ForApplication(FirstAppId + (ulong)i).EncodeAsString());

        [TearDown]
        public void RemoveTestPoolsFromTheStaticCache()
        {
            var cache = (ConcurrentDictionary<string, PoolModel>)typeof(PoolRepository).GetField("_poolsCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var address in PoolAddresses()) cache.TryRemove(address, out _);
        }

        private static List<Dictionary<string, object>> MainnetSizedPools() =>
            Enumerable.Range(0, MainnetSizedCount).Select(i => new Dictionary<string, object>
            {
                ["poolAddress"] = Address.ForApplication(FirstAppId + (ulong)i).EncodeAsString(),
                ["poolAppId"] = FirstAppId + (ulong)i,
                ["protocol"] = DEXProtocol.Biatec.ToString(),
            }).ToList();

        private static PoolRepository Repository(PagingElastic elastic)
        {
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, Options.Create(new AppConfiguration()), null!, null, null);
            return new PoolRepository(elastic.CreateClient(), new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, new OptionsWrapper<AppConfiguration>(new AppConfiguration()), null!, null, null)
            {
                PoolLoadRetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero },
            };
        }

        [Test]
        public async Task AStart_WhosePagesKeepFailing_IsAFailedLoad_NotAPartialSuccess()
        {
            // a failed load is retried (PoolRepository.FailedLoadRetryInterval); 5 000 pools reported as "loaded" would not be
            using var elastic = new PagingElastic("pools", MainnetSizedPools()) { FailingFromPage = 2 };
            var repository = Repository(elastic);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.False);
            Assert.That(elastic.Requests.Count(r => r.StartsWith("POST /pools/_pit", StringComparison.Ordinal)), Is.EqualTo(3), "three attempts");
            var loaded = repository.GetAllPoolAddresses().ToHashSet();
            Assert.That(PoolAddresses().Count(loaded.Contains), Is.Zero, "nothing of a failed read enters the cache");
        }

        [Test]
        public async Task AStart_WithOneFailedPage_ReadsAgain_AndLoadsEveryPool()
        {
            // the port must not open without pools because of one blip (HA rule)
            using var elastic = new PagingElastic("pools", MainnetSizedPools()) { FailingPage = 2 };
            var repository = Repository(elastic);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.True);
            var loaded = repository.GetAllPoolAddresses().ToHashSet();
            Assert.That(PoolAddresses().Count(loaded.Contains), Is.EqualTo(MainnetSizedCount));
        }

        [Test]
        public async Task AStart_ADocumentWithoutPoolAddress_DoesNotStopTheLoad()
        {
            // the document is keyed by its id (as the purge scan does) and judged by the purge; the load goes on past it
            var pools = MainnetSizedPools();
            pools[11_000].Remove("poolAddress");
            using var elastic = new PagingElastic("pools", pools);
            var repository = Repository(elastic);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.True);
            var loaded = repository.GetAllPoolAddresses().ToHashSet();
            Assert.That(PoolAddresses().Count(loaded.Contains), Is.EqualTo(MainnetSizedCount - 1));
            Assert.That(loaded, Does.Not.Contain("doc-11000"), "not an address: the purge removes it");
        }

        [Test]
        public async Task AStart_LoadsEveryPool_NotTheFirst10000()
        {
            using var elastic = new PagingElastic("pools", MainnetSizedPools());
            var repository = Repository(elastic);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.True);
            var loaded = repository.GetAllPoolAddresses().ToHashSet();
            Assert.That(PoolAddresses().Count(loaded.Contains), Is.EqualTo(MainnetSizedCount), string.Join(" | ", elastic.Requests.Take(20)));
        }
    }
}
