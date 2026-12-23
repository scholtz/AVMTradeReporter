using AVMTradeReporter.Hubs;
using AVMTradeReporter.Model.Data;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Bulk;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.Security;
using Microsoft.AspNetCore.SignalR;
using System.Collections.Concurrent;

namespace AVMTradeReporter.Repository
{
    public class TradeRepository
    {
        private readonly ElasticsearchClient _elasticClient;
        private readonly ILogger<TradeRepository> _logger;
        private readonly IHubContext<BiatecScanHub> _hubContext;
        private readonly PoolRepository _poolRepository;
        private readonly OHLCRepository _ohlcRepository; // new dependency

        // Track pools that had trades for volume updates
        private static ConcurrentBag<string> _poolsWithRecentTrades = new();

        public TradeRepository(
            ElasticsearchClient elasticClient,
            ILogger<TradeRepository> logger,
            IHubContext<BiatecScanHub> hubContext,
            PoolRepository poolRepository,
            OHLCRepository ohlcRepository
            )
        {
            _elasticClient = elasticClient;
            _logger = logger;
            _hubContext = hubContext;
            _poolRepository = poolRepository;
            _ohlcRepository = ohlcRepository;
            CreateTradeIndexTemplateAsync().Wait();
        }

        async Task CreateTradeIndexTemplateAsync()
        {
            var templateRequest = new PutIndexTemplateRequest
            {
                Name = "trades_template",          // Name of the index template
                IndexPatterns = new[] { "trades" },    // Pattern to match indexes
                // Deliberately NOT a data stream (no DataStream property here): trades are written with
                // _id = TxId upsert semantics to dedupe re-processing of the same transaction, and Trade
                // serializes "timestamp", not the "@timestamp" field data streams mandate. Declaring
                // DataStreamVisibility here once made any FRESH cluster (e.g. the testnet stage
                // environment) auto-create "trades" as a data stream on first write, which then rejected
                // every bulk write - first "only write ops with an op_type of create are allowed in data
                // streams", then "data stream timestamp field [@timestamp] is missing". Production never
                // hit this only because its plain "trades" index predates the template.
                Template = new IndexTemplateMapping
                {
                    Mappings = new TypeMapping
                    {
                        Properties = new Properties
                        {
                            { "assetIdIn", new LongNumberProperty () },
                            { "assetIdOut", new LongNumberProperty () },
                            { "assetAmountIn", new LongNumberProperty () },
                            { "assetAmountOut", new LongNumberProperty () },
                            { "valueUSD", new DoubleNumberProperty () },
                            { "priceAssetInUSD", new DoubleNumberProperty () },
                            { "priceAssetOutUSD", new DoubleNumberProperty () },
                            { "feesUSD", new DoubleNumberProperty () },
                            { "feesUSDProvider", new DoubleNumberProperty () },
                            { "feesUSDProtocol", new DoubleNumberProperty () },
                            { "txId", new KeywordProperty() },
                            { "blockId", new LongNumberProperty() },
                            { "txGroup", new KeywordProperty() },
                            { "timestamp", new DateProperty() },
                            { "protocol", new KeywordProperty() },      // Enum as keyword
                            { "trader", new KeywordProperty() },
                            { "poolAddress", new KeywordProperty() },
                            { "poolAppId", new LongNumberProperty() },
                            { "topTxId", new KeywordProperty() },
                            { "txnIndex", new LongNumberProperty() },
                            { "eventIndex", new LongNumberProperty() },
                            { "tradeState", new KeywordProperty() }    // Enum as keyword
                        }
                    }
                }
            };
            if (_elasticClient == null)
            {
                _logger.LogError("Elasticsearch client is not initialized");
                return;
            }
            var response = await _elasticClient.Indices.PutIndexTemplateAsync(templateRequest);

            Console.WriteLine($"Template created: {response.IsValidResponse}");
        }
        /// <summary>
        /// Persists the trades (upsert by tx id) and reports, per document, what happened - see <see cref="StoreResult"/>.
        /// </summary>
        /// <param name="trades">Documents to upsert.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="publish">False when the documents were already announced to the live feed by an earlier attempt.</param>
        public async Task<StoreResult> StoreTradesAsync(Trade[] trades, CancellationToken cancellationToken, bool publish = true)
        {
            if (!trades.Any())
            {
                return StoreResult.AllStored;
            }

            try
            {
                // Only a document's first store is announced: a document re-sent by a later flush (rejected before, or
                // Elasticsearch unreachable) must not reach the live feed twice.
                if (publish)
                {
                    _ = Task.Run(() => PublishTradesToHub(trades, cancellationToken));

                    foreach (var item in trades)
                    {
                        BiatecScanHub.RecentTrades.Enqueue(item);
                        if (BiatecScanHub.RecentTrades.Count > 100)
                        {
                            BiatecScanHub.RecentTrades.TryDequeue(out _);
                        }
                    }
                }

                // Track pools with trades for volume updates
                var uniquePoolAddresses = trades.Select(t => t.PoolAddress).Distinct();
                foreach (var poolAddress in uniquePoolAddresses)
                {
                    _poolsWithRecentTrades.Add(poolAddress);
                }

                _logger.LogInformation("Bulk indexing {tradeCount} trades", trades.Length);

                var bulkRequest = new BulkRequest("trades")
                {
                    Operations = new BulkOperationsCollection(),
                    // searchable before the block counts as indexed (latest-block): no timer guessing the refresh interval
                    Refresh = Elastic.Clients.Elasticsearch.Refresh.WaitFor,
                };

                foreach (var trade in trades)
                {
                    // Upsert by TxId: re-processing the same transaction (e.g. a TxPool-state trade later
                    // confirmed, or a block replayed after restart) overwrites the same doc instead of
                    // duplicating it. Requires "trades" to be a plain index, not a data stream - see the
                    // comment in CreateTradeIndexTemplateAsync.
                    // A mempool preview (TxPool) is create-only: it must never overwrite the confirmed document the block
                    // processor may have stored meanwhile (Elasticsearch then answers 409 = exists already, not a rejection).
                    if (trade.TradeState == TxState.TxPool)
                    {
                        bulkRequest.Operations.Add(new BulkCreateOperation<Trade>(trade) { Id = trade.TxId });
                    }
                    else
                    {
                        bulkRequest.Operations.Add(new BulkIndexOperation<Trade>(trade) { Id = trade.TxId });
                    }
                }
                if (_elasticClient == null)
                {
                    // Update pools from confirmed trades in background
                    _ = Task.Run(async () =>
                    {
                        foreach (var trade in trades)
                        {
                            await _poolRepository.UpdatePoolFromTrade(trade, cancellationToken);
                            await _ohlcRepository.UpdateFromTradeAsync(trade, cancellationToken);
                        }
                    }, cancellationToken);
                    return StoreResult.AllStored; // nothing to persist without Elasticsearch - the trades were processed
                }
                else
                {
                    var bulkResponse = await _elasticClient.BulkAsync(bulkRequest, cancellationToken);

                    if (bulkResponse.IsValidResponse)
                    {
                        var successCount = bulkResponse.Items.Count(item => item.IsValid);
                        var failureCount = bulkResponse.Items.Count(item => !item.IsValid);

                        _logger.LogInformation("Bulk indexing completed: {successCount} successful, {failureCount} failed",
                            successCount, failureCount);

                        if (failureCount > 0)
                        {
                            foreach (var failedItem in bulkResponse.Items.Where(item => !item.IsValid && item.Status != 409))
                            {
                                _logger.LogWarning("Failed to index trade {id}: {error}",
                                    failedItem.Id, failedItem.Error?.Reason ?? "Unknown error");
                            }
                        }

                        var successfulTrades = new List<Trade>();
                        var newlyCreatedTrades = new List<Trade>();
                        var rejectedIds = new List<string>();
                        var bulkResponseItems = bulkResponse.Items.ToList();

                        for (int i = 0; i < trades.Length && i < bulkResponseItems.Count; i++)
                        {
                            if (bulkResponseItems[i].IsValid)
                            {
                                successfulTrades.Add(trades[i]);
                                if (bulkResponseItems[i].Result == "created")
                                {
                                    newlyCreatedTrades.Add(trades[i]);
                                }
                            }
                            else if (bulkResponseItems[i].Status == 409)
                            {
                                // create-only preview of a document that exists already (confirmed, or an earlier preview): settled
                            }
                            else
                            {
                                rejectedIds.Add(trades[i].TxId);
                            }
                        }

                        // Update pools from all confirmed trades in background
                        var poolUpdates = Task.CompletedTask;
                        if (successfulTrades.Count > 0)
                        {
                            poolUpdates = Task.Run(async () =>
                            {
                                foreach (var trade in successfulTrades)
                                {
                                    await _poolRepository.UpdatePoolFromTrade(trade, cancellationToken);
                                }
                            }, cancellationToken);
                        }

                        // Update OHLC only for newly created trades to prevent double counting
                        if (newlyCreatedTrades.Any())
                        {
                            _ = Task.Run(async () =>
                            {
                                // The size of its pool decides whether a trade writes candles, so the trades of a pool that is
                                // just being created wait for it - they alone: a late trade would overwrite a newer close.
                                var ofNewPools = new List<Trade>();
                                var newPools = new HashSet<string>();
                                foreach (var trade in newlyCreatedTrades)
                                {
                                    if (newPools.Contains(trade.PoolAddress) || _poolRepository.GetCachedPool(trade.PoolAddress) == null)
                                    {
                                        newPools.Add(trade.PoolAddress); // its later trades stay behind its first
                                        ofNewPools.Add(trade);
                                    }
                                    else await _ohlcRepository.UpdateFromTradeAsync(trade, cancellationToken);
                                }
                                foreach (var trade in ofNewPools)
                                {
                                    // no longer than needed: the next batch writes this pool's candles as soon as it is cached
                                    while (_poolRepository.GetCachedPool(trade.PoolAddress) == null && !poolUpdates.IsCompleted)
                                    {
                                        await Task.WhenAny(poolUpdates, Task.Delay(20, cancellationToken));
                                        cancellationToken.ThrowIfCancellationRequested();
                                    }
                                    await _ohlcRepository.UpdateFromTradeAsync(trade, cancellationToken);
                                }
                            }, cancellationToken);
                        }

                        // Per document: the caller retries only the rejected ones (upserts by tx id are idempotent).
                        return new StoreResult(true, rejectedIds);
                    }
                    else
                    {
                        _logger.LogError("Bulk indexing failed: {error}", bulkResponse.DebugInformation);
                        return StoreResult.Unreachable;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to bulk index trades");
                return StoreResult.Unreachable;
            }
        }

        private async Task PublishTradesToHub(Trade[] trades, CancellationToken cancellationToken)
        {
            try
            {
                var subscriptions = BiatecScanHub.GetSubscriptions();

                if (!subscriptions.Any())
                {
                    _logger.LogDebug("No active subscriptions, skipping trade publication");
                    return;
                }

                foreach (var trade in trades)
                {
                    var subscribedClientsConnections = new HashSet<string>();

                    // Also send filtered trades to specific users based on their subscriptions
                    foreach (var subscription in subscriptions)
                    {
                        var userId = subscription.Key;
                        var filter = subscription.Value;

                        if (BiatecScanHub.ShouldSendTradeToUser(trade, filter))
                        {
                            subscribedClientsConnections.Add(userId);
                        }
                    }
                    await _hubContext.Clients.Users(subscribedClientsConnections).SendAsync(BiatecScanHub.Subscriptions.TRADE, trade, cancellationToken);
                }

                _logger.LogInformation("Published {tradeCount} trades to SignalR hub", trades.Length);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish trades to SignalR hub");
            }
        }

        /// <summary>
        /// Atomically swaps in a fresh, empty bag and returns the distinct pool addresses that had
        /// trades since the last drain. Combining the read and the clear into one atomic swap (rather
        /// than a separate get-then-clear pair) closes a race where a trade added between those two
        /// calls would be wiped by the clear without ever having been read - silently losing that
        /// pool's fast-path volume refresh until its next trade.
        /// </summary>
        public static IEnumerable<string> DrainPoolsWithRecentTrades()
        {
            var drained = Interlocked.Exchange(ref _poolsWithRecentTrades, new ConcurrentBag<string>());
            return drained.Distinct();
        }
    }
}
