using Algorand.Gossip;
using Elastic.Clients.Elasticsearch.Inference;
using AVMTradeReporter.Model.Configuration;

namespace AVMTradeReporter.Model.Configuration
{
    public class AppConfiguration
    {
        /// <summary>
        /// Gets or sets the unique identifier for the indexer.
        /// </summary>
        public string IndexerId { get; set; } = String.Empty;
        public int? DelayMs { get; set; } = 0;
        /// <summary>
        /// + or -
        /// </summary>
        public string Direction { get; set; } = "+";
        public ulong? StartRound { get; set; } = null;
        public ulong? MinRound { get; set; } = null;
        public ulong? MaxRound { get; set; } = null;
        /// <summary>
        /// AVM Algod configuration
        /// </summary>
        public AlgodConfiguration Algod { get; set; } = new AlgodConfiguration { Host = "https://algorand-algod-public.de-4.biatec.io" };
        /// <summary>
        /// Fallback algod configuration. Not used unless a host is configured. Our own node keeps about 1 000 rounds: a
        /// catch-up of more than ~45 minutes needs an ARCHIVAL algod here, or the older blocks are given up as lost.
        /// </summary>
        public AlgodConfiguration Algod2 { get; set; } = new AlgodConfiguration();
        /// <summary>
        /// Second fallback algod configuration. Not used unless a host is configured.
        /// </summary>
        public AlgodConfiguration Algod3 { get; set; } = new AlgodConfiguration();

        /// <summary>
        /// Archival relay nodes: where a catch-up gets its blocks from (gossip protocol, not an algod API).
        /// </summary>
        public ArchivalRelayConfiguration ArchivalRelays { get; set; } = new ArchivalRelayConfiguration();

        /// <summary>
        /// Elasticsearch configuration
        /// </summary>
        public ElasticConfiguration Elastic { get; set; } = new ElasticConfiguration();
        /// <summary>
        /// Config of the gossip algod nodes
        /// </summary>
        public List<GossipWebsocketClientConfiguration> GossipWebsocketClientConfigurations { get; set; } = new();

        /// <summary>
        /// Configures the dynamic relay discovery/ranking used when no gossip relay is statically
        /// configured (i.e. GossipWebsocketClientConfigurations is empty or its first Host is not set).
        /// </summary>
        public GossipDiscoveryConfiguration GossipDiscovery { get; set; } = new GossipDiscoveryConfiguration();

        public RedisConfiguration Redis { get; set; } = new RedisConfiguration();

        /// <summary>
        /// GeckoTerminal / CoinGecko DEX integration API (<c>/api/coingecko/*</c>).
        /// </summary>
        public CoinGeckoConfiguration CoinGecko { get; set; } = new CoinGeckoConfiguration();

        /// <summary>
        /// Per-minute request budgets of the global rate limiter (Program.cs <c>AddRateLimiter</c>).
        /// </summary>
        public RateLimitConfiguration RateLimit { get; set; } = new RateLimitConfiguration();

        /// <summary>
        /// Pool refresh background service configuration
        /// </summary>
        public PoolRefreshConfiguration PoolRefresh { get; set; } = new PoolRefreshConfiguration();

        /// <summary>
        /// Volume update background service configuration
        /// </summary>
        public VolumeUpdateConfiguration VolumeUpdate { get; set; } = new VolumeUpdateConfiguration();

        /// <summary>
        /// Asset stats (TVL/volume/fees/APR rollup) background service configuration
        /// </summary>
        public AssetStatsConfiguration AssetStats { get; set; } = new AssetStatsConfiguration();

        /// <summary>
        /// Top assets highlight lists (Popular/Trending/Gainers/Losers) background service configuration
        /// </summary>
        public TopAssetsConfiguration TopAssets { get; set; } = new TopAssetsConfiguration();

        /// <summary>
        /// 7d hourly asset timeseries (price/TVL OHLC sparklines) background service configuration
        /// </summary>
        public AssetTimeseriesConfiguration AssetTimeseries { get; set; } = new AssetTimeseriesConfiguration();

        /// <summary>
        /// One-shot historical USD OHLC / TVL snapshot repair configuration
        /// </summary>
        public OhlcRepairConfiguration OhlcRepair { get; set; } = new OhlcRepairConfiguration();

