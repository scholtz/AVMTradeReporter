using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Algorand;
using Algorand.Algod;
using AVMTradeReporter.Controllers;
using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.Pool;
using AVMTradeReporter.Repository;
using Elastic.Clients.Elasticsearch;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PoolModel = AVMTradeReporter.Models.Data.Pool;

namespace AVMTradeReporterTests.Security
{
    /// <summary>
    /// Issue #50: GET /api/pool/reload passed its poolAddress query parameter to the pool processor, which read the state of
    /// the given application and stored it as a new pool under that string. On mainnet six such records existed
    /// ("FAKEPOOLWRITE1", "a/b", "../../x", "x?y", "sp ace" for application 3725020876 and "PENTESTSCANPOOLPROOF" for
    /// 3728227896), each counting the real pool's reserves again in its pair. These tests pin the three layers of the fix:
    /// the processors refuse an address that cannot be the pool's escrow before any read, the endpoint only refreshes a
    /// known pool, and a start removes records that violate the rule.
    /// </summary>
    public class PoolAddressValidationTests
    {
        private const ulong BiatecAppId = 3725020876;
        private const ulong OtherAppId = 3728227896;
        // a real Tiny pool (logic signature account) - valid, and not an application address
        private const string TinyPoolAddress = "2PIFZW53RHCSFSYMCFUBW4XOCXOMB7XOYQSQ6KGT3KVGJTL4HM6COZRNMM";
        private static readonly string BiatecPoolAddress = Address.ForApplication(BiatecAppId).EncodeAsString();
        private static readonly string OtherPoolAddress = Address.ForApplication(OtherAppId).EncodeAsString();

        /// <summary>The keys found on mainnet, plus the shapes a caller would try next.</summary>
        private static readonly string[] MadeUpAddresses =
        {
            "FAKEPOOLWRITE1", "a/b", "../../x", "x?y", "sp ace", "PENTESTSCANPOOLPROOF", "", " ",
            // 58 characters of the right alphabet, wrong checksum
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            // a valid address in lower case: another key for the same account
            "2pifzw53rhcsfsymcfubw4xocxomb7xoyqsq6kgt3kvgjtl4hm6cozrnmm",
        };

        // ---------------------------------------------------------------- the rule

        [Test]
        public void TheMainnetAddressOfThePool_IsItsApplicationAddress()
        {
            // the escrow shown for pool 3725020876 before the made up copies appeared
            Assert.That(BiatecPoolAddress, Is.EqualTo("LBBO26RPCKBW53DN653VZS5AE7VNVLDHJKAHNBHDC4TRCEBEMLQAGPQSHE"));
        }

