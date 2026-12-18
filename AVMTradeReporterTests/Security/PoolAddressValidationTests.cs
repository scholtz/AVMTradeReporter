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
using AVMTradeReporterTests.Processors;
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
        private const string SecondTinyPoolAddress = "E3CM5G2PMOS2IDKWLQDUSXUKUPJNY4HM4XOS4GJD2STQB7EJJC4HJLIXFE";
        private const ulong TinyValidatorAppId = 1002541853;
        private const ulong UnloadedAppId = 1243421154;
        // any valid address that is not the address of UnloadedAppId
        private static readonly string CopyOfAnUnloadedPoolAddress = Address.ForApplication(999).EncodeAsString();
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
            Assert.That(PoolAddressValidator.ForLog("x\u2028ERROR\u2029forged\u0085"), Is.EqualTo("x?ERROR?forged?"));
            Assert.That(PoolAddressValidator.ForLog(BiatecPoolAddress), Is.EqualTo(BiatecPoolAddress));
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

        [TestCase(DEXProtocol.Biatec)]
        [TestCase(DEXProtocol.Pact)]
        public async Task Reload_NeverCreatesAPool(DEXProtocol protocol)
        {
            // a valid address that IS the application's, but no pool the indexer has registered: an anonymous call must
            // not make the API read and store whatever application it names (a look-alike contract, at no cost)
            var (controller, processor) = CreateController(KnownBiatecPool());

            var result = await controller.Reload(protocol, OtherAppId, OtherPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(404));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task Reload_NeverCreatesATinyPool()
        {
            var (controller, processor) = CreateController(KnownBiatecPool());

            var result = await controller.Reload(DEXProtocol.Tiny, TinyValidatorAppId, TinyPoolAddress);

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

        [Test]
        public async Task Reload_MayCorrectAWrongLabel_TheWayThePeriodicRefreshDoes()
        {
            // a Pact pool registered as Tiny (old pools), and a Tiny pool an event relabelled Pact: its application id is
            // the Tiny validator's, which is no pool
            var pactStoredAsTiny = new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Tiny };
            var tinyStoredAsPact = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Pact };
            var tinyStoredAsBiatec = new PoolModel { PoolAddress = SecondTinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Biatec };
            var (controller, processor) = CreateController(pactStoredAsTiny, tinyStoredAsPact, tinyStoredAsBiatec);

            Assert.That(StatusOf(await controller.Reload(DEXProtocol.Pact, BiatecAppId, BiatecPoolAddress)), Is.EqualTo(200));
            Assert.That(StatusOf(await controller.Reload(DEXProtocol.Tiny, TinyValidatorAppId, TinyPoolAddress)), Is.EqualTo(200));
            Assert.That(StatusOf(await controller.Reload(DEXProtocol.Tiny, TinyValidatorAppId, SecondTinyPoolAddress)), Is.EqualTo(200));
            Assert.That(processor.Calls, Has.Count.EqualTo(3));
        }

        [TestCase(DEXProtocol.Biatec, DEXProtocol.Pact)]
        [TestCase(DEXProtocol.Pact, DEXProtocol.Biatec)]
        // an application pool whose address IS the application's cannot be a Tiny pool
        [TestCase(DEXProtocol.Biatec, DEXProtocol.Tiny)]
        [TestCase(DEXProtocol.Pact, DEXProtocol.Tiny)]
        // the known scam pool imitates Biatec: reloading it as Biatec would put its balances and label back for a moment
        [TestCase(DEXProtocol.Scam, DEXProtocol.Biatec)]
        [TestCase(DEXProtocol.Scam, DEXProtocol.Tiny)]
        public async Task Reload_ThroughAProtocolThatCannotBeThePools_IsABadRequest(DEXProtocol stored, DEXProtocol requested)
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
                        if (ctx.Request.HttpMethod == "DELETE" && path == "/_pit")
                        {
                            // closing the point in time of ElasticIndexReader: no document is deleted
                            body = "{\"succeeded\":true,\"num_freed\":1}";
                        }
                        else if (ctx.Request.HttpMethod == "POST" && path == "/pools/_pit")
                        {
                            body = "{\"id\":\"pit-pools\"}";
                        }
                        else if (ctx.Request.HttpMethod == "DELETE")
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
                        else if (path == "/pools/_search" || path == "/_search")
                        {
                            // one page of the point in time (fewer documents than a page: the read ends) or a plain search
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
                // a valid address that is not the escrow of its application, but algod shows Tiny pool state of the
                // address in that application: a real Tiny pool an event relabelled Pact. Kept - the label is not evidence
                new() { PoolAddress = SecondTinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Pact },
                // a copy of the real Biatec pool above under another VALID address (the reload endpoint took any string)
                new() { PoolAddress = OtherPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec },
                // the same for an application whose own pool is not loaded: nothing ever updates such a record
                new() { PoolAddress = CopyOfAnUnloadedPoolAddress, PoolAppId = UnloadedAppId, Protocol = DEXProtocol.Pact },
            };
            pools.AddRange(StoredMadeUpKeys.Select(k => new PoolModel { PoolAddress = k, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }));
            return pools;
        }

        /// <summary>
        /// An algod that answers the local state of an account in an application: Tiny pool state for the given
        /// (address, application) pairs, 404 for everything else, or a 500 for every request.
        /// </summary>
        private sealed class LocalStateAlgod : HttpMessageHandler
        {
            public HashSet<(string Address, ulong AppId)> TinyPools { get; } = new();
            /// <summary>Applications whose global state is that of a classic Pact pool of ALGO/USDC (GET /v2/applications/{id}).</summary>
            public HashSet<ulong> ApplicationPools { get; } = new();
            /// <summary>Applications with a few pool-like global keys only (a look-alike no processor can load).</summary>
            public HashSet<ulong> PartialApplicationPools { get; } = new();
            /// <summary>
            /// Applications with the full own state of a Biatec pool whose config application (<see cref="BiatecConfigAppId"/>)
            /// lacks the protocol fee: the Biatec processor fails on that secondary read, not on the pool's own state.
            /// </summary>
            public HashSet<ulong> BiatecPoolsWithBrokenConfig { get; } = new();
            public const ulong BiatecConfigAppId = 5_000_200;
            /// <summary>The network algod serves (GET /v2/transactions/params).</summary>
            public string GenesisId { get; set; } = "mainnet-v1.0";
            public bool Fail { get; set; }
            public ConcurrentQueue<string> Paths { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                Paths.Enqueue(path);
                if (Fail) return Respond(HttpStatusCode.InternalServerError, new Dictionary<string, object> { ["message"] = "unavailable" });
                if (path == "/v2/transactions/params")
                {
                    return Respond(HttpStatusCode.OK, new Dictionary<string, object>
                    {
                        ["consensus-version"] = "test",
                        ["fee"] = 0,
                        ["genesis-hash"] = Convert.ToBase64String(new byte[32]),
                        ["genesis-id"] = GenesisId,
                        ["last-round"] = 1,
                        ["min-fee"] = 1000,
                    });
                }
                if (BiatecPoolsWithBrokenConfig.Count > 0 && path == $"/v2/applications/{BiatecConfigAppId}")
                {
                    return Respond(HttpStatusCode.OK, new Dictionary<string, object>
                    {
                        ["id"] = BiatecConfigAppId,
                        ["params"] = new Dictionary<string, object> { ["creator"] = TinyPoolAddress, ["approval-program"] = "CoEBQw==", ["clear-state-program"] = "CoEBQw==", ["global-state"] = Array.Empty<object>() },
                    });
                }
                foreach (var appId in BiatecPoolsWithBrokenConfig)
                {
                    if (path != $"/v2/applications/{appId}") continue;
                    static Dictionary<string, object> Uint(string key, ulong value) => new()
                    {
                        ["key"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(key)),
                        ["value"] = new Dictionary<string, object> { ["type"] = 2, ["uint"] = value, ["bytes"] = "" },
                    };
                    return Respond(HttpStatusCode.OK, new Dictionary<string, object>
                    {
                        ["id"] = appId,
                        ["params"] = new Dictionary<string, object>
                        {
                            ["creator"] = TinyPoolAddress,
                            ["approval-program"] = "CoEBQw==",
                            ["clear-state-program"] = "CoEBQw==",
                            ["global-state"] = new[] { Uint("bc", BiatecConfigAppId) }
                                .Concat(new[] { "scale", "a", "ab", "b", "bb", "lp", "L", "f", "c", "pMin", "pMax" }.Select(k => Uint(k, 1)))
                                .ToArray(),
                        },
                    });
                }
                foreach (var appId in ApplicationPools.Concat(PartialApplicationPools))
                {
                    if (path != $"/v2/applications/{appId}") continue;
                    static Dictionary<string, object> Key(string key) => new()
                    {
                        ["key"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(key)),
                        ["value"] = new Dictionary<string, object> { ["type"] = 2, ["uint"] = 1000, ["bytes"] = "" },
                    };
                    // CONFIG: asset A (ALGO), asset B (USDC), fee - big endian
                    var config = new byte[24];
                    BitConverter.GetBytes(31566704UL).Reverse().ToArray().CopyTo(config, 8);
                    BitConverter.GetBytes(30UL).Reverse().ToArray().CopyTo(config, 16);
                    var configKey = new Dictionary<string, object>
                    {
                        ["key"] = Convert.ToBase64String(Encoding.ASCII.GetBytes("CONFIG")),
                        ["value"] = new Dictionary<string, object> { ["type"] = 1, ["uint"] = 0, ["bytes"] = Convert.ToBase64String(config) },
                    };
                    return Respond(HttpStatusCode.OK, new Dictionary<string, object>
                    {
                        ["id"] = appId,
                        ["params"] = new Dictionary<string, object>
                        {
                            ["creator"] = TinyPoolAddress,
                            ["approval-program"] = "CoEBQw==",
                            ["clear-state-program"] = "CoEBQw==",
                            // the state of a classic Pact pool (PactPoolProcessor), or a few pool-like keys
                            ["global-state"] = PartialApplicationPools.Contains(appId)
                                ? new[] { "A", "B", "ab", "bb", "lp" }.Select(Key).ToArray()
                                : new[] { "A", "B", "L", "LTID", "FEE_BPS" }.Select(Key).Append(configKey).ToArray(),
                        },
                    });
                }
                foreach (var (address, appId) in TinyPools)
                {
                    if (path != $"/v2/accounts/{address}/applications/{appId}") continue;
                    static Dictionary<string, object> Uint(string key, ulong value) => new()
                    {
                        ["key"] = key,
                        ["value"] = new Dictionary<string, object> { ["type"] = 2, ["uint"] = value, ["bytes"] = "" },
                    };
                    return Respond(HttpStatusCode.OK, new Dictionary<string, object>
                    {
                        ["round"] = 1,
                        ["app-local-state"] = new Dictionary<string, object>
                        {
                            ["id"] = appId,
                            ["schema"] = new Dictionary<string, object> { ["num-uint"] = 16, ["num-byte-slice"] = 0 },
                            // a full Tiny v2 pool state (TinyPoolProcessor): ALGO / USDC
                            ["key-value"] = new[]
                            {
                                Uint(TinyPoolProcessor.Base64A, 7), Uint(TinyPoolProcessor.Base64B, 5),
                                Uint(TinyPoolProcessor.Base64AssetAId, 0), Uint(TinyPoolProcessor.Base64AssetBId, 31566704),
                                Uint(TinyPoolProcessor.Base64LTID, 77), Uint(TinyPoolProcessor.Base64FEE_BPS, 30),
                                Uint(TinyPoolProcessor.Base64Tiny_FEE_BPS, 5), Uint(TinyPoolProcessor.AFKey, 0), Uint(TinyPoolProcessor.BFKey, 0),
                            },
                        },
                    });
                }
                return Respond(HttpStatusCode.NotFound, new Dictionary<string, object> { ["message"] = "account application info not found" });
            }

            private static Task<HttpResponseMessage> Respond(HttpStatusCode status, object body) =>
                Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") });
        }

        private static PoolRepository CreateRepository(ElasticsearchClient client, HttpMessageHandler? algod = null, bool withProcessors = true)
        {
            var logger = new LoggerFactory().CreateLogger<PoolRepository>();
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, Options.Create(new AppConfiguration()), null!, null, null);
            IServiceProvider services = null!;
            PoolRepository? repository = null;
            if (algod != null)
            {
                var collection = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                var api = new DefaultApi(new HttpClient(algod) { BaseAddress = new Uri("http://algod.test") });
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IDefaultApi>(collection, api);
                if (withProcessors)
                {
                    // the real processors over the same algod, reading and storing through this repository
                    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(collection, _ => new BiatecPoolProcessor(api, repository!, new LoggerFactory().CreateLogger<BiatecPoolProcessor>(), new MockAssetRepository()));
                    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(collection, _ => new PactPoolProcessor(api, repository!, new LoggerFactory().CreateLogger<PactPoolProcessor>(), new MockAssetRepository()));
                    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(collection, _ => new TinyPoolProcessor(api, repository!, new LoggerFactory().CreateLogger<TinyPoolProcessor>(), new MockAssetRepository()));
                }
                services = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(collection);
            }
            repository = new PoolRepository(client, logger, null!, aggregated, new OptionsWrapper<AppConfiguration>(new AppConfiguration()), services, null, null);
            return repository;
        }

        /// <summary>The pool cache is static: nothing of these tests may stay behind for the other test classes.</summary>
        [TearDown]
        public void RemoveTestPoolsFromTheStaticCache()
        {
            var cache = (ConcurrentDictionary<string, PoolModel>)typeof(PoolRepository).GetField("_poolsCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var pool in StoredPools()) cache.TryRemove(pool.PoolAddress, out _);
            cache.TryRemove(TinyPoolAddress, out _);
            for (ulong i = 0; i < 20; i++) cache.TryRemove(Address.ForApplication(5_000_000 + i).EncodeAsString(), out _);
            for (ulong i = 0; i < 5; i++) cache.TryRemove(Address.ForApplication(5_000_100 + i).EncodeAsString(), out _);
            foreach (var key in cache.Keys.Where(k => k.StartsWith("junk-", StringComparison.Ordinal) || k == "index").ToList()) cache.TryRemove(key, out _);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AStart_RemovesStoredRecordsThatCannotBeAPool(bool indexIsMissingForDeletes)
        {
            using var elastic = new FakeElastic(StoredPools()) { IndexIsMissingForDeletes = indexIsMissingForDeletes };
            // algod knows the mislabelled Tiny pool and nothing at the copies' addresses
            var algod = new LocalStateAlgod();
            algod.TinyPools.Add((SecondTinyPoolAddress, TinyValidatorAppId));
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.PoolLoadSucceeded, Is.True);
            Assert.That(repository.GetCachedPool(BiatecPoolAddress), Is.Not.Null, "the real pool must stay");
            Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Not.Null, "a Tiny pool is not an application address and must stay");
            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Not.Null, "a valid address is never removed on its label alone");
            var expectedRemoved = StoredMadeUpKeys.Append(OtherPoolAddress).Append(CopyOfAnUnloadedPoolAddress).ToArray();
            foreach (var key in expectedRemoved)
            {
                Assert.That(repository.GetCachedPool(key), Is.Null, $"'{key}' is still served");
            }
            Assert.That(repository.GetAllPoolAddresses().Intersect(expectedRemoved), Is.Empty);
            // also removed from the store, otherwise the next start loads them again
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(expectedRemoved), "requests: " + string.Join(" | ", elastic.Requests));
            // and by nothing but id queries: no request whose path is built from a stored key
            Assert.That(elastic.DeleteRequests, Is.Empty);
            // in one batch: the start waits for this, and the number of records is whatever callers wrote
            Assert.That(elastic.Requests.Count(r => r.Contains("_delete_by_query")), Is.EqualTo(1));
        }

        private static PoolModel MislabelledTinyPool() =>
            // a real Tiny pool labelled Pact, and no loaded Tiny pool tells that its application id is a Tiny validator
            new() { PoolAddress = SecondTinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Pact };

        [Test]
        public async Task AStart_KeepsAMislabelledTinyPool_WhenAlgodShowsItsTinyState()
        {
            var algod = new LocalStateAlgod();
            algod.TinyPools.Add((SecondTinyPoolAddress, TinyValidatorAppId));
            using var elastic = new FakeElastic(new[] { MislabelledTinyPool() });
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Not.Null);
            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That(algod.Paths, Has.Member($"/v2/accounts/{SecondTinyPoolAddress}/applications/{TinyValidatorAppId}"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AStart_KeepsARecordAlgodCannotJudge(bool algodRegistered)
        {
            // no evidence, no delete: algod down, or no algod at all
            using var elastic = new FakeElastic(new[] { MislabelledTinyPool() });
            var repository = CreateRepository(elastic.CreateClient(), algodRegistered ? new LocalStateAlgod { Fail = true } : null);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Not.Null);
            Assert.That(elastic.DeletedIds, Is.Empty);
        }

        [Test]
        public async Task AStart_RemovesTheCopy_WhenAlgodShowsTheAddressHasNoStateInTheApplication()
        {
            using var elastic = new FakeElastic(new[] { MislabelledTinyPool() });
            var repository = CreateRepository(elastic.CreateClient(), new LocalStateAlgod());

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { SecondTinyPoolAddress }));
        }

        [Test]
        public async Task AStart_FromRedis_AlsoRemovesInvalidRecordsOnlyElasticsearchHolds()
        {
            // stage / Voi load from Redis; a junk document only in Elasticsearch would otherwise survive every start
            var config = new AppConfiguration();
            config.Redis.Enabled = true;
            var prefix = config.Redis.KeyPrefix;
            var real = new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec };
            var redis = new Mock<StackExchange.Redis.IDatabase>();
            redis.Setup(r => r.Multiplexer).Returns(new Mock<StackExchange.Redis.IConnectionMultiplexer>().Object);
            redis.Setup(r => r.KeyTypeAsync(prefix + "index", It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(StackExchange.Redis.RedisType.Set);
            redis.Setup(r => r.KeyExistsAsync(prefix + "index", It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(true);
            redis.Setup(r => r.SetMembersAsync(prefix + "index", It.IsAny<StackExchange.Redis.CommandFlags>()))
                .ReturnsAsync(new StackExchange.Redis.RedisValue[] { BiatecPoolAddress });
            redis.Setup(r => r.StringGetAsync(It.IsAny<StackExchange.Redis.RedisKey>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .ReturnsAsync((StackExchange.Redis.RedisValue)JsonSerializer.Serialize(real));
            var options = new OptionsWrapper<AppConfiguration>(config);
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, options, null!, null, null);
            using var elastic = new FakeElastic(new[] { real, new PoolModel { PoolAddress = "a/b", PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec } });
            var repository = new PoolRepository(elastic.CreateClient(), new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, options, null!, redis.Object, null);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(BiatecPoolAddress), Is.Not.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { "a/b" }));
        }

        private sealed class HangingAlgod : HttpMessageHandler
        {
            public int Requests;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Requests);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        }

        [Test]
        public async Task AStart_DoesNotWaitForAHangingAlgod_AndKeepsWhatItCouldNotJudge()
        {
            // the start (and the readiness of the pod) waits for the purge: a hanging algod must cost one read timeout, not
            // one per record or the HTTP client's 100 s
            var records = Enumerable.Range(0, 20).Select(i => new PoolModel
            {
                PoolAddress = Address.ForApplication(5_000_000 + (ulong)i).EncodeAsString(), PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Pact,
            }).ToList();
            var algod = new HangingAlgod();
            using var elastic = new FakeElastic(records);
            var repository = CreateRepository(elastic.CreateClient(), algod);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "the reads run in parallel under a timeout");
            Assert.That(algod.Requests, Is.EqualTo(records.Count));
            Assert.That(elastic.DeletedIds, Is.Empty, "no evidence, no delete");
            foreach (var r in records) Assert.That(repository.GetCachedPool(r.PoolAddress), Is.Not.Null);
        }

        [Test]
        public async Task AStart_WithThousandsOfInvalidRecords_CleansTheStoreInAFewRequests()
        {
            var junk = Enumerable.Range(0, 1200).Select(i => new PoolModel { PoolAddress = "junk-" + i, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec }).ToList();
            using var elastic = new FakeElastic(junk);
            var repository = CreateRepository(elastic.CreateClient());

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetAllPoolAddresses().Where(a => a.StartsWith("junk-", StringComparison.Ordinal)), Is.Empty);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(junk.Select(p => p.PoolAddress)));
            Assert.That(elastic.Requests.Count(r => r.Contains("_delete_by_query")), Is.EqualTo(3), "500 ids per request");
        }

        [Test]
        public async Task AStart_NeverDeletesTheRedisPoolIndex_ForARecordNamedLikeIt()
        {
            // Redis holds a record as {prefix}{key} and lists the keys in the set {prefix}index. A record with the key
            // "index" is that set: deleting "its" key would drop the list of every pool.
            var config = new AppConfiguration();
            config.Redis.Enabled = true;
            var prefix = config.Redis.KeyPrefix;
            var real = new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec };
            var stored = new Dictionary<string, PoolModel>
            {
                [BiatecPoolAddress] = real,
                ["index"] = new() { PoolAddress = "index", PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec },
                ["FAKEPOOLWRITE1"] = new() { PoolAddress = "FAKEPOOLWRITE1", PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec },
            };
            var deletedKeys = new List<string>();
            var removedMembers = new List<string>();
            var redis = new Mock<StackExchange.Redis.IDatabase>();
            redis.Setup(r => r.Multiplexer).Returns(new Mock<StackExchange.Redis.IConnectionMultiplexer>().Object);
            redis.Setup(r => r.KeyExistsAsync(prefix + "index", It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(true);
            redis.Setup(r => r.SetMembersAsync(prefix + "index", It.IsAny<StackExchange.Redis.CommandFlags>()))
                .ReturnsAsync(stored.Keys.Select(k => (StackExchange.Redis.RedisValue)k).ToArray());
            redis.Setup(r => r.StringGetAsync(It.IsAny<StackExchange.Redis.RedisKey>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .ReturnsAsync((StackExchange.Redis.RedisKey k, StackExchange.Redis.CommandFlags _) => (StackExchange.Redis.RedisValue)JsonSerializer.Serialize(stored[k.ToString().Substring(prefix.Length)]));
            redis.Setup(r => r.KeyDeleteAsync(It.IsAny<StackExchange.Redis.RedisKey[]>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .Callback((StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.CommandFlags _) => deletedKeys.AddRange(keys.Select(k => k.ToString())))
                .ReturnsAsync(1);
            redis.Setup(r => r.KeyDeleteAsync(It.IsAny<StackExchange.Redis.RedisKey>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .Callback((StackExchange.Redis.RedisKey key, StackExchange.Redis.CommandFlags _) => deletedKeys.Add(key.ToString()))
                .ReturnsAsync(true);
            redis.Setup(r => r.SetRemoveAsync(prefix + "index", It.IsAny<StackExchange.Redis.RedisValue[]>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .Callback((StackExchange.Redis.RedisKey _, StackExchange.Redis.RedisValue[] members, StackExchange.Redis.CommandFlags _) => removedMembers.AddRange(members.Select(m => m.ToString())))
                .ReturnsAsync(2);
            var options = new OptionsWrapper<AppConfiguration>(config);
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, options, null!, null, null);
            var repository = new PoolRepository(null!, new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, options, null!, redis.Object, null);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(BiatecPoolAddress), Is.Not.Null);
            Assert.That(repository.GetCachedPool("index"), Is.Null);
            Assert.That(repository.GetCachedPool("FAKEPOOLWRITE1"), Is.Null);
            Assert.That(deletedKeys, Is.EquivalentTo(new[] { prefix + "FAKEPOOLWRITE1" }), "the index set must survive");
            Assert.That(removedMembers, Is.EquivalentTo(new[] { "index", "FAKEPOOLWRITE1" }));
        }

        [Test]
        public async Task AStart_FromElasticsearch_OnlyAddsToAHealthyRedisIndex()
        {
            // the index may list pools this pod did not load (other pods, a capped load): it is merged into, never replaced
            var config = new AppConfiguration();
            config.Redis.Enabled = true;
            var indexKey = config.Redis.KeyPrefix + "index";
            var redis = new Mock<StackExchange.Redis.IDatabase>();
            redis.Setup(r => r.Multiplexer).Returns(new Mock<StackExchange.Redis.IConnectionMultiplexer>().Object);
            redis.Setup(r => r.KeyTypeAsync(indexKey, It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(StackExchange.Redis.RedisType.Set);
            // a Redis read that failed at start: nothing loaded from Redis, the pools come from Elasticsearch
            redis.Setup(r => r.KeyExistsAsync(indexKey, It.IsAny<StackExchange.Redis.CommandFlags>())).ThrowsAsync(new TimeoutException("redis"));
            var options = new OptionsWrapper<AppConfiguration>(config);
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, options, null!, null, null);
            using var elastic = new FakeElastic(new[] { new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec } });
            var repository = new PoolRepository(elastic.CreateClient(), new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, options, null!, redis.Object, null);

            await repository.InitializeAsync(CancellationToken.None);

            redis.Verify(r => r.KeyRenameAsync(It.IsAny<StackExchange.Redis.RedisKey>(), indexKey, It.IsAny<StackExchange.Redis.When>(), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Never);
            redis.Verify(r => r.SetCombineAndStoreAsync(StackExchange.Redis.SetOperation.Union, indexKey, indexKey,
                It.Is<StackExchange.Redis.RedisKey>(k => k.ToString().StartsWith(indexKey + "-rebuild-")), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Once);
        }

        [Test]
        public async Task AStart_FromElasticsearch_ListsEveryPoolItWrote_EvenWhenSomeWritesFail()
        {
            var config = new AppConfiguration();
            config.Redis.Enabled = true;
            var prefix = config.Redis.KeyPrefix;
            var indexKey = prefix + "index";
            var failing = Address.ForApplication(6_000_001).EncodeAsString();
            var pools = new[]
            {
                new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec },
                new PoolModel { PoolAddress = failing, PoolAppId = 6_000_001, Protocol = DEXProtocol.Biatec },
            };
            var indexed = new List<string>();
            var redis = new Mock<StackExchange.Redis.IDatabase>();
            redis.Setup(r => r.Multiplexer).Returns(new Mock<StackExchange.Redis.IConnectionMultiplexer>().Object);
            redis.Setup(r => r.KeyTypeAsync(indexKey, It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(StackExchange.Redis.RedisType.None);
            redis.Setup(r => r.KeyExistsAsync(indexKey, It.IsAny<StackExchange.Redis.CommandFlags>())).ThrowsAsync(new TimeoutException("redis"));
            redis.Setup(r => r.StringSetAsync(It.Is<StackExchange.Redis.RedisKey>(k => k == prefix + failing), It.IsAny<StackExchange.Redis.RedisValue>(),
                It.IsAny<StackExchange.Redis.Expiration>(), It.IsAny<StackExchange.Redis.ValueCondition>(), It.IsAny<StackExchange.Redis.CommandFlags>())).ThrowsAsync(new TimeoutException("one write"));
            redis.Setup(r => r.SetAddAsync(It.IsAny<StackExchange.Redis.RedisKey>(), It.IsAny<StackExchange.Redis.RedisValue[]>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .Callback((StackExchange.Redis.RedisKey _, StackExchange.Redis.RedisValue[] v, StackExchange.Redis.CommandFlags _) => indexed.AddRange(v.Select(x => x.ToString())))
                .ReturnsAsync(1);
            var options = new OptionsWrapper<AppConfiguration>(config);
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, options, null!, null, null);
            using var elastic = new FakeElastic(pools);
            var repository = new PoolRepository(elastic.CreateClient(), new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, options, null!, redis.Object, null);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(indexed, Has.Member(BiatecPoolAddress), "the pools that were written are listed");
            Assert.That(indexed, Has.No.Member(failing), "an entry without a record would only be skipped at load");
            ((System.Collections.Concurrent.ConcurrentDictionary<string, PoolModel>)typeof(PoolRepository).GetField("_poolsCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).TryRemove(failing, out _);
        }

        [Test]
        public async Task AStart_ReplacesARedisPoolIndexThatIsNoSet_InOneStep()
        {
            // StorePoolAsync wrote the record "index" with SET: the set that lists the pools became a string, and every
            // set command (SMEMBERS at start, SADD on every store) has failed since
            var config = new AppConfiguration();
            config.Redis.Enabled = true;
            var indexKey = config.Redis.KeyPrefix + "index";
            var deletedKeys = new List<string>();
            var redis = new Mock<StackExchange.Redis.IDatabase>();
            redis.Setup(r => r.Multiplexer).Returns(new Mock<StackExchange.Redis.IConnectionMultiplexer>().Object);
            redis.Setup(r => r.KeyTypeAsync(indexKey, It.IsAny<StackExchange.Redis.CommandFlags>())).ReturnsAsync(StackExchange.Redis.RedisType.String);
            redis.Setup(r => r.KeyDeleteAsync(It.IsAny<StackExchange.Redis.RedisKey>(), It.IsAny<StackExchange.Redis.CommandFlags>()))
                .Callback((StackExchange.Redis.RedisKey key, StackExchange.Redis.CommandFlags _) => deletedKeys.Add(key.ToString()))
                .ReturnsAsync(true);
            var options = new OptionsWrapper<AppConfiguration>(config);
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, options, null!, null, null);
            using var elastic = new FakeElastic(new[] { new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec } });
            var repository = new PoolRepository(elastic.CreateClient(), new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, options, null!, redis.Object, null);

            await repository.InitializeAsync(CancellationToken.None);

            // never deleted first: while it is a string, the SADD of other pods fails instead of starting a partial set
            Assert.That(deletedKeys, Does.Not.Contain(indexKey));
            redis.Verify(r => r.SetAddAsync(indexKey, It.IsAny<StackExchange.Redis.RedisValue>(), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Never);
            redis.Verify(r => r.SetAddAsync(indexKey, It.IsAny<StackExchange.Redis.RedisValue[]>(), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Never);
            // built under a temporary key, then renamed over the index
            redis.Verify(r => r.SetAddAsync(It.Is<StackExchange.Redis.RedisKey>(k => k.ToString().StartsWith(indexKey + "-rebuild-")),
                It.Is<StackExchange.Redis.RedisValue[]>(v => v.Contains(BiatecPoolAddress)), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Once);
            redis.Verify(r => r.KeyRenameAsync(It.Is<StackExchange.Redis.RedisKey>(k => k.ToString().StartsWith(indexKey + "-rebuild-")), indexKey,
                It.IsAny<StackExchange.Redis.When>(), It.IsAny<StackExchange.Redis.CommandFlags>()), Times.Once);
        }

        // ---------------------------------------------------------------- the events applied to a stored pool

        /// <summary>A repository without stores and without pool processors.</summary>
        private static PoolRepository CreateRepositoryWithoutStores()
        {
            var appConfig = new OptionsWrapper<AppConfiguration>(new AppConfiguration());
            var aggregated = new AggregatedPoolRepository(null!, new LoggerFactory().CreateLogger<AggregatedPoolRepository>(), null!, appConfig, null!, null, null);
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            return new PoolRepository(null!, new LoggerFactory().CreateLogger<PoolRepository>(), null!, aggregated, appConfig,
                Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services), null, null);
        }

        /// <summary>Written through the old reload endpoint: the state of Pact application N under a real Tiny pool's address.</summary>
        private static PoolModel TinyPoolStoredWithAForeignApplication() => new()
        {
            PoolAddress = SecondTinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Pact,
            AssetIdA = 0, AssetIdB = 31566704, AssetADecimals = 6, AssetBDecimals = 6, A = 9, B = 9, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10),
        };

        private static AVMTradeReporter.Models.Data.Trade ConfirmedTrade(DEXProtocol protocol, string poolAddress, ulong appId) => new()
        {
            TxId = "TX-" + appId,
            PoolAddress = poolAddress,
            PoolAppId = appId,
            Protocol = protocol,
            TradeState = TxState.Confirmed,
            Timestamp = DateTimeOffset.UtcNow,
            A = 1,
            B = 1_000_000_000_000,
        };

        [Test]
        public async Task AnEventOfAForeignApplication_DoesNotTouchThePoolItNames()
        {
            var repository = CreateRepositoryWithoutStores();
            await repository.StorePoolAsync(new PoolModel
            {
                PoolAddress = TinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Tiny,
                AssetIdA = 0, AssetIdB = 31566704, AssetADecimals = 6, AssetBDecimals = 6, A = 500, B = 700, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10),
            }, false, CancellationToken.None);

            // [pay -> the Tiny pool][call of an own application with the Tiny swap argument and chosen reserves]
            await repository.UpdatePoolFromTrade(ConfirmedTrade(DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), CancellationToken.None);
            await repository.UpdatePoolFromLiquidity(new AVMTradeReporter.Models.Data.Liquidity
            {
                TxId = "LIQ", PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny, TxState = TxState.Confirmed,
                Timestamp = DateTimeOffset.UtcNow, A = 1, B = 1_000_000_000_000,
            }, CancellationToken.None);

            var stored = repository.GetCachedPool(TinyPoolAddress)!;
            Assert.That((stored.A, stored.B, stored.PoolAppId, stored.Protocol), Is.EqualTo((500UL, 700UL, TinyValidatorAppId, DEXProtocol.Tiny)));
        }

        [Test]
        public async Task AStoredRecordThatCannotBeThatPool_IsLeftAlone_UntilAStartRemovesIt()
        {
            // No event rewrites such a record in place (an event proves little: for Tiny only the address format), and
            // none may evict it either - a wrong record is still listed, a missing pool is not. The events themselves
            // are still indexed (IsForeignEventForKnownPool is false for a record that is not consistent).
            var repository = CreateRepositoryWithoutStores();
            var record = TinyPoolStoredWithAForeignApplication();
            await repository.StorePoolAsync(record, false, CancellationToken.None);
            var genuine = ConfirmedTrade(DEXProtocol.Tiny, SecondTinyPoolAddress, TinyValidatorAppId);

            await repository.UpdatePoolFromTrade(genuine, CancellationToken.None);

            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.SameAs(record));
            Assert.That((record.PoolAppId, record.A, record.B), Is.EqualTo((OtherAppId, 9UL, 9UL)));
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(record, genuine.Protocol, genuine.PoolAddress, genuine.PoolAppId), Is.False);
        }

        [Test]
        public void AnEventOfAForeignApplicationAtAKnownPool_IsNotIndexedAsAnEventOfThatPool()
        {
            var biatec = new PoolModel { PoolAddress = BiatecPoolAddress, PoolAppId = BiatecAppId, Protocol = DEXProtocol.Biatec };
            var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Tiny };

            // genuine events
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(biatec, DEXProtocol.Biatec, BiatecPoolAddress, BiatecAppId), Is.False);
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(tiny, DEXProtocol.Tiny, TinyPoolAddress, TinyValidatorAppId), Is.False);
            // a pool the indexer does not know yet: nothing to compare with
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(null, DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), Is.False);

            // [pay -> the Biatec pool 3725020876][call of an own application with the TINY swap argument]: the address
            // format is all TransactionProcessor can check for a Tiny event - the known pool settles it
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(biatec, DEXProtocol.Tiny, BiatecPoolAddress, OtherAppId), Is.True);
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(tiny, DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), Is.True);
            Assert.That(PoolAddressValidator.IsForeignEventForKnownPool(tiny, DEXProtocol.Pact, TinyPoolAddress, OtherAppId), Is.True);
        }

        // ---------------------------------------------------------------- the events

        /// <summary>[pay -> receiver][call of <paramref name="appId"/> with the Biatec swap selector], as seen in the transaction pool.</summary>
        private static async Task<List<AVMTradeReporter.Models.Data.Trade>> ProcessBiatecSwapGroup(string depositReceiver, ulong appId)
        {
            var sender = new Address(TinyPoolAddress);
            var deposit = new Algorand.Algod.Model.Transactions.SignedTransaction
            {
                Tx = new Algorand.Algod.Model.Transactions.PaymentTransaction { Sender = sender, Receiver = new Address(depositReceiver), Amount = 1 },
            };
            var call = new Algorand.Algod.Model.Transactions.SignedTransaction
            {
                Tx = new Algorand.Algod.Model.Transactions.ApplicationNoopTransaction
                {
                    Sender = sender,
                    ApplicationId = appId,
                    ApplicationArgs = new List<byte[]> { Convert.FromHexString("2013349e") },
                },
            };
            var trades = new DummyTradeService();
            var processor = new AVMTradeReporter.Services.TransactionProcessor(new LoggerFactory().CreateLogger<AVMTradeReporter.Services.TransactionProcessor>());

            await processor.ProcessTransaction(call, deposit, null, null, new Digest(new byte[32]), "TOPTX", sender, TxState.TxPool, trades, new DummyLiquidityService(), CancellationToken.None);

            return trades.trades;
        }

        [Test]
        public async Task ASwapOfAPool_IsRegistered()
        {
            var trades = await ProcessBiatecSwapGroup(BiatecPoolAddress, BiatecAppId);

            Assert.That(trades, Has.Count.EqualTo(1));
            Assert.That(trades[0].PoolAddress, Is.EqualTo(BiatecPoolAddress));
            Assert.That(trades[0].PoolAppId, Is.EqualTo(BiatecAppId));
        }

        private sealed class StubSwapProcessor : AVMTradeReporter.Processors.SWAP.ISwapProcessor
        {
            public string AppArg { get; set; } = "aa";
            public AVMTradeReporter.Models.Data.Trade? Result { get; set; }

            public AVMTradeReporter.Models.Data.Trade? GetTrade(Algorand.Algod.Model.Transactions.SignedTransaction current, Algorand.Algod.Model.Transactions.SignedTransaction? previous,
                Algorand.Algod.Model.Block? block, Digest? txGroup, string topTxId, Address trader, TxState tradeState) => Result;
        }

        [TestCase(TxState.Confirmed)]
        // the gossip service registers previews through the same processor
        [TestCase(TxState.TxPool)]
        public async Task ATinyEventOfAForeignApplicationAtAKnownPool_IsNotRegistered(TxState state)
        {
            // [pay -> the Biatec pool 3725020876][call of an own application with the TINY swap argument]: a Tiny pool's
            // address cannot be derived from an id, so only the known pool at that address shows the event is not its own
            var known = new Mock<IPoolRepository>();
            known.Setup(r => r.GetCachedPool(BiatecPoolAddress)).Returns(KnownBiatecPool());
            known.Setup(r => r.GetCachedPool(TinyPoolAddress)).Returns(new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Tiny });
            var processor = new AVMTradeReporter.Services.TransactionProcessor(new LoggerFactory().CreateLogger<AVMTradeReporter.Services.TransactionProcessor>(), known.Object);
            var stub = new StubSwapProcessor();
            processor.swapProcessors.Clear();
            processor.swapProcessors["aa"] = stub;
            var call = new Algorand.Algod.Model.Transactions.SignedTransaction
            {
                Tx = new Algorand.Algod.Model.Transactions.ApplicationNoopTransaction { ApplicationArgs = new List<byte[]> { new byte[] { 0xAA } } },
            };
            var trades = new DummyTradeService();
            async Task Process(string poolAddress, ulong appId)
            {
                stub.Result = new AVMTradeReporter.Models.Data.Trade { TxId = "T", TopTxId = "TOP", Protocol = DEXProtocol.Tiny, PoolAddress = poolAddress, PoolAppId = appId };
                await processor.ProcessTransaction(call, null, null, null, null, "TOP", new Address(), state, trades, new DummyLiquidityService(), CancellationToken.None);
            }

            await Process(BiatecPoolAddress, OtherAppId);
            await Process(TinyPoolAddress, OtherAppId);
            Assert.That(trades.trades, Is.Empty);

            // the pool's own event, and an event of a pool that is not known yet
            await Process(TinyPoolAddress, TinyValidatorAppId);
            await Process(SecondTinyPoolAddress, TinyValidatorAppId);
            Assert.That(trades.trades, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task ACallOfAForeignApplicationThatNamesARealPool_IsNotATradeOfThatPool()
        {
            // the deposit goes to the real pool, the "swap" is a call of somebody's own application: before, this was
            // indexed, broadcast and charted as a trade of the real pool (and created / overwrote the pool record)
            var trades = await ProcessBiatecSwapGroup(BiatecPoolAddress, OtherAppId);

            Assert.That(trades, Is.Empty);
        }

        // ---------------------------------------------------------------- Tiny: the Tinyman validator (issue #52)
        //
        // A Tiny pool is a logic signature account holding local state of the Tinyman validator. The Tiny processors are
        // selected by the first application argument and read the reserves from the local delta of whatever application
        // was called, so [pay -> X][call of an OWN application with "swap"], X opted into it with Tiny-shaped local state,
        // registered a "Tiny" pool with made up assets and reserves - fed into its pair's price and TVL.

        [Test]
        public void TheTinymanValidators_ArePerNetwork()
        {
            Assert.That(TinymanValidators.DefaultsFor("mainnet-v1.0"), Is.EquivalentTo(new ulong[] { 1002541853, 552635992, 350338509 }));
            Assert.That(TinymanValidators.DefaultsFor("testnet-v1.0"), Is.EquivalentTo(new ulong[] { 148607000, 62368684, 21580889 }));
            // no Tinyman on Voi, and an unknown network accepts nothing until configured
            Assert.That(TinymanValidators.DefaultsFor("voimain-v1.0"), Is.Empty);
            Assert.That(TinymanValidators.DefaultsFor("somenet-v1.0"), Is.Empty);
            // until configured (tests, tools): the list of AppConfiguration's default network, Algorand mainnet
            Assert.That(TinymanValidators.AppIds, Is.EquivalentTo(TinymanValidators.DefaultsFor(new AppConfiguration().GenesisId)));
        }

        [Test]
        public void TheTinymanValidators_FollowTheConfiguredNetwork()
        {
            try
            {
                TinymanValidators.Configure("voimain-v1.0", null);
                Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, TinyValidatorAppId), Is.Not.Null, "the mainnet validator id on another network is somebody else's application");

                TinymanValidators.Configure("testnet-v1.0", null);
                Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, 148607000), Is.Null);
                Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, TinyValidatorAppId), Is.Not.Null);

                // configured: adds to the defaults, never drops one (a list missing a version would delete its pools)
                TinymanValidators.Configure("mainnet-v1.0", new ulong[] { OtherAppId });
                Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), Is.Null);
                Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, TinyValidatorAppId), Is.Null);
                Assert.That(TinymanValidators.GenesisId, Is.EqualTo("mainnet-v1.0"));

                // another network: only what is configured
                TinymanValidators.Configure("voimain-v1.0", new ulong[] { OtherAppId });
                Assert.That(TinymanValidators.AppIds, Is.EquivalentTo(new[] { OtherAppId }));
            }
            finally
            {
                TinymanValidators.Configure("mainnet-v1.0", null);
            }
        }

        [Test]
        public void ATinyPoolOfAnotherApplication_IsAViolation()
        {
            Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), Is.EqualTo($"application {OtherAppId} is not a Tinyman validator"));
            Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, 0), Is.Not.Null);
            // the mainnet "Tiny" pool of application 1385499515: a Tinyman deployer's application, but not a validator
            Assert.That(PoolAddressValidator.GetViolation(DEXProtocol.Tiny, TinyPoolAddress, 1385499515), Is.Not.Null);
            Assert.That(PoolAddressValidator.GetViolation(new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny }), Is.Not.Null);
            // an event of another application is not applied to a Tiny record stored without an application id
            var withoutId = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 0, Protocol = DEXProtocol.Tiny };
            Assert.That(PoolAddressValidator.GetEventViolation(withoutId, DEXProtocol.Tiny, TinyPoolAddress, OtherAppId), Is.Not.Null);
        }

        [TestCase(TxState.Confirmed)]
        [TestCase(TxState.TxPool)]
        public async Task ATinyEventOfAnApplicationThatIsNotATinymanValidator_IsNotRegistered(TxState state)
        {
            // an address no known pool has: before, nothing but the address format was checked
            var processor = new AVMTradeReporter.Services.TransactionProcessor(new LoggerFactory().CreateLogger<AVMTradeReporter.Services.TransactionProcessor>(), new Mock<IPoolRepository>().Object);
            var stub = new StubSwapProcessor();
            processor.swapProcessors.Clear();
            processor.swapProcessors["aa"] = stub;
            var call = new Algorand.Algod.Model.Transactions.SignedTransaction
            {
                Tx = new Algorand.Algod.Model.Transactions.ApplicationNoopTransaction { ApplicationArgs = new List<byte[]> { new byte[] { 0xAA } } },
            };
            var trades = new DummyTradeService();
            async Task Process(ulong appId)
            {
                stub.Result = new AVMTradeReporter.Models.Data.Trade { TxId = "T", TopTxId = "TOP", Protocol = DEXProtocol.Tiny, PoolAddress = SecondTinyPoolAddress, PoolAppId = appId };
                await processor.ProcessTransaction(call, null, null, null, null, "TOP", new Address(), state, trades, new DummyLiquidityService(), CancellationToken.None);
            }

            await Process(OtherAppId);
            Assert.That(trades.trades, Is.Empty);

            await Process(TinyValidatorAppId);
            Assert.That(trades.trades, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ABlockOfTinySwapsOfAnOwnApplication_RegistersNoTrade()
        {
            // the real swap processor and the real Tiny-shaped local delta, 293 x 128 of them: each was a "Tiny" trade
            var block = AVMTradeReporterTests.Performance.InnerTransactionFanOutPerformanceTests.DexSelectorFanOutBlock(777733854);
            var processor = new AVMTradeReporter.Services.TransactionProcessor(new LoggerFactory().CreateLogger<AVMTradeReporter.Services.TransactionProcessor>());
            var trades = new DummyTradeService();

            var failed = await processor.ProcessBlock(block, trades, new DummyLiquidityService(), CancellationToken.None);

            Assert.That(failed, Is.Empty);
            Assert.That(trades.trades, Is.Empty);
        }

        [Test]
        public async Task TheTinyProcessor_RefusesAnApplicationThatIsNotATinymanValidator_BeforeAnyReadOrWrite()
        {
            var algod = new Mock<IDefaultApi>(MockBehavior.Strict);
            var repository = new Mock<IPoolRepository>(MockBehavior.Strict);
            var processor = CreateProcessor(DEXProtocol.Tiny, algod.Object, repository.Object);

            await Assert.ThatAsync(() => processor.LoadPoolAsync(TinyPoolAddress, OtherAppId), Throws.TypeOf<InvalidPoolAddressException>());

            algod.VerifyNoOtherCalls();
            repository.VerifyNoOtherCalls();
        }

        [Test]
        public async Task Reload_OfATinyPoolOfAnApplicationThatIsNotATinymanValidator_IsABadRequest()
        {
            // even when such a record is known (registered before this check): the endpoint must not refresh it
            var (controller, processor) = CreateController(new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny });

            var result = await controller.Reload(DEXProtocol.Tiny, OtherAppId, TinyPoolAddress);

            Assert.That(StatusOf(result), Is.EqualTo(400));
            Assert.That(processor.Calls, Is.Empty);
        }

        [Test]
        public async Task AStart_RemovesTinyRecordsOfApplicationsThatAreNotTinymanValidators()
        {
            var forged = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            // the same at the escrow of the forger's application - the receiver of the deposit of [pay -> escrow][call "swap"]
            var forgedAtEscrow = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            var real = new PoolModel { PoolAddress = SecondTinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { forged, forgedAtEscrow, real });
            // algod even shows Tiny pool state at the forged address in its application (a copy of the validator program
            // deployed by somebody else - testnet application 771952088): no evidence, the application is not a validator
            var algod = new LocalStateAlgod();
            algod.TinyPools.Add((TinyPoolAddress, OtherAppId));
            // the forger's application exists, and its state is no Biatec / Pact pool's (like the router 1385499515)
            algod.PartialApplicationPools.Add(OtherAppId);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Null);
            Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { TinyPoolAddress, OtherPoolAddress }));
            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Not.Null);
            // the evidence: the forged address holds Tiny state in no validator - its state in the forger's application
            // is never consulted
            Assert.That(algod.Paths, Has.None.EqualTo($"/v2/accounts/{TinyPoolAddress}/applications/{OtherAppId}"));
            Assert.That(algod.Paths, Has.Some.EqualTo($"/v2/accounts/{TinyPoolAddress}/applications/{TinymanValidators.MainnetV2}"));
        }

        [TestCase(DEXProtocol.Tiny)]
        [TestCase(DEXProtocol.Pact)]
        public async Task AStart_ReplacesARecordNamingAnotherApplication_AtAnAddressThatIsATinyPoolOfAValidator(DEXProtocol label)
        {
            // a real Tiny pool of a validator under a record naming another application (a reload copy of issue #50, or a
            // wrong id): no event of the validator is ever applied to it and no processor rewrites its application id -
            // kept, it would stay stale for good. Replaced by the pool registered from chain under its validator
            var wrongId = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = label };
            using var elastic = new FakeElastic(new[] { wrongId });
            var algod = new LocalStateAlgod();
            algod.TinyPools.Add((TinyPoolAddress, TinymanValidators.MainnetV11));
            algod.PartialApplicationPools.Add(TinymanValidators.MainnetV11);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { TinyPoolAddress }));
            var pool = repository.GetCachedPool(TinyPoolAddress);
            Assert.That(pool, Is.Not.Null, "re-registered from chain");
            Assert.That((pool!.PoolAppId, pool.Protocol, pool.AssetIdB), Is.EqualTo((TinymanValidators.MainnetV11, DEXProtocol.Tiny, (ulong?)31566704)));
        }

        [Test]
        public async Task AStart_OnAnotherNetworkThanTheValidatorListIsFor_JudgesNoTinyRecord()
        {
            // a deployment without GenesisId falls back to the mainnet list - on testnet that list says nothing
            var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            var atEscrow = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { tiny, atEscrow });
            var algod = new LocalStateAlgod { GenesisId = "testnet-v1.0" };
            algod.PartialApplicationPools.Add(OtherAppId);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Not.Null, "served as before");
            Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Not.Null, "served as before");
        }

        [Test]
        public async Task AStart_RemovesATinyRecordAtTheEscrowOfADeletedApplication()
        {
            // algod 404 for the application itself: no processor gets a say, nothing lives there any more
            var atEscrow = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { atEscrow });
            var repository = CreateRepository(elastic.CreateClient(), new LocalStateAlgod());

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { OtherPoolAddress }));
        }

        [Test]
        public async Task AStart_KeepsATinyRecordAtItsApplicationsEscrow_WhenOnlyASecondaryReadFails()
        {
            // a real Biatec pool with an old Tiny label whose config application lacks a key: the Biatec processor fails
            // on that read (a plain Exception, not the pool's own state) - no evidence; the Pact one refutes, which alone
            // must not delete it
            const ulong appId = 5_000_104;
            var escrow = Address.ForApplication(appId).EncodeAsString();
            var record = new PoolModel { PoolAddress = escrow, PoolAppId = appId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { record });
            var algod = new LocalStateAlgod();
            algod.BiatecPoolsWithBrokenConfig.Add(appId);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            // the Biatec processor got as far as the config application: the pool's own state was complete
            Assert.That(algod.Paths, Has.Some.EqualTo($"/v2/applications/{LocalStateAlgod.BiatecConfigAppId}"));
            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That(repository.GetCachedPool(escrow), Is.Not.Null, "served as before");
        }

        [Test]
        public async Task AStart_RelabelsAnApplicationPoolWithTheTinyLabel_FromWhatItsProcessorLoads()
        {
            // a real Pact pool at its own escrow that an old event labelled Tiny: the Pact processor loads it, relabels it
            // and stores it - the Tiny processor refuses it, so nothing else would ever refresh it
            var mislabelled = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { mislabelled });
            var algod = new LocalStateAlgod();
            algod.ApplicationPools.Add(OtherAppId);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            var pool = repository.GetCachedPool(OtherPoolAddress);
            Assert.That(pool, Is.Not.Null);
            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That((pool!.Protocol, pool.AssetIdA, pool.AssetIdB), Is.EqualTo((DEXProtocol.Pact, 0UL, 31566704UL)));
            // the new label is stored, not only cached
            Assert.That(elastic.Requests.Where(r => r.Contains(OtherPoolAddress) && !r.Contains("_search") && !r.Contains("_pit")), Is.Not.Empty, "requests: " + string.Join(" | ", elastic.Requests));
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public async Task AStart_KeepsATinyRecordAtItsApplicationsEscrowInTheStores_WhenNoProcessorCanTell(bool algodFails, bool algodHangs)
        {
            // algod down, algod hanging, or no processor at all: no evidence, no delete. An application of its own: a hung
            // load holds the processor's (static) load lock of the application for good
            var appId = 5_000_100 + (ulong)(algodFails ? 1 : 0) + (ulong)(algodHangs ? 2 : 0);
            var escrow = Address.ForApplication(appId).EncodeAsString();
            var record = new PoolModel { PoolAddress = escrow, PoolAppId = appId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { record });
            var answering = new LocalStateAlgod { Fail = algodFails };
            // without processors: the application exists, nothing can tell what it is
            answering.PartialApplicationPools.Add(appId);
            HttpMessageHandler algod = algodHangs ? new HangingAlgod() : answering;
            var repository = CreateRepository(elastic.CreateClient(), algod, withProcessors: algodFails || algodHangs);

            await repository.InitializeAsync(CancellationToken.None);

            // no evidence, no change: kept in the stores and served as before (it may be a real pool with an old label)
            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That(repository.GetCachedPool(escrow), Is.Not.Null);
        }

        [Test]
        public async Task AStart_RemovesATinyRecordAtItsApplicationsEscrow_WithoutTheFullStateOfAnApplicationPool()
        {
            // a forged swap [pay -> escrow(X)][call X "swap"] stored a Tiny record at the escrow of X (mainnet: the router
            // 1385499515); a few pool-like global keys in X are no Biatec / Pact pool a processor can load
            var forgedAtEscrow = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { forgedAtEscrow });
            var algod = new LocalStateAlgod();
            algod.PartialApplicationPools.Add(OtherAppId);
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { OtherPoolAddress }));
        }

        [Test]
        public async Task AStart_KeepsATinyRecordWithoutAnApplicationId_AsBefore()
        {
            var withoutId = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = 0, Protocol = DEXProtocol.Tiny };
            var real = new PoolModel { PoolAddress = SecondTinyPoolAddress, PoolAppId = TinyValidatorAppId, Protocol = DEXProtocol.Tiny };
            using var elastic = new FakeElastic(new[] { withoutId, real });
            var repository = CreateRepository(elastic.CreateClient(), new LocalStateAlgod());

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(elastic.DeletedIds, Is.Empty);
            Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Not.Null);
            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Not.Null);
        }

        [Test]
        public async Task AStart_WithoutAValidatorList_KeepsEveryTinyRecord_AsBefore()
        {
            // Voi, or a GenesisId nobody configured: an empty list proves nothing about what is stored
            try
            {
                TinymanValidators.Configure("voimain-v1.0", null);
                var tiny = new PoolModel { PoolAddress = TinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
                var atEscrow = new PoolModel { PoolAddress = OtherPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Tiny };
                using var elastic = new FakeElastic(new[] { tiny, atEscrow });
                var algod = new LocalStateAlgod();
                algod.PartialApplicationPools.Add(OtherAppId);
                var repository = CreateRepository(elastic.CreateClient(), algod);

                await repository.InitializeAsync(CancellationToken.None);

                Assert.That(elastic.DeletedIds, Is.Empty);
                Assert.That(repository.GetCachedPool(TinyPoolAddress), Is.Not.Null);
                Assert.That(repository.GetCachedPool(OtherPoolAddress), Is.Not.Null);
            }
            finally
            {
                TinymanValidators.Configure("mainnet-v1.0", null);
            }
        }

        [Test]
        public async Task AStart_RemovesARecordOfAnotherLabel_WhoseTinyStateIsInAnApplicationThatIsNotAValidator()
        {
            // a Pact labelled record at a foreign address, and Tiny state at that address in the (non-validator)
            // application: that state proves nothing, the record is no "Tiny pool with the wrong label"
            var record = new PoolModel { PoolAddress = SecondTinyPoolAddress, PoolAppId = OtherAppId, Protocol = DEXProtocol.Pact };
            using var elastic = new FakeElastic(new[] { record });
            var algod = new LocalStateAlgod();
            algod.TinyPools.Add((SecondTinyPoolAddress, OtherAppId));
            var repository = CreateRepository(elastic.CreateClient(), algod);

            await repository.InitializeAsync(CancellationToken.None);

            Assert.That(repository.GetCachedPool(SecondTinyPoolAddress), Is.Null);
            Assert.That(elastic.DeletedIds, Is.EquivalentTo(new[] { SecondTinyPoolAddress }));
            Assert.That(algod.Paths, Has.None.EqualTo($"/v2/accounts/{SecondTinyPoolAddress}/applications/{OtherAppId}"));
        }
    }
}