        /// <summary>
        /// Block processing configuration
        /// </summary>
        public BlockProcessingConfiguration BlockProcessing { get; set; } = new BlockProcessingConfiguration();

        /// <summary>
        /// Scam rating configuration (known scam pools, ARC-56 registry lookup used to score
        /// pools whose contract is not publicly known).
        /// </summary>
        public ScamRatingConfiguration ScamRating { get; set; } = new ScamRatingConfiguration();

        /// <summary>
        /// Stability index per asset id.
        /// Higher value means more stable / preferred base asset for USD price reporting.
        /// </summary>
        public Dictionary<ulong, int> AssetStabilityIndex { get; set; } = new();

        /// <summary>
        /// This network's primary USD-pegged stable asset (e.g. USDC). Assumed to always be
        /// worth exactly $1 and used by AggregatedPoolRepository as the reference asset every
        /// other asset's USD price is derived from (directly, when paired with it; via ALGO
        /// otherwise). Defaults to Algorand mainnet USDC so existing mainnet deployments keep
        /// working unchanged - every other network (testnet, Voi, ...) MUST override this in
        /// its own appsettings.json/ConfigMap, since asset ids are not portable across networks
        /// (e.g. Algorand testnet USDC is 10458941, Voi's Aramid USDC is 302190).
        /// </summary>
        public ulong UsdReferenceAssetId { get; set; } = 31566704UL;

        /// <summary>
        /// Trusted reference tokens (major/stable assets) used by AggregatedPoolRepository to
        /// separate "Real TVL" (only pools paired with one of these) from "Total TVL" (every
        /// pool). ALGO (asset 0) and UsdReferenceAssetId are always treated as trusted even if
        /// omitted here. Defaults to the mainnet set of major Algorand ASAs for backward
        /// compatibility - override per network, since these ids are mainnet-specific.
        /// </summary>
        public HashSet<ulong> TrustedReferenceAssetIds { get; set; } = new HashSet<ulong>
        {
            31566704UL, 1134696561UL, 2537013734UL, 1185173782UL,
            386192725UL, 1058926737UL, 2400334372UL, 760037151UL, 386195940UL,
            246516580UL, 246519683UL, 227855942UL, 2320775407UL, 887406851UL, 887648583UL,
            1241945177UL, 1241944285UL, 2320804780UL
        };

        /// <summary>
        /// Outlier guard for OHLC candles of TRUSTED assets: a trade's print may only enter a
        /// trusted asset's USD candle series (or the pair series of two trusted assets) when it
        /// lies within [cached/factor, cached×factor] of the asset's cached PriceUSD. Trusted
        /// assets' cached prices are depth-selected and continuously refreshed, so prints far
        /// outside the band are stale-/dust-pool noise (e.g. ALGO charted at $9.15 from a stale
        /// pool while trading at $0.08) rather than price discovery. Untrusted assets are never
        /// guarded by their own cached price — the trusted counter leg stays their only price
        /// authority. Values &lt;= 1 disable the guard. Default 1.5 (±50%).
        /// </summary>
        public decimal OhlcTrustedPriceBandFactor { get; set; } = 1.5m;

        /// <summary>
        /// Smallest pool whose trades may write OHLC candles, as a fraction of the biggest pool: of all pools of the asset
        /// against a trusted asset for its USD series, of all pools of the pair for the pair series. Cent-sized swaps in
        /// smaller pools print prices off the market that become a candle's high or low. Values &lt;= 0 disable the rule.
        /// Default 0.01 (1 %).
        /// </summary>
        public decimal OhlcMinPoolDepthFraction { get; set; } = 0.01m;

        /// <summary>
        /// Display name of this deployment's native token (asset index 0), used for the synthesized
        /// native-token asset record. Each network/environment this service indexes has its own native
        /// token and its own name for it - e.g. "Algorand" on Algorand MainNet, "Testnet Algorand" on
        /// Algorand TestNet, "Voi" on the Voi network, "Aramid" on Aramid - so this MUST be overridden
        /// per deployment in appsettings.json/ConfigMap rather than left at the default.
        /// </summary>
        public string NativeTokenName { get; set; } = "Algorand";

