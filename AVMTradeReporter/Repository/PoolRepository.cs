using AVMTradeReporter.Hubs;
using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Model.Data;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors.Pool;
using AVMTradeReporter.Services;
using AVMTradeReporter.Services.ScamRating;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Bulk;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.Security;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace AVMTradeReporter.Repository
{
    public class PoolRepository : IPoolRepository
    {
        private readonly ElasticsearchClient _elasticClient;
        private readonly ILogger<PoolRepository> _logger;
        private readonly IHubContext<BiatecScanHub> _hubContext;
        private readonly AggregatedPoolRepository _aggregatedPoolRepository;
        private readonly IDatabase? _redisDatabase;
        private readonly AppConfiguration _appConfig;
        private readonly IServiceProvider _serviceProvider;
        private readonly IAssetRepository? _assetRepository; // optional asset repository to enrich decimals
        private readonly IScamRatingService? _scamRatingService; // optional - scores pools and zeroes balances of scam pools on store
        private readonly ISubscriber? _redisSubscriber; // cached Redis subscriber

        // In-memory cache for pools
        private static readonly ConcurrentDictionary<string, Pool> _poolsCache = new();
        private readonly SemaphoreSlim _initializationSemaphore = new(1, 1);
        /// <summary>Set aside by the purge for <see cref="VerifyApplicationPoolsLabelledTinyAsync"/>.</summary>
        private readonly ConcurrentQueue<(string Key, Pool Pool)> _applicationPoolsLabelledTiny = new();
        /// <summary>Set aside by the purge for <see cref="ReregisterTinyPoolsAsync"/>: (address, its validator).</summary>
        private readonly ConcurrentQueue<(string Key, ulong Validator)> _tinyPoolsToReregister = new();
        private volatile bool _isInitialized = false;
        // Set only when the pool load got an authoritative answer: Elasticsearch (the source of truth) answered - an absent
        // 'pools' index counts, nothing was ever stored - or Redis returned pools. An EMPTY Redis proves nothing (it is only a cache). The loaders swallow their errors and return 0, so
        // "initialised with 0 pools" alone cannot tell a network without pools from a backend that was down at start.
        private volatile bool _backendAnswered = false;
        private DateTimeOffset _lastLoadAttempt = DateTimeOffset.MinValue;
        private static readonly TimeSpan FailedLoadRetryInterval = TimeSpan.FromSeconds(60);

        // Set when the Redis set that lists the pools had to be removed: the loaded pools are written to Redis again
        private bool _redisIndexNeedsRebuild;

        // Keys the loaders read from Redis / Elasticsearch and that PurgeInvalidPoolsAsync has not checked yet
        private readonly ConcurrentQueue<string> _keysLoadedFromStores = new();

        // Per-pool load locks to prevent duplicate concurrent enrichment
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _poolLoadSemaphores = new();

        public PoolRepository(
            ElasticsearchClient elasticClient,
            ILogger<PoolRepository> logger,
            IHubContext<BiatecScanHub> hubContext,
            AggregatedPoolRepository aggregatedPoolRepository,
            IOptions<AppConfiguration> appConfig,
            IServiceProvider serviceProvider,
            IDatabase? redisDatabase = null,
            IAssetRepository? assetRepository = null,
            IScamRatingService? scamRatingService = null
            )
        {
            _elasticClient = elasticClient;
            _logger = logger;
            _hubContext = hubContext;
            _aggregatedPoolRepository = aggregatedPoolRepository;
            _redisDatabase = redisDatabase;
            _appConfig = appConfig.Value;
            _serviceProvider = serviceProvider;
            _assetRepository = assetRepository;
            _scamRatingService = scamRatingService;
            _redisSubscriber = _redisDatabase?.Multiplexer.GetSubscriber();

            CreatePoolIndexTemplateAsync().Wait();
        }

        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            await _initializationSemaphore.WaitAsync(cancellationToken);
            try
            {
                // A load no backend answered (both swallow their errors) is retried - throttled, InitializeAsync is also the
                // lazy entry of every repository call - so a pod that started while Redis/Elasticsearch were down recovers.
                if (_isInitialized && (_backendAnswered || DateTimeOffset.UtcNow - _lastLoadAttempt < FailedLoadRetryInterval))
                    return;
                _lastLoadAttempt = DateTimeOffset.UtcNow;

                _logger.LogInformation("Initializing PoolRepository - loading pools from Redis and Elasticsearch");

                // First try to load from Redis
                var redisLoadCount = await LoadPoolsFromRedis(cancellationToken);
                _logger.LogInformation("Loaded {count} pools from Redis", redisLoadCount);

                // If Redis is empty or disabled, load from Elasticsearch
                var elasticLoadCount = 0;
                if (redisLoadCount == 0)
                {
                    elasticLoadCount = await LoadPoolsFromElasticsearch(cancellationToken);
                    _logger.LogInformation("Loaded {count} pools from Elasticsearch", elasticLoadCount);
                }

                // before anything is derived from the loaded pools (volumes, aggregated pairs, asset prices) and before
                // they are copied to Redis. When Redis supplied the pools, Elasticsearch was not read: its documents are
                // checked too, otherwise a record only Elasticsearch holds would survive every start (and stay searchable)
                await PurgeInvalidPoolsAsync(alsoCheckElasticsearch: redisLoadCount > 0, cancellationToken);

                // the index was no set: the pools came from the key scan (or Elasticsearch), the list is written in one step
                if (_redisIndexNeedsRebuild && elasticLoadCount == 0)
                {
                    await RebuildRedisIndexAsync();
                }

                // Save to Redis for future starts
                if (elasticLoadCount > 0 && _redisDatabase != null && _appConfig.Redis.Enabled)
                {
                    await SaveAllPoolsToRedis(cancellationToken);
                    _logger.LogInformation("Saved {count} pools to Redis", _poolsCache.Count);
                }

                _lastLoadAttempt = DateTimeOffset.UtcNow; // throttle from the END of the attempt: a slow load must not make waiters retry at once
                _isInitialized = true;
                // needs the repository open (the processors read through it), so after the flag - still inside the start
                await VerifyApplicationPoolsLabelledTinyAsync(cancellationToken);
                await ReregisterTinyPoolsAsync(cancellationToken);
                _logger.LogInformation("PoolRepository initialization completed. Total pools in memory: {count}", _poolsCache.Count);

                // Update pool volumes
                await UpdatePoolVolumesAsync(_poolsCache.Keys, cancellationToken);

                // Initialize aggregated pools from currently loaded pools
                try
                {
                    await _aggregatedPoolRepository.InitializeFromExistingPoolsAsync(_poolsCache.Values, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to initialize AggregatedPoolRepository from existing pools");
                }
            }
            finally
            {
                _initializationSemaphore.Release();
            }
        }

        /// <summary>
        /// Removes loaded pool records that cannot be a pool from the cache and from both stores:
        /// <list type="bullet">
        /// <item>a record whose key is not an address at all (<see cref="PoolAddressValidator.IsValidAddress"/>);</item>
        /// <item>a record of an application protocol (Biatec, Pact) under a valid address that is not the application's:
        /// it holds the state of that application under a foreign address - a copy of that application's pool. No event
        /// is ever applied to such a record and no processor refreshes it, so keeping it would keep stale reserves in a
        /// pair for good. If the address is a real pool (a Tiny pool), its next event registers it properly.
        /// Exception: the record is a real Tiny pool carrying the wrong label - algod shows the address holds Tiny pool
        /// state in a Tinyman validator (<see cref="IsTinyPoolAsync"/>); the events and the periodic refresh correct the
        /// label. When the record names another application than that validator, no event or refresh can correct it (the
        /// Tiny processor never rewrites an application id): it is replaced by the pool registered from chain under its
        /// validator (<see cref="ReregisterTinyPoolsAsync"/>). Tiny state in any other application is no evidence (issue #52: anyone can deploy an application, or a
        /// copy of the validator program, that writes such state). Without an answer from algod the record is kept.</item>
        /// <item>a Tiny record of an application that is not a Tinyman validator of this network (issue #52): a "pool"
        /// registered from a [pay][call of an own application with the swap argument] group, with reserves its author
        /// chose. Removed only when algod shows the address holds Tiny pool state in no validator - unless it sits at the
        /// escrow of its application: the deposit receiver of such a forged swap (mainnet: the lending-pool router
        /// 1385499515), but also where a real Pact / Biatec pool lives that an old event labelled Tiny. Those are decided by
        /// the Biatec / Pact processor once the cache is up (<see cref="VerifyApplicationPoolsLabelledTinyAsync"/>).
        /// Nothing is judged by the validator list unless algod serves the network it was configured for
        /// (<see cref="AlgodServesNetworkAsync"/>); without that (Voi: no list, a GenesisId nobody configured, algod down),
        /// and for a Tiny record without an application id, every Tiny record is kept and served as before.</item>
        /// </list>
        /// Such records were written through the reload endpoint when it took the address from the query string
        /// (issue #50): each is a copy of a real pool under a made up key and counts that pool's reserves a second time in
        /// its pair. Only what the loaders just read from the stores is checked (what the processors add later is validated
        /// by them). Runs on every start, so a record a pod of the previous version wrote back during a rollout is gone
        /// after the next one. A store that cannot be reached is logged and never fails the start: the records are out of
        /// this pod's cache either way.
        ///
        /// The stores are cleaned in batches - the number of records is whatever was written through the endpoint, and
        /// the start waits for this. The Elasticsearch delete is a delete-by-query on the document ids, never
        /// DELETE /pools/_doc/{id}: a key is arbitrary text, and the id ".." in a path makes that request DELETE /pools/ -
        /// the whole index.
        /// </summary>
        private async Task PurgeInvalidPoolsAsync(bool alsoCheckElasticsearch, CancellationToken cancellationToken)
        {
            var candidates = new Dictionary<string, Pool>(StringComparer.Ordinal);
            while (_keysLoadedFromStores.TryDequeue(out var key))
            {
                if (_poolsCache.TryGetValue(key, out var pool)) candidates[key] = pool;
            }
            if (alsoCheckElasticsearch)
            {
                foreach (var (key, pool) in await ReadElasticsearchPoolKeysAsync(cancellationToken))
                {
                    candidates.TryAdd(key, pool);
                }
            }

            // Whether the Tinyman validator list may decide anything about a stored record (issue #52): only when algod
            // serves the network the list was configured for - a deployment without GenesisId falls back to the mainnet
            // list, which says nothing about another network's pools. Not confirmed (no list, another network, algod
            // down): every Tiny record is treated exactly as before the list existed.
            var tinyListConfirmed = false;
            // (read only when it changes a verdict: a record of a validator application is judged the same way either way)
            if (TinymanValidators.AppIds.Count > 0 && candidates.Any(c => c.Value.PoolAppId != 0 && !TinymanValidators.IsValidator(c.Value.PoolAppId)
                && c.Key == c.Value.PoolAddress && PoolAddressValidator.IsValidAddress(c.Key) && PoolAddressValidator.GetViolation(c.Value) != null))
            {
                tinyListConfirmed = await AlgodServesNetworkAsync(TinymanValidators.GenesisId, cancellationToken);
            }

            var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
            var suspicious = new List<(string Key, Pool Pool, string Violation)>();
            var applicationPoolsLabelledTiny = new List<(string Key, Pool Pool)>();
            foreach (var (key, pool) in candidates)
            {
                if (!PoolAddressValidator.IsValidAddress(key) || key != pool.PoolAddress)
                {
                    reasons[key] = "its key is not a pool address";
                }
                else if (pool.Protocol == DEXProtocol.Tiny && (!tinyListConfirmed || pool.PoolAppId == 0 || TinymanValidators.IsValidator(pool.PoolAppId)))
                {
                    // a Tiny pool of a validator, or nothing the list can tell about (no confirmed list, no application id):
                    // kept and served as before - a real pool's next event or refresh corrects it
                }
                else if (pool.Protocol == DEXProtocol.Tiny && Algorand.Address.ForApplication(pool.PoolAppId).EncodeAsString() == key)
                {
                    // at the escrow of its own application: a forged swap's deposit receiver, or a real Pact / Biatec pool
                    // with an old Tiny label - only its processor can tell, once the cache is up
                    applicationPoolsLabelledTiny.Add((key, pool));
                }
                else if (PoolAddressValidator.GetViolation(pool) is string violation)
                {
                    // a valid address, and either an application protocol not at the address of the application, or Tiny of
                    // an application that is not a Tinyman validator
                    suspicious.Add((key, pool, violation));
                }
            }

            // The chain decides whether such a record is a real pool with the wrong label - not the labels of other stored
            // pools. The start waits for this, so the reads run in parallel under a per-read and a total budget; a record
            // that was not judged in time is kept (no evidence, no delete) and checked again at the next start.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(PurgeAlgodTotalBudget);
            using var parallel = new SemaphoreSlim(PurgeAlgodParallelism);
            var verdicts = await Task.WhenAll(suspicious.Select(async c =>
            {
                try
                {
                    await parallel.WaitAsync(budget.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (Candidate: c, IsPool: (bool?)null, InApplication: 0UL);
                }
                try
                {
                    var (isPool, inApplication) = await IsTinyPoolAsync(c.Key, c.Pool.PoolAppId, tinyListConfirmed, budget.Token);
                    return (Candidate: c, IsPool: isPool, InApplication: inApplication);
                }
                finally
                {
                    parallel.Release();
                }
            }));
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (c, isPool, inApplication) in verdicts)
            {
                if (isPool == false)
                {
                    reasons[c.Key] = c.Pool.Protocol == DEXProtocol.Tiny
                        ? $"application {c.Pool.PoolAppId} is not a Tinyman validator"
                        : $"it holds the state of application {c.Pool.PoolAppId} under an address that is not that application's";
                }
                else if (isPool == true && inApplication != c.Pool.PoolAppId)
                {
                    // a real Tiny pool of validator X under a record naming another application: no event of X is ever
                    // applied to it (the application ids differ) and the Tiny processor never rewrites the id - the record
                    // is replaced by one registered from chain under X once the cache is up
                    reasons[c.Key] = $"its address is a Tiny pool of validator {inApplication}, not of application {c.Pool.PoolAppId} - re-registered from chain";
                    _tinyPoolsToReregister.Enqueue((c.Key, inApplication));
                }
                else
                {
                    _logger.LogWarning("Stored pool {poolKey} (application {poolAppId}, {protocol}) is kept although {violation}: {why}",
                        c.Key, c.Pool.PoolAppId, c.Pool.Protocol, c.Violation, isPool == true ? "it is a Tiny pool with the wrong label" : "algod could not tell in time whether it is a Tiny pool");
                }
            }

            foreach (var item in applicationPoolsLabelledTiny) _applicationPoolsLabelledTiny.Enqueue(item);
            await RemovePoolRecordsAsync(reasons.Select(r => (r.Key, candidates[r.Key], r.Value)).ToList(), cancellationToken);
        }

        /// <summary>
        /// Removes the records from the cache (only that instance: a pool stored meanwhile under the same key is not
        /// touched), Redis and Elasticsearch, in batches.
        /// </summary>
        private async Task RemovePoolRecordsAsync(IReadOnlyList<(string Key, Pool Pool, string Reason)> records, CancellationToken cancellationToken)
        {
            var removed = new List<string>();
            foreach (var (key, pool, reason) in records)
            {
                _poolsCache.TryRemove(new KeyValuePair<string, Pool>(key, pool));
                removed.Add(key);
                if (removed.Count <= MaxLoggedPurgedPools)
                {
                    _logger.LogWarning("Removed invalid pool record {poolKey} (application {poolAppId}, {protocol}): {reason}",
                        PoolAddressValidator.ForLog(key), pool.PoolAppId, pool.Protocol, reason);
                }
            }
            if (removed.Count == 0) return;
            _logger.LogWarning("Removed {count} invalid pool records from the pool cache", removed.Count);

            foreach (var batch in removed.Chunk(PurgeBatchSize))
            {
                try
                {
                    if (_redisDatabase != null && _appConfig.Redis.Enabled)
                    {
                        // a record is stored as {prefix}{key} and listed in the set {prefix}index: the key "index" is the set
                        // itself, deleting it would drop the list of every pool (the next start would load a fraction)
                        var indexKey = $"{_appConfig.Redis.KeyPrefix}index";
                        var recordKeys = batch.Select(k => $"{_appConfig.Redis.KeyPrefix}{k}").Where(k => k != indexKey).Select(k => (RedisKey)k).ToArray();
                        if (recordKeys.Length > 0) await _redisDatabase.KeyDeleteAsync(recordKeys);
                        await _redisDatabase.SetRemoveAsync(indexKey, batch.Select(k => (RedisValue)k).ToArray());
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to remove {count} invalid pool records from Redis", batch.Length);
                }
                try
                {
                    if (_elasticClient != null)
                    {
                        await _elasticClient.DeleteByQueryAsync<Pool>(d => d
                            .Indices("pools")
                            .Query(q => q.Ids(i => i.Values(new Ids(batch.Select(k => new Id(k)))))), cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ElasticErrors.IsIndexNotFound(ex, "pools"))
                {
                    // no 'pools' index at all: the records came from Redis only
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to remove {count} invalid pool records from Elasticsearch", batch.Length);
                }
            }
        }

        /// <summary>
        /// Decides the Tiny records of non-validator applications that sit at their application's escrow (set aside by
        /// <see cref="PurgeInvalidPoolsAsync"/>, issue #52) with the processors that can tell: the Biatec and the Pact one
        /// load the application's pool from chain. A load that succeeds is a real pool an old event labelled Tiny - the
        /// processor relabels and stores it. The record is removed only on the chain's evidence: the application no longer
        /// exists (algod 404), or both processors throw <see cref="PoolStateMismatchException"/> - the application's own
        /// state lacks a key of their pool (e.g. the mainnet lending-pool router 1385499515, whose own call was stored as a
        /// "Tiny pool" at its escrow). Anything else (algod down, timeout, a failed secondary read such as a Biatec config
        /// application, no processor) proves nothing: the record is kept and served as before, and the next start decides
        /// it - a deliberate trade-off: hiding it could drop a real pool's reserves from its pair, serving it a while longer
        /// costs a record that already was served.
        ///
        /// Runs after the cache is marked initialized - the processors read the cached record through the repository and
        /// would otherwise wait for the very initialization that runs this - but inside it, before volumes and aggregated
        /// pairs are derived and before the start completes; bounded like the purge's algod reads.
        /// </summary>
        private async Task VerifyApplicationPoolsLabelledTinyAsync(CancellationToken cancellationToken)
        {
            var records = new List<(string Key, Pool Pool)>();
            while (_applicationPoolsLabelledTiny.TryDequeue(out var record)) records.Add(record);
            if (records.Count == 0) return;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(PurgeAlgodTotalBudget);
            using var parallel = new SemaphoreSlim(PurgeAlgodParallelism);
            var verdicts = await Task.WhenAll(records.Select(async r =>
            {
                try
                {
                    await parallel.WaitAsync(budget.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (Record: r, IsPool: (bool?)null);
                }
                try
                {
                    // the application itself first: deleted from the chain (404) refutes every protocol at once
                    var exists = await ApplicationExistsAsync(r.Pool.PoolAppId, budget.Token);
                    if (exists == false) return (Record: r, IsPool: (bool?)false);
                    if (exists == null) return (Record: r, IsPool: (bool?)null);
                    var undecided = false;
                    foreach (var protocol in new[] { DEXProtocol.Biatec, DEXProtocol.Pact })
                    {
                        var processor = GetPoolProcessor(protocol);
                        if (processor == null)
                        {
                            undecided = true;
                            continue;
                        }
                        try
                        {
                            if (await processor.LoadPoolAsync(r.Key, r.Pool.PoolAppId).WaitAsync(PurgeAlgodReadTimeout, budget.Token) != null)
                                return (Record: r, IsPool: (bool?)true);
                        }
                        catch (PoolStateMismatchException ex)
                        {
                            // the application's state lacks a key this protocol's pool has
                            _logger.LogDebug("Application {appId} is no {protocol} pool: {error}", r.Pool.PoolAppId, protocol, ex.Message);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                        {
                            // anything else - algod error or timeout, a failed secondary read (box listing, tick box, config
                            // application) - proves nothing
                            _logger.LogDebug("Application {appId} could not be read as a {protocol} pool: {error}", r.Pool.PoolAppId, protocol, ex.Message);
                            undecided = true;
                        }
                    }
                    return (Record: r, IsPool: undecided ? (bool?)null : false);
                }
                finally
                {
                    parallel.Release();
                }
            }));
            cancellationToken.ThrowIfCancellationRequested();

            var removals = new List<(string Key, Pool Pool, string Reason)>();
            foreach (var (r, isPool) in verdicts)
            {
                if (isPool == false)
                {
                    removals.Add((r.Key, r.Pool, $"application {r.Pool.PoolAppId} is not a Tinyman validator, nor (any longer) a Biatec or Pact pool at its escrow"));
                }
                else if (isPool == true)
                {
                    _logger.LogWarning("Stored pool {poolKey} (application {poolAppId}) had an old Tiny label: relabelled from chain", r.Key, r.Pool.PoolAppId);
                }
                else
                {
                    // no evidence, no change: kept and served as before this check existed (it may be a real Pact / Biatec
                    // pool with an old label - hiding it would drop its reserves from its pair until it trades again); the
                    // next start decides it
                    _logger.LogWarning("Stored pool {poolKey} (application {poolAppId}, Tiny) is kept: no processor could tell in time whether it is a pool", r.Key, r.Pool.PoolAppId);
                }
            }
            await RemovePoolRecordsAsync(removals, cancellationToken);
        }

        /// <summary>
        /// Whether algod serves the network <paramref name="genesisId"/>: false on another network, null-safe - no algod or
        /// an algod that does not answer counts as not confirmed (nothing is deleted on the validator list then).
        /// </summary>
        private async Task<bool> AlgodServesNetworkAsync(string genesisId, CancellationToken cancellationToken)
        {
            var algod = _serviceProvider?.GetService<Algorand.Algod.IDefaultApi>();
            if (algod == null || string.IsNullOrEmpty(genesisId)) return false;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(PurgeAlgodReadTimeout);
            try
            {
                var served = (await algod.TransactionParamsAsync(read.Token).WaitAsync(read.Token))?.GenesisId;
                if (served == genesisId) return true;
                _logger.LogWarning("The Tinyman validator list is for {configured} but algod serves {served}: no Tiny record is judged by it (check AppConfiguration.GenesisId)", genesisId, served);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not read the network of algod, no Tiny record is judged by the validator list at this start: {error}", ex.Message);
                return false;
            }
        }

        /// <summary>Whether the application exists: false only on algod's 404, null when algod cannot tell.</summary>
        private async Task<bool?> ApplicationExistsAsync(ulong appId, CancellationToken cancellationToken)
        {
            var algod = _serviceProvider?.GetService<Algorand.Algod.IDefaultApi>();
            if (algod == null) return null;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(PurgeAlgodReadTimeout);
            try
            {
                await algod.GetApplicationByIDAsync(read.Token, appId).WaitAsync(read.Token);
                return true;
            }
            catch (Algorand.ApiException ex) when (ex.StatusCode == 404)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Could not read application {appId}: {error}", appId, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Whether the record at <paramref name="address"/> is a real Tiny pool, whatever its label says. With a confirmed
        /// validator list: the address holds Tiny pool state in a listed validator (its own application when that is one,
        /// otherwise any) - false only when every one answered no. Without one (Voi, another network, algod down): as before
        /// the list existed, Tiny pool state in the record's own application. Null: algod could not tell, the record is kept.
        /// </summary>
        private async Task<(bool? IsPool, ulong InApplication)> IsTinyPoolAsync(string address, ulong appId, bool validatorListConfirmed, CancellationToken cancellationToken)
        {
            IEnumerable<ulong> applications = !validatorListConfirmed || TinymanValidators.IsValidator(appId)
                ? new[] { appId }
                : TinymanValidators.AppIds;
            var undecided = false;
            foreach (var application in applications)
            {
                var holds = await HoldsTinyPoolStateAsync(address, application, cancellationToken);
                if (holds == true) return (true, application);
                if (holds == null) undecided = true;
            }
            return (undecided ? null : false, 0);
        }

        /// <summary>
        /// Registers the Tiny pools whose stored record named another application than their validator (removed by
        /// <see cref="PurgeInvalidPoolsAsync"/>) afresh from chain, under the validator - the Tiny processor never rewrites
        /// a record's application id, so the old record could not have been corrected in place. Best effort, bounded like
        /// the other start-up reads: a pool not loaded now is registered by its next event.
        /// </summary>
        private async Task ReregisterTinyPoolsAsync(CancellationToken cancellationToken)
        {
            var pools = new List<(string Key, ulong Validator)>();
            while (_tinyPoolsToReregister.TryDequeue(out var pool)) pools.Add(pool);
            if (pools.Count == 0) return;
            var processor = GetPoolProcessor(DEXProtocol.Tiny);
            if (processor == null) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(PurgeAlgodTotalBudget);
            using var parallel = new SemaphoreSlim(PurgeAlgodParallelism);
            await Task.WhenAll(pools.Select(async p =>
            {
                try
                {
                    await parallel.WaitAsync(budget.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                try
                {
                    await processor.LoadPoolAsync(p.Key, p.Validator).WaitAsync(PurgeAlgodReadTimeout, budget.Token);
                    _logger.LogWarning("Tiny pool {poolKey} re-registered from chain under its validator {validator}", p.Key, p.Validator);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Tiny pool {poolKey} could not be re-registered under its validator {validator} now, its next event registers it: {error}", p.Key, p.Validator, ex.Message);
                }
                finally
                {
                    parallel.Release();
                }
            }));
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Whether <paramref name="address"/> holds the local state of a Tiny pool in <paramref name="appId"/>: true / false
        /// on an answer from algod (404 = not opted in = false), null when there is no algod or it failed - no evidence,
        /// the caller keeps the record.
        /// </summary>
        private async Task<bool?> HoldsTinyPoolStateAsync(string address, ulong appId, CancellationToken cancellationToken)
        {
            var algod = _serviceProvider?.GetService<Algorand.Algod.IDefaultApi>();
            if (algod == null) return null;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(PurgeAlgodReadTimeout);
            try
            {
                var info = await algod.AccountApplicationInformationAsync(read.Token, address, appId, null);
                var keys = info?.AppLocalState?.KeyValue;
                if (keys == null) return false;
                return keys.Any(kv => kv.Key == Processors.Pool.TinyPoolProcessor.Base64A) && keys.Any(kv => kv.Key == Processors.Pool.TinyPoolProcessor.Base64B);
            }
            catch (Algorand.ApiException ex) when (ex.StatusCode == 404)
            {
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // the caller's budget: not judged
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not read the local state of {address} in application {appId}: {error}", address, appId, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The document id and the fields the purge judges of every pool document in Elasticsearch, without loading the
        /// pools - for a start that took its pools from Redis. Empty when Elasticsearch cannot be read (logged): the
        /// documents are then checked at a later start.
        /// </summary>
        private async Task<List<(string Key, Pool Pool)>> ReadElasticsearchPoolKeysAsync(CancellationToken cancellationToken)
        {
            var result = new List<(string Key, Pool Pool)>();
            if (_elasticClient == null) return result;
            try
            {
                // every document (issue #53): an invalid record beyond the first 10 000 must be judged too
                var hits = await ElasticIndexReader.ReadAllAsync<Pool>(_elasticClient, "pools",
                    s => s.SourceIncludes(new Field[] { "poolAddress", "poolAppId", "protocol" }), cancellationToken,
                    onFallback: ex => _logger.LogWarning(ex, "Elasticsearch could not open a point in time on 'pools': checking at most {window} pool documents", ElasticIndexReader.SingleSearchWindow));
                foreach (var hit in hits)
                {
                    if (hit.Id == null) continue;
                    var pool = hit.Source ?? new Pool();
                    if (string.IsNullOrEmpty(pool.PoolAddress)) pool.PoolAddress = hit.Id;
                    result.Add((hit.Id, pool));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ElasticErrors.IsIndexNotFound(ex, "pools"))
            {
                // no index, no documents
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the pool documents of Elasticsearch to check them");
            }
            return result;
        }

        private static readonly TimeSpan PurgeAlgodTotalBudget = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan PurgeAlgodReadTimeout = TimeSpan.FromSeconds(5);
        private const int PurgeAlgodParallelism = 8;
        private const int PurgeBatchSize = 500;
        private const int MaxLoggedPurgedPools = 50;

        private SemaphoreSlim GetPoolSemaphore(string poolAddress)
        {
            return _poolLoadSemaphores.GetOrAdd(poolAddress, _ => new SemaphoreSlim(1, 1));
        }

        private async Task EnsurePoolAssetDecimalsAsync(Pool pool, CancellationToken cancellationToken)
        {
            if (pool == null) return;
            if (pool.AssetADecimals.HasValue && pool.AssetBDecimals.HasValue) return; // already enriched
            if (_assetRepository == null) return; // asset repository not supplied
            // ensure asset ids present
            if (!pool.AssetIdA.HasValue || !pool.AssetIdB.HasValue) return;
            var sem = GetPoolSemaphore(pool.PoolAddress);
            await sem.WaitAsync(cancellationToken);
            try
            {
                // double check after acquiring lock
                if (pool.AssetADecimals.HasValue && pool.AssetBDecimals.HasValue) return;
                if (_assetRepository != null)
                {
                    var assetA = await _assetRepository.GetAssetAsync(pool.AssetIdA.Value, cancellationToken);
                    var assetB = await _assetRepository.GetAssetAsync(pool.AssetIdB.Value, cancellationToken);
                    if (!pool.AssetADecimals.HasValue && assetA?.Params?.Decimals != null)
                    {
                        pool.AssetADecimals = (ulong?)assetA.Params.Decimals;
                    }
                    if (!pool.AssetBDecimals.HasValue && assetB?.Params?.Decimals != null)
                    {
                        pool.AssetBDecimals = (ulong?)assetB.Params.Decimals;
                    }
                    // update cache with enriched pool
                    _poolsCache[pool.PoolAddress] = pool;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enrich decimals for pool {pool}", pool.PoolAddress);
            }
            finally
            {
                sem.Release();
            }
        }

        private async Task UpdatePoolUsdTvlAsync(Pool pool, CancellationToken cancellationToken)
        {
            if (_assetRepository == null) return;
            if (pool.AssetIdA == null || pool.AssetIdB == null) return;
            try
            {
                var assetA = await _assetRepository.GetAssetAsync(pool.AssetIdA.Value, cancellationToken);
                var assetB = await _assetRepository.GetAssetAsync(pool.AssetIdB.Value, cancellationToken);
                var priceA = assetA?.PriceUSD ?? 0m;
                var priceB = assetB?.PriceUSD ?? 0m;
                var tvlAUsd = priceA > 0 ? pool.RealAmountA * priceA : (decimal?)null;
                var tvlBUsd = priceB > 0 ? pool.RealAmountB * priceB : (decimal?)null;
                if (tvlAUsd != pool.TotalTVLAssetAInUSD || tvlBUsd != pool.TotalTVLAssetBInUSD)
                {
                    pool.TotalTVLAssetAInUSD = tvlAUsd;
                    pool.TotalTVLAssetBInUSD = tvlBUsd;
                    _poolsCache[pool.PoolAddress] = pool; // persist updated values
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed computing USD TVL for pool {pool}", pool.PoolAddress);
            }
        }

        private async Task<int> LoadPoolsFromRedis(CancellationToken cancellationToken)
        {
            if (_redisDatabase == null || !_appConfig.Redis.Enabled)
                return 0;

            try
            {
                var indexKey = $"{_appConfig.Redis.KeyPrefix}index";
                int loadedCount = 0;

                // A record is stored as the string {prefix}{address}; the set {prefix}index lists the addresses. A record
                // with the key "index" (written through the old reload endpoint, issue #50) therefore replaced the set by
                // a string: every command on the set fails from then on. Such a key is no pool list: the records are found
                // by the key scan below, and the set is put in its place in one step after the load
                // (RebuildRedisIndexAsync). The string is NOT deleted first - while it is there, the SADD of other pods
                // fails instead of starting a new set with a few members, which the next start would take for the list.
                var indexType = await _redisDatabase.KeyTypeAsync(indexKey);
                if (indexType != RedisType.None && indexType != RedisType.Set)
                {
                    _logger.LogWarning("The Redis pool index {indexKey} is a {type}, not a set: loading by key scan, the index is rebuilt from the loaded pools", indexKey, indexType);
                    _redisIndexNeedsRebuild = true;
                }

                // Prefer index set if present for efficiency
                if (!_redisIndexNeedsRebuild && await _redisDatabase.KeyExistsAsync(indexKey))
                {
                    var members = await _redisDatabase.SetMembersAsync(indexKey);
                    foreach (var member in members)
                    {
                        var redisKey = $"{_appConfig.Redis.KeyPrefix}{member}";
                        try
                        {
                            var poolJson = await _redisDatabase.StringGetAsync(redisKey);
                            if (poolJson.HasValue)
                            {
                                var pool = JsonSerializer.Deserialize<Pool>((string)poolJson!);
                                if (pool != null)
                                {
                                    var poolId = GeneratePoolId(pool.PoolAddress);
                                    _poolsCache.TryAdd(poolId, pool);
                                    _keysLoadedFromStores.Enqueue(poolId);
                                    loadedCount++;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to deserialize pool from Redis key: {key}", redisKey);
                        }
                    }
                    if (loadedCount > 0) _backendAnswered = true;
                    return loadedCount;
                }

                // Fallback to key scan if index missing
                var pattern = $"{_appConfig.Redis.KeyPrefix}*";
                var server = _redisDatabase.Multiplexer.GetServer(_redisDatabase.Multiplexer.GetEndPoints().First());
                var keys = server.Keys(pattern: pattern);

                foreach (var key in keys)
                {
                    try
                    {
                        var poolJson = await _redisDatabase.StringGetAsync(key);
                        if (poolJson.HasValue)
                        {
                            var pool = JsonSerializer.Deserialize<Pool>((string)poolJson!);
                            if (pool != null)
                            {
                                var poolId = GeneratePoolId(pool.PoolAddress);
                                _poolsCache.TryAdd(poolId, pool);
                                _keysLoadedFromStores.Enqueue(poolId);
                                loadedCount++;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to deserialize pool from Redis key: {key}", key);
                    }
                }

                if (loadedCount > 0) _backendAnswered = true;
                return loadedCount;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load pools from Redis");
                return 0;
            }
        }

        /// <summary>The waits before the second and third read of the pools from Elasticsearch (tests shorten them).</summary>
        internal IReadOnlyList<TimeSpan> PoolLoadRetryDelays { get; set; } = new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };

        private async Task<int> LoadPoolsFromElasticsearch(CancellationToken cancellationToken)
        {
            try
            {
                if (_elasticClient == null)
                {
                    _logger.LogError("Elasticsearch client is not initialized");
                    return 0;
                }
                // every document, not the first 10 000 of one search (issue #53: mainnet had 12 232 pools); an error -
                // a missing index included - is thrown and handled below. The read is several requests: one that fails is
                // read again a bounded number of times right here (the start awaits it), because a failed load would let
                // the pod open its port without pools and retry only lazily, FailedLoadRetryInterval later (HA rule).
                List<Elastic.Clients.Elasticsearch.Core.Search.Hit<Pool>> hits;
                var started = System.Diagnostics.Stopwatch.StartNew();
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        hits = await ElasticIndexReader.ReadAllAsync<Pool>(_elasticClient, "pools", null, cancellationToken,
                            onFallback: ex => _logger.LogWarning(ex, "Elasticsearch has no point-in-time API: loading at most {window} pools with one search", ElasticIndexReader.SingleSearchWindow));
                        break;
                    }
                    catch (Exception ex) when (!ElasticErrors.IsIndexNotFound(ex, "pools") && !cancellationToken.IsCancellationRequested && attempt <= PoolLoadRetryDelays.Count && started.Elapsed < ElasticIndexReader.StartupRetryBudget)
                    {
                        _logger.LogWarning(ex, "Reading the pools from Elasticsearch failed (attempt {attempt}) - trying again", attempt);
                        await Task.Delay(PoolLoadRetryDelays[attempt - 1], cancellationToken);
                    }
                }
                int loadedCount = 0;
                foreach (var hit in hits)
                {
                    // a document whose source lacks the address (as ReadElasticsearchPoolKeysAsync handles it): its id is
                    // the key it is stored under, and the purge judges it like every other record - it must not stop the load
                    var pool = hit.Source;
                    if (pool == null) continue;
                    if (string.IsNullOrEmpty(pool.PoolAddress)) pool.PoolAddress = hit.Id ?? string.Empty;
                    if (string.IsNullOrEmpty(pool.PoolAddress)) continue;
                    var poolId = GeneratePoolId(pool.PoolAddress);
                    _poolsCache.TryAdd(poolId, pool);
                    _keysLoadedFromStores.Enqueue(poolId);
                    loadedCount++;
                }
                // only a load that got through every document counts as answered (a failed one is retried)
                _backendAnswered = true;
                return loadedCount;
            }
            catch (Exception ex) when (ElasticErrors.IsIndexNotFound(ex, "pools"))
            {
                // The client is built with ThrowExceptions() (Program.cs), so a missing 'pools' index does NOT come back as an
                // invalid response above - it is thrown. This is the normal state of a network the DEX has no pool on yet (Voi):
                // the backend answered, there is simply nothing stored. Deliberate trade-off: a wiped / wrong cluster reads the
                // same way and is not retried (pools written later still enter the cache); PoolIndexMissingTests pin the
                // recognition against the real client, including the EnableDebugMode text it relies on.
                _backendAnswered = true;
                _logger.LogWarning("Elasticsearch has no 'pools' index yet - no pool has ever been stored");
                return 0;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load pools from Elasticsearch");
                return 0;
            }
        }

        private async Task SaveAllPoolsToRedis(CancellationToken cancellationToken)
        {
            if (_redisDatabase == null || !_appConfig.Redis.Enabled)
                return;

            try
            {
                // each pool on its own: one failed write must not keep the others out of the index
                var written = new ConcurrentBag<string>();
                var failed = 0;
                var tasks = _poolsCache.Values.Select(async pool =>
                {
                    try
                    {
                        var poolId = GeneratePoolId(pool.PoolAddress);
                        var redisKey = $"{_appConfig.Redis.KeyPrefix}{poolId}";
                        var poolJson = JsonSerializer.Serialize(pool);
                        await _redisDatabase.StringSetAsync(redisKey, poolJson);
                        written.Add(poolId);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref failed);
                    }
                });

                await Task.WhenAll(tasks);
                if (failed > 0) _logger.LogError("Failed to save {failed} of {count} pools to Redis", failed, _poolsCache.Count);
                // only what was written is listed: an index entry without a record would just be skipped at load
                await RebuildRedisIndexAsync(written);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save pools to Redis");
            }
        }

        /// <summary>
        /// Writes the cached pool addresses to the set {prefix}index in one step, built under a temporary key. A healthy
        /// index (a set) is only ever added to (SUNIONSTORE): it may list pools this pod did not load - other pods
        /// registered them, or this pod's load was partial - and dropping them would make the next start load a fraction.
        /// Only an index that is no set (<see cref="_redisIndexNeedsRebuild"/>) is replaced, by RENAME; while it is no
        /// set no other pod can have added to it. A reader never sees a partial index. True when the index was written.
        /// </summary>
        private async Task<bool> RebuildRedisIndexAsync(IEnumerable<string>? members = null)
        {
            var list = (members ?? _poolsCache.Keys).ToList();
            if (_redisDatabase == null || !_appConfig.Redis.Enabled) return false;
            var indexKey = $"{_appConfig.Redis.KeyPrefix}index";
            var tempKey = $"{_appConfig.Redis.KeyPrefix}index-rebuild-{Guid.NewGuid():N}";
            try
            {
                if (list.Count == 0) return false;
                foreach (var batch in list.Chunk(PurgeBatchSize))
                {
                    await _redisDatabase.SetAddAsync(tempKey, batch.Select(k => (RedisValue)k).ToArray());
                }
                if (_redisIndexNeedsRebuild)
                {
                    await _redisDatabase.KeyRenameAsync(tempKey, indexKey);
                    _redisIndexNeedsRebuild = false;
                }
                else
                {
                    await _redisDatabase.SetCombineAndStoreAsync(SetOperation.Union, indexKey, indexKey, tempKey);
                    await _redisDatabase.KeyDeleteAsync(tempKey);
                }
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to rebuild the Redis pool index {indexKey}", indexKey);
                try { await _redisDatabase.KeyDeleteAsync(tempKey); } catch (Exception) { /* best effort */ }
                return false;
            }
        }

        async Task CreatePoolIndexTemplateAsync()
        {
            var templateRequest = new PutIndexTemplateRequest
            {
                Name = "pools_template",
                IndexPatterns = new[] { "pools-*" },
                // Not a data stream: pools are upserted by id (mutable latest-state docs), which data
                // streams reject - same failure mode TradeRepository hit on the fresh stage cluster.
                Template = new IndexTemplateMapping
                {
                    Mappings = new TypeMapping
                    {
                        Properties = new Properties
                        {
                            { "poolAddress", new KeywordProperty() },
                            { "poolAppId", new LongNumberProperty() },
                            { "assetIdA", new LongNumberProperty() },
                            { "assetIdB", new LongNumberProperty() },
                            { "assetIdLP", new LongNumberProperty() },
                            { "assetAmountA", new LongNumberProperty() },
                            { "assetAmountB", new LongNumberProperty() },
                            { "assetAmountLP", new LongNumberProperty() },
                            { "a", new LongNumberProperty() },
                            { "b", new LongNumberProperty() },
                            { "l", new LongNumberProperty() },
                            { "protocol", new KeywordProperty() },
                            { "scamRating", new IntegerNumberProperty() },
                            { "timestamp", new DateProperty() }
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
            Console.WriteLine($"Pool template created: {response.IsValidResponse}");
            await EnsureLiquidityRangesMappingAsync();
        }

        /// <summary>
        /// Maps <see cref="Pool.LiquidityRanges"/> as a non indexed object on the "pools" index (the template above only
        /// matches "pools-*", which the pools are not written to). The ranges are never queried, and without this a dynamic
        /// long / float mapping would reject the whole pool document for a uint64 liquidity above long.MaxValue or a
        /// clamped decimal.MaxValue bound. Only this one field is mapped explicitly - the rest of the index keeps its dynamic
        /// mapping, so existing queries are unaffected.
        ///
        /// Two parts, neither of which creates the index (a network without pools must keep having no "pools" index, see
        /// PoolIndexMissingTests): a template matching exactly "pools" covers an index the first stored pool creates later,
        /// and a mapping update covers the existing index. Both are idempotent.
        /// </summary>
        private async Task EnsureLiquidityRangesMappingAsync()
        {
            if (_elasticClient == null) return;
            var properties = new Properties { { "liquidityRanges", new ObjectProperty { Enabled = false } } };
            try
            {
                await _elasticClient.Indices.PutIndexTemplateAsync(new PutIndexTemplateRequest
                {
                    Name = "pools_liquidity_ranges_template",
                    IndexPatterns = new[] { "pools" },
                    Template = new IndexTemplateMapping { Mappings = new TypeMapping { Properties = properties } }
                });
                await _elasticClient.Indices.PutMappingAsync(new PutMappingRequest("pools") { Properties = properties });
            }
            catch (Exception ex) when (ElasticErrors.IsIndexNotFound(ex, "pools"))
            {
                // no pool stored yet - the template maps the field when the first pool creates the index
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to map pools.liquidityRanges - pool documents of tick based CLAMM pools may be rejected for out of range values");
            }
        }

        public Pool? GetCachedPool(string poolAddress) => _poolsCache.TryGetValue(poolAddress, out var pool) ? pool : null;

        public async Task<Pool?> GetPoolAsync(string poolAddress, CancellationToken cancellationToken)
        {
            await EnsureInitialized(cancellationToken);
            if (_poolsCache.TryGetValue(poolAddress, out var pool))
            {
                await EnsurePoolAssetDecimalsAsync(pool, cancellationToken);
                if (pool.AssetADecimals.HasValue && pool.AssetBDecimals.HasValue)
                {
                    return pool;
                }
                return null; // not yet ready
            }
            return null;
        }
        /// <summary>
        /// Stores the specified pool in memory, Redis, and Elasticsearch, and updates related aggregated data.
        /// </summary>
        /// <remarks>This method performs the following actions: <list type="bullet"> <item>Updates the
        /// in-memory cache with the specified pool.</item> <item>Asynchronously saves the pool to Redis, if Redis is
        /// enabled in the application configuration.</item> <item>Asynchronously indexes the pool in Elasticsearch, if
        /// an Elasticsearch client is configured.</item> <item>Publishes the pool update to a SignalR hub.</item>
        /// <item>Updates the aggregated view for the asset pair associated with the pool, if asset IDs are present and
        /// <paramref name="updateAggregated"/> is <see langword="true"/>.</item> </list> If any of the asynchronous
        /// operations fail, the failure is logged, but the method will still attempt to complete other
        /// operations.</remarks>
        /// <param name="pool">The pool object to store. Must not be null.</param>
        /// <param name="updateAggregated">A value indicating whether to update the aggregated view for the asset pair associated with the pool. Used in tests not to update on pools loading.
        /// Defaults to <see langword="true"/>.</param>
        /// <param name="cancellationToken">A <see cref="CancellationToken"/> to observe while waiting for the operation to complete.</param>
        /// <returns><see langword="true"/> if the pool was successfully stored; otherwise, <see langword="false"/>.</returns>
        public async Task<bool> StorePoolAsync(Pool pool, bool updateAggregated = true, CancellationToken? cancellationToken = null)
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var token = cancellationToken.HasValue ? cancellationToken.Value : cancellationTokenSource.Token;

            await EnsureInitialized(token);

            try
            {
                // Score the pool and enforce the scam policy (balances of a pool rated > 80 are forced
                // to 0) before it reaches any cache, store or subscriber - every write path (trades,
                // liquidity, pool processors, periodic refresh) funnels through here.
                await ApplyScamRatingAsync(pool, token);

                // Update in-memory cache
                _poolsCache[pool.PoolAddress] = pool;

                // Attempt to enrich decimals immediately if possible so that first retrieval waits less
                await EnsurePoolAssetDecimalsAsync(pool, token);

                BiatecScanHub.RecentPoolUpdates.Enqueue(pool);
                if (BiatecScanHub.RecentPoolUpdates.Count > 100)
                {
                    BiatecScanHub.RecentPoolUpdates.TryDequeue(out _);
                }

                // Save to Redis asynchronously
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (_redisDatabase != null && _appConfig.Redis.Enabled)
                        {
                            var redisKey = $"{_appConfig.Redis.KeyPrefix}{pool.PoolAddress}";
                            var indexKey = $"{_appConfig.Redis.KeyPrefix}index"; // set of pool addresses for fast enumeration
                            var poolJson = JsonSerializer.Serialize(pool);
                            await _redisDatabase.StringSetAsync(redisKey, poolJson);
                            await _redisDatabase.SetAddAsync(indexKey, pool.PoolAddress);

                            // Publish pool update to Redis PubSub channel
                            if (_redisSubscriber != null)
                            {
                                await _redisSubscriber.PublishAsync(RedisChannel.Literal(_appConfig.Redis.PoolUpdateChannel), poolJson);
                                _logger.LogDebug("Published pool update to Redis PubSub channel: {channel}", _appConfig.Redis.PoolUpdateChannel);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to save pool to Redis or publish to PubSub: {poolId}", pool.PoolAddress);
                    }
                }, token);

                // Save to Elasticsearch asynchronously
                if (_elasticClient != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await _elasticClient.IndexAsync(pool, idx => idx
                                .Index("pools")
                                .Id(pool.PoolAddress), token);

                            if (!response.IsValidResponse)
                            {
                                _logger.LogError("Failed to store pool in Elasticsearch {poolId}: {error}", pool.PoolAddress, response.DebugInformation);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to store pool in Elasticsearch: {PoolAddress}", pool.PoolAddress);
                        }
                    }, token);
                }

                _logger.LogDebug("Pool updated in memory: {poolId}", pool.PoolAddress);

                // Only publish if decimals are known
                if (pool.AssetADecimals.HasValue && pool.AssetBDecimals.HasValue)
                {
                    await UpdatePoolUsdTvlAsync(pool, token);
                    await PublishPoolUpdateToHub(pool, token);
                }

                // Update aggregated view for this asset pair if asset ids are present
                if (updateAggregated && pool.AssetIdA.HasValue && pool.AssetIdB.HasValue)
                {
                    await UpdateAggregatedPool(pool.AssetIdA.Value, pool.AssetIdB.Value, token);
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to store pool");
                return false;
            }
        }
        public async Task UpdateAggregatedPool(ulong aId, ulong bId, CancellationToken cancellationToken)
        {
            await EnsureInitialized(cancellationToken);
            try
            {
                // Update aggregated pool for this asset pair
                var poolsForPair = _poolsCache.Values.Where(p => p.AssetIdA == aId || p.AssetIdA == bId || p.AssetIdB == bId || p.AssetIdB == aId);
                if (poolsForPair != null)
                {
                    var lowAsset = Math.Min(aId, bId);
                    var highAsset = Math.Max(aId, bId);
                    await _aggregatedPoolRepository.UpdateForPairAsync(lowAsset, highAsset, poolsForPair, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update aggregated pool for assets {assetIdA} and {assetIdB}", aId, bId);
            }
        }

        /// <summary>
        /// Whether a trade / liquidity event may be applied to the pool cached under its address
        /// (<see cref="PoolAddressValidator.GetEventViolation"/>): an "event" of another application that only names this
        /// pool's address must not touch the pool. False = skip the event.
        /// </summary>
        private bool AcceptEventForPool(Pool pool, DEXProtocol eventProtocol, string eventPoolAddress, ulong eventPoolAppId, string? txId)
        {
            var violation = PoolAddressValidator.GetEventViolation(pool, eventProtocol, eventPoolAddress, eventPoolAppId);
            if (violation == null) return true;
            // debug: anyone can produce these at will, one per transaction
            _logger.LogDebug("Skipping pool update from event {txId} for pool {poolAddress}: {violation}", txId, eventPoolAddress, violation);
            return false;
        }

        public async Task UpdatePoolFromTrade(Trade trade, CancellationToken cancellationToken)
        {
            // Only update from confirmed tradeError refreshing pools
            if (trade.TradeState != TxState.Confirmed)
            {
                _logger.LogDebug("Skipping pool update from unconfirmed trade {txId}", trade.TxId);
                return;
            }

            await EnsureInitialized(cancellationToken);

            try
            {
                var poolId = GeneratePoolId(trade.PoolAddress);
                var existingPool = _poolsCache.TryGetValue(poolId, out var pool) ? pool : null;
                if (existingPool != null && !AcceptEventForPool(existingPool, trade.Protocol, trade.PoolAddress, trade.PoolAppId, trade.TxId))
                {
                    return;
                }

                // If pool doesn't exist, create a new one from trade data
                if (existingPool == null)
                {
                    var newPool = await CreatePoolFromTrade(trade);

                    // Check if we need to load full pool data using pool processor
                    if (string.IsNullOrEmpty(newPool.ApprovalProgramHash))
                    {
                        var enrichedPool = await TryEnrichPoolWithProcessor(newPool, cancellationToken);
                        if (enrichedPool != null)
                        {
                            newPool = enrichedPool;
                        }
                    }

                    await StorePoolAsync(newPool, true, cancellationToken);
                    _logger.LogInformation("Created new pool from trade: {poolAddress}_{poolAppId}_{protocol}",
                        trade.PoolAddress, trade.PoolAppId, trade.Protocol);
                    return;
                }

                // Only update if timestamp is equal or larger
                if (trade.Timestamp.HasValue && existingPool.Timestamp.HasValue &&
                    trade.Timestamp.Value < existingPool.Timestamp.Value)
                {
                    _logger.LogDebug("Skipping pool update - trade timestamp {tradeTime} is older than pool timestamp {poolTime}",
                        trade.Timestamp.Value, existingPool.Timestamp.Value);
                    return;
                }

                // a tick pool without liquidity ranges is on the inexact event tracking (stored before the ranges existed, a
                // failed box read, or ranges dropped by a liquidity event whose reload lost) - scam-zeroed pools never keep them
                var tickPoolWithoutRanges = existingPool.AMMType == AMMType.TickBasedCLAMM && existingPool.LiquidityRanges == null
                    && !ScamRatingPolicy.ShouldZeroBalances(existingPool.ScamRating);
                PoolReserveUpdater.ApplyTrade(existingPool, trade);
                existingPool.Timestamp = trade.Timestamp;
                if (!ScamRatingPolicy.IsProtocolLocked(existingPool))
                {
                    // a swap in a scam pool must not re-label it back to the protocol it imitates
                    existingPool.Protocol = trade.Protocol;
                }

                if (trade.AF.HasValue) existingPool.AF = trade.AF.Value;
                if (trade.BF.HasValue) existingPool.BF = trade.BF.Value;


                // Check if we need to enrich the pool with missing data
                if (string.IsNullOrEmpty(existingPool.ApprovalProgramHash))
                {
                    var enrichedPool = await TryEnrichPoolWithProcessor(existingPool, cancellationToken);
                    if (enrichedPool != null)
                    {
                        existingPool = enrichedPool;
                    }
                }

                existingPool.Volume1H += trade.ValueUSD ?? 0;
                existingPool.Volume24H += trade.ValueUSD ?? 0;
                existingPool.Volume7D += trade.ValueUSD ?? 0;

                // read such a pool from chain now (throttled per pool), before anything is published, instead of waiting for
                // the periodic refresh - a pool stored before the tick origin was tracked may even show an inverted price
                var migrated = tickPoolWithoutRanges
                    && existingPool.AssetADecimals.HasValue && existingPool.AssetBDecimals.HasValue
                    && ShouldAttemptTickPoolMigration(existingPool.PoolAddress)
                    ? await ReloadTickBasedPoolAsync(existingPool)
                    : null;
                // the processor may not have stored the reloaded pool (nothing differed from the cache): always store the final state
                await StorePoolAsync(migrated ?? existingPool, true, cancellationToken);

                _logger.LogDebug("Updated pool from trade: {poolAddress}_{poolAppId}_{protocol}",
                    trade.PoolAddress, trade.PoolAppId, trade.Protocol);
            }
            catch (InvalidPoolAddressException ex)
            {
                // an event that names an address which is not its application's: anyone can produce these, no stack trace
                _logger.LogWarning("No pool is created from trade {txId} for {poolAddress}_{poolAppId}: {violation}", trade.TxId, trade.PoolAddress, trade.PoolAppId, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update pool from trade {txId}", trade.TxId);
            }
        }

        public async Task UpdatePoolFromLiquidity(Liquidity liquidity, CancellationToken cancellationToken)
        {
            // Only update from confirmed liquidity updates
            if (liquidity.TxState != TxState.Confirmed)
            {
                _logger.LogDebug("Skipping pool update from unconfirmed liquidity {txId}", liquidity.TxId);
                return;
            }

            await EnsureInitialized(cancellationToken);

            try
            {
                var poolId = GeneratePoolId(liquidity.PoolAddress);
                var existingPool = _poolsCache.TryGetValue(poolId, out var pool) ? pool : null;
                if (existingPool != null && !AcceptEventForPool(existingPool, liquidity.Protocol, liquidity.PoolAddress, liquidity.PoolAppId, liquidity.TxId))
                {
                    return;
                }

                // If pool doesn't exist, create a new one from liquidity data
                if (existingPool == null)
                {
                    var newPool = await CreatePoolFromLiquidity(liquidity);

                    // Check if we need to load full pool data using pool processor
                    if (string.IsNullOrEmpty(newPool.ApprovalProgramHash))
                    {
                        var enrichedPool = await TryEnrichPoolWithProcessor(newPool, cancellationToken);
                        if (enrichedPool != null)
                        {
                            newPool = enrichedPool;
                        }
                    }

                    await StorePoolAsync(newPool, true, cancellationToken);
                    _logger.LogInformation("Created new pool from liquidity: {poolAddress}_{poolAppId}_{protocol}",
                        liquidity.PoolAddress, liquidity.PoolAppId, liquidity.Protocol);
                    return;
                }

                // Only update if timestamp is equal or larger
                if (liquidity.Timestamp.HasValue && existingPool.Timestamp.HasValue &&
                    liquidity.Timestamp.Value < existingPool.Timestamp.Value)
                {
                    _logger.LogDebug("Skipping pool update - liquidity timestamp {liquidityTime} is older than pool timestamp {poolTime}",
                        liquidity.Timestamp.Value, existingPool.Timestamp.Value);
                    // ...unless the ranges were read from the boxes after the event's block: then they already contain it
                    // (e.g. the indexer replaying blocks after a restart)
                    var rangesContainEvent = existingPool.LiquidityRanges != null && existingPool.LiquidityRangesReadAt.HasValue
                        && existingPool.LiquidityRangesReadAt.Value > liquidity.Timestamp.Value;
                    // without ranges there is nothing to invalidate, the reload is just a retry of a failed read: throttled
                    if (existingPool.AMMType == AMMType.TickBasedCLAMM && !rangesContainEvent
                        && existingPool.AssetADecimals.HasValue && existingPool.AssetBDecimals.HasValue
                        && (existingPool.LiquidityRanges != null || ShouldAttemptTickPoolMigration(existingPool.PoolAddress)))
                    {
                        // trades and liquidity events are applied by independent batches, so a later swap can advance the
                        // timestamp first. Its amounts are not applied, but the liquidity change may be missing from the
                        // ranges: invalidate them and reload from the box storage (idempotent - the boxes are the truth)
                        PoolReserveUpdater.InvalidateRanges(existingPool);
                        var reread = await ReloadTickBasedPoolAsync(existingPool);
                        await StorePoolAsync(reread ?? existingPool, true, cancellationToken);
                    }
                    return;
                }

                //existingPool.AssetIdA = liquidity.AssetIdA;
                //existingPool.AssetIdB = liquidity.AssetIdB;
                //existingPool.AssetIdLP = liquidity.AssetIdLP;
                PoolReserveUpdater.ApplyLiquidity(existingPool, liquidity);
                existingPool.Timestamp = liquidity.Timestamp;
                if (!ScamRatingPolicy.IsProtocolLocked(existingPool))
                {
                    existingPool.Protocol = liquidity.Protocol;
                }
                if (liquidity.AF.HasValue) existingPool.AF = liquidity.AF.Value;
                if (liquidity.BF.HasValue) existingPool.BF = liquidity.BF.Value;

                // Check if we need to enrich the pool with missing data
                if (string.IsNullOrEmpty(existingPool.ApprovalProgramHash))
                {
                    var enrichedPool = await TryEnrichPoolWithProcessor(existingPool, cancellationToken);
                    if (enrichedPool != null)
                    {
                        existingPool = enrichedPool;
                    }
                }

                // tick based CLAMM: reload the exact state from the box storage before storing, so subscribers never see the
                // interim incrementally tracked reserves; those are only stored when the reload fails
                // only with resolved decimals: otherwise the processor cannot reuse the cached pool (GetPoolAsync reports
                // it "not ready") and would replace it with a fresh one, losing this pool's state
                var canReload = existingPool.AMMType == AMMType.TickBasedCLAMM && existingPool.AssetADecimals.HasValue && existingPool.AssetBDecimals.HasValue;
                var reloaded = canReload ? await ReloadTickBasedPoolAsync(existingPool) : null;
                // the processor may not have stored the reloaded pool (nothing differed from the cache): always store the final state
                await StorePoolAsync(reloaded ?? existingPool, true, cancellationToken);

                _logger.LogDebug("Updated pool from liquidity: {poolAddress}_{poolAppId}_{protocol}",
                    liquidity.PoolAddress, liquidity.PoolAppId, liquidity.Protocol);
            }
            catch (InvalidPoolAddressException ex)
            {
                _logger.LogWarning("No pool is created from liquidity {txId} for {poolAddress}_{poolAppId}: {violation}", liquidity.TxId, liquidity.PoolAddress, liquidity.PoolAppId, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update pool from liquidity {txId}", liquidity.TxId);
            }
        }
        /// <summary>
        /// Retrieves a filtered list of liquidity pools based on the specified criteria.
        /// </summary>
        /// <remarks>If both <paramref name="assetIdA"/> and <paramref name="assetIdB"/> are provided, the
        /// method filters pools where the pair of assets matches either order (e.g., asset A and asset B, or asset B
        /// and asset A). If no filters are specified, all available pools are returned, up to the specified <paramref
        /// name="size"/>.</remarks>
        /// <param name="assetIdA">The ID of the first asset in the pool. Can be <see langword="null"/> to ignore this filter.</param>
        /// <param name="assetIdB">The ID of the second asset in the pool. Can be <see langword="null"/> to ignore this filter.</param>
        /// <param name="address">The address of the pool. Can be <see langword="null"/> or empty to ignore this filter.</param>
        /// <param name="protocol">The decentralized exchange (DEX) protocol to filter by. Can be <see langword="null"/> to ignore this filter.</param>
        /// <param name="size">The maximum number of pools to return. Must be a positive integer. Defaults to 100.</param>
        /// <param name="orderBy">Optional server-side ordering. When not specified the list is sorted by timestamp descending.</param>
        /// <param name="direction">Sort direction applied when <paramref name="orderBy"/> is specified. Defaults to descending.</param>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns>A list of <see cref="Pool"/> objects that match the specified criteria. The list is sorted by timestamp in
        /// descending order unless <paramref name="orderBy"/> is specified.</returns>
        public async Task<List<Pool>> GetPoolsAsync(ulong? assetIdA, ulong? assetIdB, string? address, DEXProtocol? protocol = null, int size = 100, PoolOrderBy? orderBy = null, SortDirection direction = SortDirection.Desc, CancellationToken cancellationToken = default)
        {
            await EnsureInitialized(cancellationToken);

            var filteredPools = _poolsCache.Values.AsEnumerable();

            if (assetIdA.HasValue && assetIdB.HasValue)
            {
                filteredPools = filteredPools.Where(p => (p.AssetIdA == assetIdA.Value && p.AssetIdB == assetIdB.Value) || (p.AssetIdB == assetIdA.Value && p.AssetIdA == assetIdB.Value));
            }
            else if (assetIdA.HasValue)
            {
                filteredPools = filteredPools.Where(p => p.AssetIdA == assetIdA.Value || p.AssetIdB == assetIdA.Value);
            }
            else if (assetIdB.HasValue)
            {
                filteredPools = filteredPools.Where(p => p.AssetIdA == assetIdB.Value || p.AssetIdB == assetIdB.Value);
            }
            if (!string.IsNullOrEmpty(address))
            {
                filteredPools = filteredPools.Where(p => p.PoolAddress == address);
            }

            // Filter by protocol if specified
            if (protocol.HasValue)
            {
                filteredPools = filteredPools.Where(p => p.Protocol == protocol.Value);
            }

            // Sort (by timestamp descending when no explicit ordering is requested) and limit size
            Func<Pool, decimal> sortKey = orderBy switch
            {
                PoolOrderBy.TVL => p => (p.TotalTVLAssetAInUSD ?? 0) + (p.TotalTVLAssetBInUSD ?? 0),
                PoolOrderBy.Volume1H => p => p.Volume1H ?? 0,
                PoolOrderBy.Volume24H => p => p.Volume24H ?? 0,
                PoolOrderBy.Volume7D => p => p.Volume7D ?? 0,
                _ => p => (p.Timestamp ?? DateTimeOffset.MinValue).UtcTicks,
            };
            var ordered = orderBy.HasValue && direction == SortDirection.Asc
                ? filteredPools.OrderBy(sortKey)
                : filteredPools.OrderByDescending(sortKey);
            // Deterministic tie-break so that pagination is stable.
            filteredPools = ordered.ThenBy(p => p.PoolAddress).Take(size);

            var result = new List<Pool>();
            foreach (var p in filteredPools)
            {
                await EnsurePoolAssetDecimalsAsync(p, cancellationToken);
                // Biatec pools store their amounts in the contract's 1e9 base scale, so the
                // served real/virtual amounts do not depend on asset decimals — never drop
                // them just because decimals enrichment failed (cold cache, algod hiccup).
                // Other protocols store native units; without decimals their amounts would
                // be wrong by 10^decimals, so those stay excluded until enrichment succeeds.
                if (p.Protocol == DEXProtocol.Biatec || (p.AssetADecimals.HasValue && p.AssetBDecimals.HasValue))
                {
                    result.Add(p);
                }
            }
            return result;
        }

        public async Task<int> GetPoolCountAsync(CancellationToken cancellationToken = default)
        {
            await EnsureInitialized(cancellationToken);
            return _poolsCache.Count;
        }

        public bool PoolLoadSucceeded => _isInitialized && _backendAnswered;

        public IEnumerable<string> GetAllPoolAddresses()
        {
            return _poolsCache.Keys.ToList();
        }

        private async Task EnsureInitialized(CancellationToken cancellationToken)
        {
            if (!_isInitialized)
            {
                await InitializeAsync(cancellationToken);
            }
        }

        private string GeneratePoolId(string poolAddress)
        {
            return poolAddress;
        }

        private async Task<Pool> CreatePoolFromTrade(Trade trade)
        {
            var processor = GetPoolProcessor(trade.Protocol);
            if (processor != null)
            {
                var pool = await processor.LoadPoolAsync(trade.PoolAddress, trade.PoolAppId);
                if (pool != null)
                {
                    _poolsCache[pool.PoolAddress] = pool; // Update cache
                    var cancellationTokenSource = new CancellationTokenSource();
                    await UpdatePoolFromTrade(trade, cancellationTokenSource.Token);
                    return _poolsCache[pool.PoolAddress];
                }
            }
            return new Pool
            {
                PoolAddress = trade.PoolAddress,
                PoolAppId = trade.PoolAppId,
                A = trade.A,
                B = trade.B,
                L = trade.L,
                Protocol = trade.Protocol,
                Timestamp = trade.Timestamp
            };
        }

        private async Task<Pool> CreatePoolFromLiquidity(Liquidity liquidity)
        {
            var processor = GetPoolProcessor(liquidity.Protocol);
            if (processor != null)
            {
                var pool = await processor.LoadPoolAsync(liquidity.PoolAddress, liquidity.PoolAppId);
                if (pool != null)
                {
                    _poolsCache[pool.PoolAddress] = pool; // Update cache
                    var cancellationTokenSource = new CancellationTokenSource();
                    await UpdatePoolFromLiquidity(liquidity, cancellationTokenSource.Token);
                    return _poolsCache[pool.PoolAddress];
                }
                throw new Exception($"Processor did not process {liquidity?.PoolAddress}");
            }
            throw new Exception("Processor not found");
        }

        private async Task PublishPoolUpdateToHub(Pool pool, CancellationToken cancellationToken)
        {
            try
            {
                if (_hubContext == null)
                {
                    _logger.LogWarning("SignalR hub context is not initialized, cannot publish pool update");
                    return;
                }
                var subscriptions = BiatecScanHub.GetSubscriptions();

                if (!subscriptions.Any())
                {
                    _logger.LogDebug("No active subscriptions, skipping trade publication");
                    return;
                }
                var subscribedClientsConnections = new HashSet<string>();

                // Also send filtered trades to specific users based on their subscriptions
                foreach (var subscription in subscriptions)
                {
                    var userId = subscription.Key;
                    var filter = subscription.Value;

                    if (BiatecScanHub.ShouldSendPoolToUser(pool, filter))
                    {
                        subscribedClientsConnections.Add(userId);
                    }
                }
                await _hubContext.Clients.Users(subscribedClientsConnections).SendAsync(BiatecScanHub.Subscriptions.POOL, pool, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish pool update to SignalR hub");
            }
        }

        private async Task ApplyScamRatingAsync(Pool pool, CancellationToken cancellationToken)
        {
            try
            {
                if (_scamRatingService != null)
                {
                    await _scamRatingService.ApplyAsync(pool, cancellationToken);
                }
                else
                {
                    ScamRatingPolicy.Enforce(pool);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply scam rating to pool {poolAddress}_{poolAppId}", pool.PoolAddress, pool.PoolAppId);
                ScamRatingPolicy.Enforce(pool);
            }
        }

        private static readonly ConcurrentDictionary<string, DateTimeOffset> _tickPoolMigrationAttempts = new();
        private static readonly TimeSpan TickPoolMigrationRetryInterval = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The reload of a tick pool without liquidity ranges on a swap runs at most once per
        /// <see cref="TickPoolMigrationRetryInterval"/> per pool, so a pool whose chain read keeps failing never puts
        /// algod reads on every swap.
        /// </summary>
        private static bool ShouldAttemptTickPoolMigration(string poolAddress)
        {
            var now = DateTimeOffset.UtcNow;
            var last = _tickPoolMigrationAttempts.GetOrAdd(poolAddress, DateTimeOffset.MinValue);
            if (now - last < TickPoolMigrationRetryInterval) return false;
            return _tickPoolMigrationAttempts.TryUpdate(poolAddress, now, last);
        }

        /// <summary>
        /// A liquidity add / remove changed the per-tick liquidity of a tick based CLAMM pool (and dropped its stale
        /// liquidity ranges, see <see cref="PoolReserveUpdater.ApplyLiquidity"/>): reload the ranges and the exact reserves
        /// from the pool box storage. Returns the reloaded pool when the ranges were loaded, null when the reload failed;
        /// the caller stores the result either way.
        ///
        /// The boxes and the global state are read at the chain tip, so the reloaded pool (ranges, price and reserves) is the
        /// on-chain state as of the read, and the processor stamps it with the time the read started minus a safety margin
        /// (<see cref="PactPoolProcessor.ReadTimestampSafetyMargin"/>). The timestamp guards of
        /// <see cref="UpdatePoolFromTrade"/> / <see cref="UpdatePoolFromLiquidity"/> then skip the events of older blocks,
        /// which that state already contains, so while the indexer catches up no historical swap is applied to the newer
        /// ranges. Events of blocks near the read are applied rather than skipped: re-applying one is harmless (a liquidity
        /// event reloads again, a swap reprices from its own post-swap price and the next swap corrects it), whereas skipping
        /// a liquidity event the read did not include would leave stale ranges.
        /// </summary>
        private async Task<Pool?> ReloadTickBasedPoolAsync(Pool pool)
        {
            try
            {
                var processor = GetPoolProcessor(pool.Protocol);
                if (processor == null) return null;
                // a liquidity event applied while the chain was read makes the processor keep the event state (no ranges
                // yet): read again, a few times at most. A read that failed on its own (no concurrent liquidity event) is
                // not retried - the next event or refresh tries again.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var liquidityVersion = pool.LiquidityVersion;
                    var reloaded = await processor.LoadPoolAsync(pool.PoolAddress, pool.PoolAppId);
                    // a scam-zeroed pool never keeps ranges (ScamRatingPolicy), its reload succeeded nevertheless
                    if (reloaded != null && (reloaded.LiquidityRanges != null || ScamRatingPolicy.ShouldZeroBalances(reloaded.ScamRating))) return reloaded;
                    if (pool.LiquidityVersion == liquidityVersion) return null;
                }
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to reload liquidity ranges of tick based pool {poolAddress}_{poolAppId}, keeping event tracked reserves",
                    pool.PoolAddress, pool.PoolAppId);
                return null;
            }
        }

        /// <summary>
        /// Tries to enrich a pool with missing data by running the appropriate pool processor
        /// </summary>
        private async Task<Pool?> TryEnrichPoolWithProcessor(Pool pool, CancellationToken cancellationToken)
        {
            try
            {
                var processor = GetPoolProcessor(pool.Protocol);
                if (processor == null)
                {
                    _logger.LogWarning("No pool processor found for protocol {protocol}", pool.Protocol);
                    return null;
                }

                _logger.LogInformation("Enriching pool {poolAddress}_{poolAppId}_{protocol} using pool processor",
                    pool.PoolAddress, pool.PoolAppId, pool.Protocol);

                // Use the pool processor to load complete pool data
                var enrichedPool = await processor.LoadPoolAsync(pool.PoolAddress, pool.PoolAppId);

                _logger.LogInformation("Successfully enriched pool {poolAddress}_{poolAppId}_{protocol} with approvalProgramHash: {hash}",
                    pool.PoolAddress, pool.PoolAppId, pool.Protocol, enrichedPool?.ApprovalProgramHash);

                return enrichedPool;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enrich pool {poolAddress}_{poolAppId}_{protocol} using pool processor: {error}",
                    pool.PoolAddress, pool.PoolAppId, pool.Protocol, ex.Message);

                // Try with alternative processors if the main one fails
                if (pool.Protocol == DEXProtocol.Tiny)
                {
                    try
                    {
                        var pactProcessor = GetPoolProcessor(DEXProtocol.Pact);
                        if (pactProcessor != null)
                        {
                            _logger.LogInformation("Trying to enrich Tiny pool {poolAddress}_{poolAppId} with Pact processor",
                                pool.PoolAddress, pool.PoolAppId);

                            var enrichedPool = await pactProcessor.LoadPoolAsync(pool.PoolAddress, pool.PoolAppId);
                            // Update protocol to reflect actual processor used
                            if (enrichedPool != null)
                            {
                                enrichedPool.Protocol = DEXProtocol.Pact;
                            }
                            return enrichedPool;
                        }
                    }
                    catch (Exception pactEx)
                    {
                        _logger.LogWarning(pactEx, "Failed to enrich pool {poolAddress}_{poolAppId} with Pact processor: {error}",
                            pool.PoolAddress, pool.PoolAppId, pactEx.Message);
                    }
                }
                else if (pool.Protocol == DEXProtocol.Pact)
                {
                    try
                    {
                        var tinyProcessor = GetPoolProcessor(DEXProtocol.Tiny);
                        if (tinyProcessor != null)
                        {
                            _logger.LogInformation("Trying to enrich Pact pool {poolAddress}_{poolAppId} with Tiny processor",
                                pool.PoolAddress, pool.PoolAppId);

                            var enrichedPool = await tinyProcessor.LoadPoolAsync(pool.PoolAddress, pool.PoolAppId);
                            // Update protocol to reflect actual processor used
                            if (enrichedPool != null)
                            {
                                enrichedPool.Protocol = DEXProtocol.Tiny;
                            }
                            return enrichedPool;
                        }
                    }
                    catch (Exception tinyEx)
                    {
                        _logger.LogWarning(tinyEx, "Failed to enrich pool {poolAddress}_{poolAppId} with Tiny processor: {error}",
                            pool.PoolAddress, pool.PoolAppId, tinyEx.Message);
                    }
                }

                return null;
            }
        }

        /// <summary>
        /// Gets the appropriate pool processor for the specified protocol
        /// </summary>
        public IPoolProcessor? GetPoolProcessor(DEXProtocol protocol)
        {
            return protocol switch
            {
                DEXProtocol.Pact => _serviceProvider.GetService<PactPoolProcessor>(),
                DEXProtocol.Tiny => _serviceProvider.GetService<TinyPoolProcessor>(),
                DEXProtocol.Biatec => _serviceProvider.GetService<BiatecPoolProcessor>(),
                _ => null
            };
        }

        internal async Task UpdatePoolVolumesAsync(IEnumerable<string> poolAddresses, CancellationToken cancellationToken)
        {
            try
            {
                var tradeQueryService = _serviceProvider.GetService<ITradeQueryService>();
                if (tradeQueryService == null)
                {
                    _logger.LogWarning("TradeQueryService not available for volume updates");
                    return;
                }
                var poolAddressList = poolAddresses as ICollection<string> ?? poolAddresses.ToList();
                _logger.LogDebug("Updating volumes for {count} pools", poolAddressList.Count);
                var volumes = await tradeQueryService.GetPoolVolumesAsync(poolAddressList, cancellationToken);
                _logger.LogDebug("UpdatePoolVolumesAsync {volumes}", volumes);

                if (volumes == null)
                {
                    // GetPoolVolumesAsync returns null when Elasticsearch is unavailable or any
                    // window's query failed - never treat a failed query as "these pools have zero
                    // volume". Skip the update entirely so pools keep their last-known values instead
                    // of being wiped to 0 by a transient ES outage.
                    _logger.LogWarning("Skipping pool volume update - GetPoolVolumesAsync reported a query failure for {count} pools", poolAddressList.Count);
                    return;
                }

                // GetPoolVolumesAsync only returns a dictionary entry for a pool when at least one
                // confirmed trade landed within one of its lookback windows - an Elasticsearch terms
                // aggregation never emits a bucket for zero matching documents. So a pool that has
                // gone fully quiet (no trades in even the widest 7D window) is silently absent from
                // `volumes`. Iterate the REQUESTED addresses, not the returned dictionary's keys, and
                // default an absent pool's volumes to zero - otherwise its Volume1H/24H/7D stay
                // frozen at whatever was last written, forever, even though it was explicitly
                // included in this sweep.
                foreach (var poolAddress in poolAddressList)
                {
                    if (_poolsCache.TryGetValue(poolAddress, out var pool))
                    {
                        var windowedVolume = volumes.TryGetValue(poolAddress, out var v)
                            ? v
                            : (Volume1H: 0m, Volume24H: 0m, Volume7D: 0m);
                        pool.Volume1H = windowedVolume.Volume1H;
                        pool.Volume24H = windowedVolume.Volume24H;
                        pool.Volume7D = windowedVolume.Volume7D;

                        // Set historical prices from assets
                        if (_assetRepository != null)
                        {
                            var assetA = await _assetRepository.GetAssetAsync(pool.AssetIdA ?? 0, cancellationToken);
                            var assetB = await _assetRepository.GetAssetAsync(pool.AssetIdB ?? 0, cancellationToken);
                            pool.PriceAUSD1H = assetA?.PriceUSD1H;
                            pool.PriceAUSD24H = assetA?.PriceUSD24H;
                            pool.PriceAUSD7D = assetA?.PriceUSD7D;
                            pool.PriceBUSD1H = assetB?.PriceUSD1H;
                            pool.PriceBUSD24H = assetB?.PriceUSD24H;
                            pool.PriceBUSD7D = assetB?.PriceUSD7D;
                        }

                        _poolsCache[poolAddress] = pool; // update cache
                    }
                }

                _logger.LogInformation("Updated volumes for {count} pools", poolAddressList.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update pool volumes");
            }
        }
    }
}