        [TestCaseSource(nameof(MadeUpAddresses))]
        public void AMadeUpAddress_IsAViolationForEveryProtocol(string address)
        {
            foreach (var protocol in Enum.GetValues<DEXProtocol>())
            {
                Assert.That(PoolAddressValidator.GetViolation(protocol, address, BiatecAppId), Is.Not.Null, $"{protocol} accepted '{address}'");
            }
            Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Biatec, null, BiatecAppId), Is.Not.Null);
        }

        [TestCase(DEXProtocol.Biatec)]
        [TestCase(DEXProtocol.Pact)]
        public void AnApplicationPool_LivesAtItsApplicationAddressOnly(DEXProtocol protocol)
        {
            Assert.That(PoolAddressValidator.GetViolation(protocol, BiatecPoolAddress, BiatecAppId), Is.Null);
            // valid addresses, but not this application's escrow: another pool's, a Tiny pool's
            Assert.That(PoolAddressValidator.GetViolation(protocol, OtherPoolAddress, BiatecAppId), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetViolation(protocol, TinyPoolAddress, BiatecAppId), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetViolation(protocol, BiatecPoolAddress, 0), Is.Not.Null, "nothing can be loaded for application 0");
        }

        [Test]
        public void ATinyPool_IsALogicSignatureAccount_OnlyItsFormatIsChecked()
        {
            Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, 1002541853), Is.Null);
        }

        [Test]
        public void AStoredPool_IsOnlyAViolationOnEvidence()
        {
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }), Is.Null);
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Tiny }), Is.Null);
            // a pool labelled Scam keeps the address it was stored under
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Scam }), Is.Null);
            // no application id: nothing to compare the address with
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = 0, Protocol = DEXProtocol.Pact }), Is.Null);

            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = "FAKEPOOLWRITE1", PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = "sp ace", PoolAppId = 0, Protocol = DEXProtocol.Scam }), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }), Is.Not.Null);
        }

        [Test]
        public void AnEvent_IsOnlyAppliedToThePoolOfItsOwnApplication()
        {
            var biatec = new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec };
            var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Tiny };

            Assert.That(PoolAddressValidator.GetEventViolation(biatec, DEXProtocol.Biatec, BiatecPoolAddress, BiatecAppId), Is.Null);
            Assert.That(PoolAddressValidator.GetEventViolation(tiny, DEXProtocol.Tiny, TinyPoolAddress, 1002541853), Is.Null);

            // [pay -> real pool][call of a foreign application with a swap selector]: the processor reports a trade of the
            // foreign application at the real pool's address
            Assert.That(PoolAddressValidator.GetEventViolation(biatec, DEXProtocol.Biatec, BiatecPoolAddress, OtherAppId), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetEventViolation(biatec, DEXProtocol.Pact, BiatecPoolAddress, OtherAppId), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetEventViolation(tiny, DEXProtocol.Pact, TinyPoolAddress, OtherAppId), Is.Not.Null);
            // a pool stored without an application id still refuses an application event at an address that is not the application's
            var withoutId = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 0, Protocol = DEXProtocol.Tiny };
            Assert.That(PoolAddressValidator.GetEventViolation(withoutId, DEXProtocol.Pact, TinyPoolAddress, OtherAppId), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetEventViolation(withoutId, DEXProtocol.Tiny, TinyPoolAddress, 1002541853), Is.Null);
        }

        [Test]
        public void AKeyInALogLine_CannotForgeALine()
        {
            Assert.That(PoolAddressValidator.ForLog("a\r\nERROR forged"), Is.EqualTo("a??ERROR forged"));
            Assert.That(PoolAddressValidator.ForLog(new string('x', 500)).Length, Is.LessThan(100));
            Assert.That(PoolAddressValidator.ForLog(null), Is.EqualTo("(null)"));
        }

        // ---------------------------------------------------------------- the processors

        private static IPoolProcessor CreateProcessor(DEXProtocol protocol, IDefaultApi algod, IPoolRepository repository)
        {
            var loggers = new LoggerFactory();
            return protocol switch
            {
                DEXProtocol.Biatec => new BiatecPoolProcessor(algod, repository, loggers.CreateLogger<BiatecPoolProcessor>(), new MockAssetRepository()),
                DEXProtocol.Pact => new PactPoolProcessor(algod, repository, loggers.CreateLogger<PactPoolProcessor>(), new MockAssetRepository()),
                DEXProtocol.Tiny => new TinyPoolProcessor(algod, repository, loggers.CreateLogger<TinyPoolProcessor>(), new MockAssetRepository()),
                _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
            };
        }

        private static IEnumerable<TestCaseData> ProcessorAndMadeUpAddress()
        {
            foreach (var protocol in new[] { DEXProtocol.Biatec, DEXProtocol.Pact, DEXProtocol.Tiny })
            {
                foreach (var address in MadeUpAddresses) yield return new TestCaseData(protocol, address);
            }
            // a valid address that is not the application's: the record of one pool filled with the state of another application
            yield return new TestCaseData(DEXProtocol.Biatec, OtherPoolAddress);
            yield return new TestCaseData(DEXProtocol.Pact, OtherPoolAddress);
            yield return new TestCaseData(DEXProtocol.Pact, TinyPoolAddress);
        }

        [TestCaseSource(nameof(ProcessorAndMadeUpAddress))]
        public async Task AProcessor_RefusesAnAddressThatIsNotThePools_BeforeAnyReadOrWrite(DEXProtocol protocol, string address)
        {
            // strict mocks: any algod read, any repository lookup or store fails the test
            var algod = new Mock<IDefaultApi>(MockBehavior.Strict);
            var repository = new Mock<IPoolRepository>(MockBehavior.Strict);
            var processor = CreateProcessor(protocol, algod.Object, repository.Object);

            var ex = await Assert.ThrowsAsync<InvalidPoolAddressException>(() => processor.LoadPoolAsync(address, BiatecAppId));

            if (address.Length > 3) Assert.That(ex!.Message, Does.Not.Contain(address), "the message must not echo caller input");
            algod.VerifyNoOtherCalls();
            repository.VerifyNoOtherCalls();
        }

        // ---------------------------------------------------------------- the endpoint

        private sealed class RecordingProcessor : IPoolProcessor
        {
            public List<(string Address, ulong AppId)> Calls { get; } = new();
            public Exception? Throw { get; set; }

            public Task<PoolModel> LoadPoolAsync(string address, ulong appId)
            {
                Calls.Add((address, appId));
                if (Throw != null) throw Throw;
                return Task.FromResult(new PoolModel { PoolAddress = address, PoolAppId = appId });
            }
        }

        private static (PoolController Controller, RecordingProcessor Processor) CreateController(params PoolModel[] knownPools)
        {
            var processor = new RecordingProcessor();
            var repository = new Mock<IPoolRepository>(MockBehavior.Strict);
            repository.Setup(r => r.GetPoolProcessor(It.Is<DEXProtocol>(p => p != DEXProtocol.Scam))).Returns(processor);
            repository.Setup(r => r.GetPoolProcessor(DEXProtocol.Scam)).Returns((IPoolProcessor?)null);
            repository.Setup(r => r.GetCachedPool(It.IsAny<string>())).Returns((string a) => knownPools.FirstOrDefault(p => p.PoolAddress == a));
            var controller = new PoolController(repository.Object, new LoggerFactory().CreateLogger<PoolController>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
            return (controller, processor);
        }

        private static PoolModel KnownBiatecPool() => new() { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec };

        private static int StatusOf(ActionResult<object> result) => ((ObjectResult)result.Result!).StatusCode ?? 200;

        [TestCaseSource(nameof(MadeUpAddresses))]
        public async Task Reload_WithAMadeUpAddress_IsABadRequestAndReachesNoProcessor(string address)
        {
            var (controller, processor) = CreateController(KnownBiatecPool());

            var result = await controller.Reload(DEXProtocol.Biatec, BiatecAppId, address);

            Assert.That(StatusOf(result), Is.EqualTo(400));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_OfAKnownPool_RefreshesIt()
        {
            var (controller, processor) = CreateController(KnownBiatecPool());

            var result = await controller.Reload(DEXProtocol.Biatec, BiatecAppId, BiatecPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(200));
            Assert.That(processor.Calls, Is.EqualTo(new[] { (BiatecPoolAddress, BiatecAppId) }));
        }

        [Test]
        public async Task Reload_NeverCreatesAPool()
        {
            // a real pool on chain (valid address, matching application) that the indexer has not registered
            var (controller, processor) = CreateController(KnownBiatecPool());

            var result = await controller.Reload(DEXProtocol.Biatec, OtherAppId, OtherPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(404));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_OfAKnownPoolWithAnotherApplicationId_IsRefused()
        {
            // a Tiny pool's address cannot be derived from an id: the id must be the one the pool is stored with, otherwise
            // the record of one pool could be filled with the state of another application
            var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Tiny };
            var (controller, processor) = CreateController(tiny);

            var result = await controller.Reload(DEXProtocol.Tiny, 552635992, TinyPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(404));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_OfATinyPoolThroughAnApplicationProtocol_IsABadRequest()
        {
            var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Tiny };
            var (controller, processor) = CreateController(tiny);

            var result = await controller.Reload(DEXProtocol.Pact, 1002541853, TinyPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(400));
            Assert.That(processor.Calls, Is.Empty);
        }

        [TestCase(DEXProtocol.Biatec, DEXProtocol.Pact)]
        [TestCase(DEXProtocol.Pact, DEXProtocol.Biatec)]
        // the known scam pool imitates Biatec: reloading it as Biatec would put its balances and label back for a moment
        [TestCase(DEXProtocol.Scam, DEXProtocol.Biatec)]
        public async Task Reload_ThroughAnotherProtocolThanThePools_IsABadRequest(DEXProtocol stored, DEXProtocol requested)
        {
            var (controller, processor) = CreateController(new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = stored });

            var result = await controller.Reload(requested, BiatecAppId, BiatecPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(400));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_WithAProtocolWithoutProcessor_IsABadRequest()
        {
            var (controller, processor) = CreateController(new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Scam });

            var result = await controller.Reload(DEXProtocol.Scam, BiatecAppId, BiatecPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(400));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_WhenTheProcessorRefusesTheAddress_IsABadRequest()
        {
            var (controller, processor) = CreateController(KnownBiatecPool());
            processor.Throw = new InvalidPoolAddressException("refused");

            var result = await controller.Reload(DEXProtocol.Biatec, BiatecAppId, BiatecPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(400));
        }

        // ---------------------------------------------------------------- the stored records

        /// <summary>
        /// A local stand-in for Elasticsearch: the pools search answers with the given pools, delete-by-query calls and every
        /// other request that would delete something are recorded.
        /// </summary>
        private sealed class FakeElastic : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly Task _serve;
            private readonly string _poolsBody;

            public Uri Url { get; }
            public ConcurrentQueue<string> DeletedIds { get; } = new();
            /// <summary>Every request, for the message of a failed assertion.</summary>
            public ConcurrentQueue<string> Requests { get; } = new();
            /// <summary>Every DELETE request: a document id in a path can turn DELETE /pools/_doc/{id} into DELETE /pools/ (id "..").</summary>
            public ConcurrentQueue<string> DeleteRequests { get; } = new();
            /// <summary>Answer the delete-by-query like Elasticsearch without a 'pools' index (404, thrown by the client).</summary>
            public bool IndexIsMissingForDeletes { get; set; }

            public FakeElastic(IEnumerable<PoolModel> pools)
            {
                var hits = pools.Select(p => new Dictionary<string, object>
                {
                    ["_index"] = "pools",
                    ["_id"] = p.PoolAddress,
                    ["_score"] = 1.0,
                    ["_source"] = new Dictionary<string, object> { ["poolAddress"] = p.PoolAddress, ["poolAppId"] = p.PoolAppId, ["protocol"] = p.Protocol.ToString() },
                }).ToList();
                _poolsBody = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["took"] = 1,
                    ["timed_out"] = false,
                    ["_shards"] = new Dictionary<string, object> { ["total"] = 1, ["successful"] = 1, ["skipped"] = 0, ["failed"] = 0 },
                    ["hits"] = new Dictionary<string, object>
                    {
                        ["total"] = new Dictionary<string, object> { ["value"] = hits.Count, ["relation"] = "eq" },
                        ["max_score"] = 1.0,
                        ["hits"] = hits,
                    },
                });
                // a port the OS hands out, bound for real by the HttpListener; another process can steal it in between, so retry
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
                        var path = ctx.Request.Url!.AbsolutePath;
                        Requests.Enqueue(ctx.Request.HttpMethod + " " + ctx.Request.RawUrl);
                        var status = 200;
                        string body;
                        if (ctx.Request.HttpMethod == "DELETE")
                        {
                            // RawUrl: what the client really sent, before any normalisation
                            DeleteRequests.Enqueue(ctx.Request.RawUrl!);
                            body = "{\"acknowledged\":true}";
                        }
                        else if (ctx.Request.HttpMethod == "POST" && ctx.Request.RawUrl!.Split('?')[0] == "/pools/_delete_by_query")
                        {
                            // the client compresses request bodies
                            var gzip = string.Equals(ctx.Request.Headers["Content-Encoding"], "gzip", StringComparison.OrdinalIgnoreCase);
                            using var input = gzip ? new System.IO.Compression.GZipStream(ctx.Request.InputStream, System.IO.Compression.CompressionMode.Decompress) : ctx.Request.InputStream;
                            using var reader = new StreamReader(input, Encoding.UTF8);
                            using var query = JsonDocument.Parse(await reader.ReadToEndAsync());
                            // exactly { "query": { "ids": { "values": [...] } } } - anything else could match other documents
                            var root = query.RootElement.EnumerateObject().ToList();
                            var ids = root.Count == 1 && root[0].Name == "query" ? root[0].Value.EnumerateObject().ToList() : new();
                            if (ids.Count == 1 && ids[0].Name == "ids" && ids[0].Value.EnumerateObject().Select(v => v.Name).SequenceEqual(new[] { "values" }))
                            {
                                // the client writes one id as a string, several as an array
                                var values = ids[0].Value.GetProperty("values");
                                foreach (var id in values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().ToList() : new List<JsonElement> { values }) DeletedIds.Enqueue(id.GetString()!);
                            }
                            else
                            {
                                DeleteRequests.Enqueue("unexpected delete-by-query: " + query.RootElement.GetRawText());
                            }
                            status = IndexIsMissingForDeletes ? 404 : 200;
                            body = IndexIsMissingForDeletes ? IndexNotFoundBody : "{\"took\":1,\"timed_out\":false,\"total\":1,\"deleted\":1,\"batches\":1,\"version_conflicts\":0,\"noops\":0,\"retries\":{\"bulk\":0,\"search\":0},\"throttled_millis\":0,\"requests_per_second\":-1.0,\"throttled_until_millis\":0,\"failures\":[]}";
                        }
                        else if (path == "/pools/_search")
                        {
                            body = _poolsBody;
                        }
                        else if (path.EndsWith("/_search", StringComparison.Ordinal))
                        {
                            // volumes etc.: no data
                            body = "{\"took\":1,\"timed_out\":false,\"_shards\":{\"total\":1,\"successful\":1,\"skipped\":0,\"failed\":0},\"hits\":{\"total\":{\"value\":0,\"relation\":\"eq\"},\"max_score\":null,\"hits\":[]}}";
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
                });
            }

            public ElasticsearchClient CreateClient() => new(new ElasticsearchClientSettings(Url)
                // the settings of Program.cs that decide how an error is reported
                .ThrowExceptions()
                .EnableDebugMode()
                .PrettyJson()
                .RequestTimeout(TimeSpan.FromSeconds(10)));

            public void Dispose()
            {
                _listener.Stop();
                _serve.Wait(TimeSpan.FromSeconds(5));
            }
        }

        private const string IndexNotFoundBody =
            "{\"error\":{\"root_cause\":[{\"type\":\"index_not_found_exception\",\"reason\":\"no such index [pools]\",\"resource.type\":\"index_or_alias\",\"resource.id\":\"pools\",\"index_uuid\":\"_na_\",\"index\":\"pools\"}],\"type\":\"index_not_found_exception\",\"reason\":\"no such index [pools]\",\"resource.type\":\"index_or_alias\",\"resource.id\":\"pools\",\"index_uuid\":\"_na_\",\"index\":\"pools\"},\"status\":404}";

        // the keys found on mainnet, and the two that are path segments of their own: as a document id in a URL, ".."
        // turns "delete this document" into "delete the index"
        private static readonly string[] StoredMadeUpKeys = { "FAKEPOOLWRITE1", "a/b", "../../x", "x?y", "sp ace", "..", ".", "_all", "*" };

        private static List<PoolModel> StoredPools()
        {
            var pools = new List<PoolModel>
            {
                new() { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec },
                new() { PoolAddress = TinyPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Tiny },
                // a valid address that is not the escrow of its application: reported, never deleted - the label of a stored
                // pool is not evidence (a real Tiny pool relabelled Pact by an event looks exactly like this)
                new() { PoolAddress = OtherPoolAddress, PoolAppId = 1002541853, Protocol = DEXProtocol.Pact },
            };
            pools.AddRange(StoredMadeUpKeys.Select(k => new PoolModel { PoolAddress = k, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }));
            return pools;
        }

        private static PoolRepository CreateRepository(ElasticsearchClient client)
        {
            var logger = new LoggerFactory().CreateLogger<PoolRepository>();
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, Options.Create(new AppConfiguration()), null!, null, null);
            return new PoolRepository(client, logger, null!, aggregated, new OptionsWrapper<AppConfiguration>(new AppConfiguration()), null!, null, null);
        }

        /// <summary>The pool cache is static: nothing of these tests may stay behind for the other test classes.</summary>
        [TearDown]
        public void RemoveTestPoolsFromTheStaticCache()
        {
            var cache = (ConcurrentDictionary<string, PoolModel>)typeof(PoolRepository).GetField("_poolsCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var pool in StoredPools()) cache.TryRemove(pool.PoolAddress, out _);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AStart_RemovesStoredRecordsThatCannotBeAPool(bool indexIsMissingForDeletes)
        {
            using var elastic = new FakeElastic(StoredPools()) { IndexIsMissingForDeletes = indexIsMissingForDeletes };
            var repository = CreateRepository(elastic.CreateClient());

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.True);
            Assert.That(repository.GetCachedPool(BiatecPoolAddress), Is.Not.Null, "the real pool must stay");
            Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Not.Null, "a Tiny pool is not an application address and must stay");
            Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Not.Null, "a valid address is never removed on its label alone");
            var expectedRemoved = StoredMadeUpKeys;
            foreach (var key in expectedRemoved)
            {
                Assert.That(repository.GetCachedPool(key), Is.Null, $"'{key}' is still served");
            }
            Assert.That(repository.GetAllPoolAddresses().Intersect(expectedRemoved), Is.Empty);
            // also removed from the store, otherwise the next start loads them again
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(expectedRemoved), "requests: " + string.Join(" | ", elastic.Requests));
            // and by nothing but id queries: no request whose path is built from a stored key
            Assert.That(elastic.DeleteRequests, Is.Empty);
        }
    }
}