        /// <summary>
        /// Genesis id of the network this deployment indexes, stored on the Indexer record in
        /// Elasticsearch (e.g. "mainnet-v1.0", "testnet-v1.0", "voimain-v1.0"). Defaults to
        /// Algorand mainnet - every other network MUST override this in its own
        /// appsettings.json/ConfigMap.
        /// </summary>
        public string GenesisId { get; set; } = "mainnet-v1.0";

        /// <summary>
        /// The Tinyman validator applications of this network: a Tiny event or pool of any other application is refused
        /// (issue #52). Null = the known validators of <see cref="GenesisId"/>
        /// (<see cref="Processors.Pool.TinymanValidators.DefaultsFor"/>); set ids are ADDED to those defaults (a new version, a network without defaults), never replace them.
        /// </summary>
        public List<ulong>? TinymanValidatorAppIds { get; set; }
    }

    public class RedisConfiguration
    {
        public string ConnectionString { get; set; } = "localhost:6379";
        /// <summary>
        /// Environment namespace prepended to every Redis key/hash that is otherwise hardcoded in
        /// code (asset records "asset:{id}", top-assets summary "asset:top:summary", hourly TVL
        /// snapshots "asset:tvl:hourly:{hour}", 7d timeseries cache "asset:timeseries:7d:{id}").
        /// Defaults to "" so existing production deployments keep reading their current keys.
        /// Every non-production environment (stage/testnet, Voi, ...) MUST set its own value
        /// (e.g. "stage:") — without it, two deployments pointing at the same Redis server
        /// silently overwrite each other's data (mainnet charts showing testnet TVL/prices).
        /// Pool/aggregated-pool prefixes and pub/sub channels are configured separately below and
        /// are NOT affected by this value.
        /// </summary>
        public string EnvironmentKeyPrefix { get; set; } = "";
        public string KeyPrefix { get; set; } = "avmtrade:pools:";
        public string AggregatedPoolKeyPrefix { get; set; } = "avmtrade:aggregatedpools:"; // new prefix for persisted aggregated pools
        public bool Enabled { get; set; } = true;
        public int DatabaseId { get; set; } = 0;
        public string PoolUpdateChannel { get; set; } = "avmtrade:pool:updates";
        public string AggregatedPoolUpdateChannel { get; set; } = "avmtrade:aggregatedpool:updates";
    }

    public class PoolRefreshConfiguration
    {
        /// <summary>
        /// Enables or disables the pool refresh background service
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// How often to refresh all pools (in hours). Default is 24 hours (once per day).
        /// </summary>
        public int IntervalHours { get; set; } = 24;

        /// <summary>
        /// Delay between processing each pool (in seconds). Default is 5 seconds.
        /// </summary>
        public int DelayBetweenPoolsSeconds { get; set; } = 5;

        /// <summary>
        /// Initial delay before starting the first refresh (in minutes). Default is 1 minute.
        /// </summary>
        public int InitialDelayMinutes { get; set; } = 1;
    }

    public class VolumeUpdateConfiguration
    {
        /// <summary>
        /// Enables or disables the volume update background service
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// How often to update volumes (in seconds). Default is 60 seconds.
        /// </summary>
        public int IntervalSeconds { get; set; } = 60;

        /// <summary>
        /// How often to run a full sweep across EVERY cached pool, not just pools that had a new
        /// trade since the last tick (in seconds). Default is 900 seconds (15 minutes). Without this,
        /// a pool that stops trading keeps its last-known Volume1H/24H/7D forever - the fast
        /// incremental path only ever revisits pools with brand new trades, so a quiet pool's stale
        /// volume never decays back toward zero as time passes.
        /// </summary>
        public int FullSweepIntervalSeconds { get; set; } = 900;
    }

    public class AssetStatsConfiguration
    {
        /// <summary>
        /// Enables or disables the asset stats background service
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// How often to recompute asset stats (in seconds). Default is 120 seconds.
        /// </summary>
        public int IntervalSeconds { get; set; } = 120;
    }

    public class TopAssetsConfiguration
    {
        /// <summary>
        /// Enables or disables the top assets background service
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// How often to recompute and re-cache the top assets lists (in seconds). Default is 300 seconds (5 minutes).
        /// </summary>
        public int IntervalSeconds { get; set; } = 300;

        /// <summary>
        /// Size of the candidate universe: assets are first ordered by real TVL descending and cut to this
        /// many entries before stable assets are excluded. Default is 150.
        /// </summary>
        public int UniverseSize { get; set; } = 150;

        /// <summary>
        /// How many assets each highlight list contains. Default is 3.
        /// </summary>
        public int ListSize { get; set; } = 3;

        /// <summary>
        /// Minimum real TVL in USD an asset must exceed to qualify for the "positive" highlight
        /// lists (Popular, Trending, Top gainers, Top liquidity gainers), keeping dust-liquidity
        /// tokens out of them. The loser lists intentionally have no floor. Default is $1000.
        /// </summary>
        public decimal MinRealTvlUsd { get; set; } = 1000m;
    }

    public class AssetTimeseriesConfiguration
    {
        /// <summary>
        /// Enables or disables the hourly asset timeseries precompute background service.
        /// The API endpoint keeps working either way (computing on demand), precompute just makes it fast.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// How many top-TVL assets get their 7d series precomputed every hour. Default is 200.
        /// </summary>
        public int UniverseSize { get; set; } = 200;
    }

    public class OhlcRepairConfiguration
    {
        /// <summary>
        /// Enables the one-shot startup repair of historical USD OHLC candles and TVL snapshots
        /// (see OhlcUsdRepairService). The repair is idempotent and marks completion per version
        /// in Redis, so leaving this enabled is safe — it becomes a no-op after the first
        /// successful run in each environment.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Hourly TVL snapshots (asset:tvl:hourly:*) older than this moment are deleted during
        /// the repair: before the Redis EnvironmentKeyPrefix fix reached production
        /// (2026-08-09 ~14:00 UTC on Algorand mainnet), mainnet and testnet wrote the same
        /// unprefixed keys, so snapshot fields for asset ids that exist on both networks (ALGO=0)
        /// hold the wrong network's TVL. Set to null to skip the TVL snapshot cleanup.
        /// </summary>
        public DateTimeOffset? TvlSnapshotCutoff { get; set; } = DateTimeOffset.Parse("2026-08-09T15:00:00Z");

        /// <summary>
        /// How far back the repair rebuilds the coarse USD series (1h, 4h, 1d, 1w, 1M). USD
        /// candles have existed since 2026-01-17, so the default covers the entire span polluted
        /// by ValueUSD-derived pricing (the 2026-08-11 repair only rebuilt 1h × 8 days — every
        /// other interval kept serving polluted candles to the charts).
        /// </summary>
        public int CoarseWindowDays { get; set; } = 250;

        /// <summary>
        /// How far back the repair rebuilds the fine USD series (1m, 5m, 15m). Kept shorter than
        /// the coarse window: rebuilding minute candles over the full history would mean tens of
        /// millions of bulk writes, and charts only surface fine intervals for recent ranges.
        /// </summary>
        public int FineWindowDays { get; set; } = 40;
    }

    public class GossipDiscoveryConfiguration
    {
        /// <summary>
        /// Whether GossipBackgroundService should run at all when no static
        /// <see cref="AppConfiguration.GossipWebsocketClientConfigurations"/> entry is configured. Defaults to
        /// true (existing behavior, unaffected). Set to false for deployments where dynamic discovery isn't
        /// usable - notably Algorand testnet: <see cref="GossipNetwork"/> only has mainnet-family members
        /// (AlgorandMainNet, VoiMainNet, AramidMainNetBiatec, AramidMainNetAWallet), so there is no testnet
        /// value to discover with, and leaving discovery enabled without a static host previously caused
        /// non-mainnet deployments to silently connect to and gossip with Algorand mainnet relays.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Which network's relays to discover via DNS SRV when <see cref="Enabled"/> is true and no static
        /// <see cref="AppConfiguration.GossipWebsocketClientConfigurations"/> entry is configured. Defaults to
        /// <see cref="GossipNetwork.AlgorandMainNet"/>.
        /// </summary>
        public GossipNetwork Network { get; set; } = GossipNetwork.AlgorandMainNet;

        /// <summary>
        /// How many gossip relays to stay connected to once the fastest relays have been determined. Default is 10.
        /// </summary>
        public int MaxActiveRelayConnections { get; set; } = 10;

        /// <summary>
        /// How long to stay connected to all discovered relays before ranking them by delivery speed and
        /// pruning down to <see cref="MaxActiveRelayConnections"/>. Default is 120 seconds.
        /// </summary>
        public int WarmUpSeconds { get; set; } = 120;

        /// <summary>
        /// How often, once pruned, to check the active relays' health and top up the connection count back
        /// to <see cref="MaxActiveRelayConnections"/> if any relay has gone silent. Default is 300 seconds.
        /// </summary>
        public int ReEvaluationIntervalSeconds { get; set; } = 300;

        /// <summary>
        /// A connected relay that hasn't delivered any transaction within this many seconds is considered
        /// stale and is replaced with a fresh candidate from the discovered relay list. Default is 600 seconds.
        /// </summary>
        public int StaleRelaySeconds { get; set; } = 600;
    }

    /// <summary>
    /// Block fetching from the network's archival relay nodes over the gossip protocol (see
    /// <c>ArchivalRelayBlockSource</c>): the block source of a catch-up, and the last resort when no algod returns a block.
    /// </summary>
    public class ArchivalRelayConfiguration
    {
        /// <summary>False: blocks are fetched from the configured algods only.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Relay base addresses (<c>http://host:port</c>) to use instead of the ones discovered through the
        /// <c>_archive._tcp</c> DNS SRV record of <see cref="GossipDiscoveryConfiguration.Network"/>. Empty = discover.
        /// </summary>
        public List<string> Hosts { get; set; } = new();

        /// <summary>
        /// Requests one relay serves for this indexer at the same time. Every discovered relay is used, so this is what
        /// keeps a catch-up from leaning on a single one.
        /// </summary>
        public int MaxInFlightPerRelay { get; set; } = 4;

        /// <summary>
        /// While catching up, a block is asked from the relays first only when it is more than this many rounds behind
        /// the tip; nearer blocks go to the algods first (an own node keeps about 1 000 rounds), the relays being their
        /// last resort. 0 = every block of a catch-up comes from the relays.
        /// </summary>
        public int FirstBeyondLagBlocks { get; set; } = 500;

        /// <summary>Relays asked for one block before the algods are.</summary>
        public int MaxAttempts { get; set; } = 3;

        /// <summary>Seconds after which a relay that has not answered counts as failed for that block.</summary>
        public int RequestTimeoutSeconds { get; set; } = 15;

        /// <summary>Minutes after which the relay list is discovered again.</summary>
        public int RediscoverMinutes { get; set; } = 60;
    }

    public class BlockProcessingConfiguration
    {
        /// <summary>
        /// Enable asynchronous block processing. When true, blocks are processed concurrently.
        /// </summary>
        public bool EnableAsyncProcessing { get; set; } = true;

        /// <summary>
        /// Maximum number of concurrent block processing tasks. Default is 3.
        /// </summary>
        public int MaxConcurrentTasks { get; set; } = 3;

        /// <summary>
        /// Memory threshold in MB above which async processing is disabled. Default is 1024 MB (1 GB).
        /// </summary>
        public long MemoryThresholdMB { get; set; } = 1024;

        /// <summary>
        /// How often to check memory usage in milliseconds. Default is 5000 ms (5 seconds).
        /// </summary>
        public int MemoryCheckIntervalMs { get; set; } = 5000;

        /// <summary>
        /// The indexer is "catching up" while more than this many blocks exist above the one it is about to process
        /// (after an outage, a stall or a rewind on restart). It then uses <see cref="CatchUpMaxConcurrentTasks"/>, asks
        /// algod for the tip only when it reached the last known one, writes the indexer document once per
        /// <see cref="CatchUpIndexerPersistSeconds"/> and keeps using the algod that served the last block. 0 disables.
        /// </summary>
        public int CatchUpLagBlocks { get; set; } = 20;

        /// <summary>
        /// Concurrent block tasks while catching up. A block is mostly waiting (the fetch, the Elasticsearch refresh its
        /// bulk waits for), so this is far above <see cref="MaxConcurrentTasks"/>; the memory threshold still applies.
        /// Benchmarked 2026-11 through <c>ArchivalRelayBlockSource</c> against the 13 mainnet archival relays, 2 000
        /// old blocks: 128 blocks/s at 32 parallel fetches, 138 at 64, no failure - beyond 32 there is little to gain.
        /// </summary>
        public int CatchUpMaxConcurrentTasks { get; set; } = 32;

        /// <summary>Seconds between two writes of the indexer document while catching up (at the tip: every block).</summary>
        public double CatchUpIndexerPersistSeconds { get; set; } = 1;

        /// <summary>
        /// Minutes a single block may stay in flight (or the fetch loop may stay silent) before <c>/health</c> turns
        /// unhealthy and the liveness probe restarts the pod; the restart resumes at the last fully stored block. A hung
        /// block task otherwise freezes latest-block for ever without a single log line (2026-11 mainnet incident). Must
        /// stay above the worst legitimate block: 4 fetch attempts over every algod with their HTTP timeouts. 0 disables.
        /// </summary>
        public int StallRestartMinutes { get; set; } = 30;
    }

    /// <summary>
    /// Configuration of the pool scam rating (see <c>Pool.ScamRating</c>).
    /// </summary>
    public class ScamRatingConfiguration
    {
        /// <summary>
        /// Pool application ids with a manually assigned scam rating (0..100). A pool listed here gets
        /// exactly this rating regardless of any other signal. 100 means a known scammer pool that
        /// nobody should trust. Defaults to the pools identified so far on Algorand mainnet; override per
        /// network in appsettings.json/ConfigMap (app ids are not portable across networks).
        ///
        /// 3680724745 - a fake "Biatec CLAMM" pool: it copies the global state layout of a Biatec CLAMM
        /// pool (and even points its `bc` config key at the real Biatec config app), but its 470-byte
        /// approval program is not the Biatec CLAMM contract, it is not registered in the Biatec pool
        /// provider and its program hash is unknown to the ARC-56 registry.
        /// </summary>
        public Dictionary<ulong, int> KnownScamPools { get; set; } = new()
        {
            { 3680724745UL, 100 },
        };

        /// <summary>
        /// Base URL of the ARC-56 program hash registry (https://github.com/scholtz/ARC56Registry).
        /// Approval program hashes are looked up at
        /// <c>{Arc56RegistryBaseUrl}/approval-programs/{hash[:3]}/{hash}.txt</c>. Point this at a
        /// self-hosted <c>scholtz2/arc56-registry</c> container to avoid depending on GitHub Pages.
        /// </summary>
        public string Arc56RegistryBaseUrl { get; set; } = "https://scholtz.github.io/ARC56Registry";

        /// <summary>
        /// Points added to the scam rating when the pool's approval program hash is known but is not
        /// present in the ARC-56 registry (i.e. no public ARC-56 spec describes the deployed contract).
        /// </summary>
        public int UnregisteredContractPoints { get; set; } = 5;

        /// <summary>
        /// How long a "not registered" registry answer is cached before the registry is asked again.
        /// The registry is regenerated daily, so a contract that publishes its spec later is picked up
        /// on the next lookup. "Registered" answers are cached for the lifetime of the process.
        /// </summary>
        public int NotRegisteredCacheHours { get; set; } = 24;

        /// <summary>
        /// Enables the ARC-56 registry lookup. When disabled only <see cref="KnownScamPools"/> is applied.
        /// </summary>
        public bool RegistryLookupEnabled { get; set; } = true;
    }

    /// <summary>
    /// Settings of the GeckoTerminal (CoinGecko) non-EVM DEX integration, see
    /// <c>CoinGeckoController</c> and the "GeckoTerminal Integration API Standards v0.1".
    /// </summary>
    public class CoinGeckoConfiguration
    {
        /// <summary>
        /// Master switch. When false every <c>/api/coingecko/*</c> endpoint answers 404.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// DEX protocols published to GeckoTerminal. Only the Biatec DEX by default - the service also
        /// indexes Pact/Tiny pools which belong to other DEXes.
        /// </summary>
        public List<Models.Data.Enums.DEXProtocol> Protocols { get; set; } = new();

        /// <summary>
        /// The protocols actually published: <see cref="Protocols"/>, or Biatec when none is configured. (The default is
        /// not put into the list itself because configuration binding appends to a pre-filled list, which would make
        /// Biatec impossible to remove and duplicate it when it is configured explicitly.)
        /// </summary>
        public IReadOnlyList<Models.Data.Enums.DEXProtocol> PublishedProtocols =>
            Protocols.Count == 0 ? new[] { Models.Data.Enums.DEXProtocol.Biatec } : Protocols.Distinct().ToList();

        /// <summary>
        /// Maximum <c>toBlock - fromBlock + 1</c> accepted by <c>/events</c> (400 above).
        /// </summary>
        public int MaxBlockSpan { get; set; } = 1000;

        /// <summary>
        /// Maximum number of events one <c>/events</c> call may return (400 above, never silently truncated).
        /// </summary>
        public int MaxEventsPerRequest { get; set; } = 20000;

        /// <summary>
        /// Elasticsearch page size of the block-range queries (must stay below index.max_result_window = 10000).
        /// A full page makes the range bisect, so no event is ever lost to pagination.
        /// </summary>
        public int ElasticPageSize { get; set; } = 5000;

        /// <summary>
        /// Seconds a fully processed block is held back before <c>/latest-block</c> reports it, so the
        /// Elasticsearch refresh interval (1 s) has made its trades/liquidity searchable. GeckoTerminal
        /// treats <c>/latest-block</c> as "all events up to here are available", so ahead is unsafe, behind is fine.
        /// </summary>
        public int LatestBlockVisibilityDelaySeconds { get; set; } = 3;

        /// <summary>
        /// Seconds a finalized <c>/events</c> range (toBlock at or below latest-block) is cached in Redis / memory.
        /// </summary>
        public int EventsCacheSeconds { get; set; } = 600;

        /// <summary>
        /// Upper bound of the in-process cache of finalized <c>/events</c> responses, in megabytes.
        /// </summary>
        public int EventsMemoryCacheMegabytes { get; set; } = 64;

        /// <summary>
        /// Seconds the asset (supply/name) answer is cached - assets are mutable, GeckoTerminal re-queries them periodically.
        /// </summary>
        public int AssetCacheSeconds { get; set; } = 60;

        /// <summary>
        /// Seconds the pool snapshot used for <c>/pair</c> and event mapping is reused before it is refreshed.
        /// </summary>
        public int PoolSnapshotSeconds { get; set; } = 60;

        /// <summary>
        /// Requests per minute and client IP accepted by <c>/api/coingecko/*</c> (own rate limit bucket, separate from
        /// the anonymous budget of the rest of the API, see RateLimitConfiguration).
        /// </summary>
        public int RateLimitPerMinute { get; set; } = 1200;

        /// <summary>
        /// Seconds an event of a pool the pool cache does not know at all is held back (503) instead of skipped: a pool
        /// created moments ago is registered with a short delay, and its first events must not be dropped for good.
        /// </summary>
        public int UnknownPoolGraceSeconds { get; set; } = 120;

        /// <summary>
        /// How many times (one per <see cref="PoolSnapshotSeconds"/>) a pool that has stored events but is missing from the
        /// pool cache (its registration threw) is loaded from chain and registered on demand before its events are given up.
        /// Ranges touching it answer 503 meanwhile.
        /// </summary>
        public int UnknownPoolLoadAttempts { get; set; } = 10;

        /// <summary>
        /// Seconds a transient <c>/events</c> failure (pool not registered yet, snapshot catching up, too many builds) is
        /// remembered per range, so the consumer's 2-second retries do not re-run the storage queries each time.
        /// </summary>
        public int TransientMemoSeconds { get; set; } = 3;

        /// <summary>
        /// Set to true for ONE start after moving <c>Indexer.Round</c> forward on purpose (skipping a range): the persisted
        /// <c>StoredThrough</c> is cleared so the indexer does not rewind to it. Unset it again afterwards.
        /// </summary>
        public bool ClearStoredThroughOnStartup { get; set; } = false;

        /// <summary>
        /// How many uncached <c>/events</c> ranges may be built (Elasticsearch queries) at the same time; further ones wait a
        /// few seconds and then fail with a retryable 503. Cached ranges are not limited.
        /// </summary>
        public int MaxConcurrentEventQueries { get; set; } = 4;

        /// <summary>
        /// Elasticsearch queries one <c>/events</c> range may run in parallel while it bisects a dense block range.
        /// </summary>
        public int MaxParallelQueriesPerRange { get; set; } = 8;

        /// <summary>
        /// Pools whose asset decimals are looked up at algod in parallel while the pair snapshot is (re)built - the warm-up
        /// runs before the pod opens its port, so a cold cache must not cost one round trip per asset in sequence.
        /// </summary>
        public int SnapshotResolveParallelism { get; set; } = 16;
    }
}
