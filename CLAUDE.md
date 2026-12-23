# Project notes for Claude

## Sync speed: the indexer must catch up fast - optimize for blocks per second

Whenever the forward indexer (`TradeReporterBackgroundService`) is behind the chain tip - after an
outage, a stall, a restart that rewinds to `StoredThrough` - the explorer shows stale data and
GeckoTerminal sees a stale `latest-block` until it has caught up. How long that takes is a product
requirement, not a detail. On 2026-11-12 a mainnet restart had to re-process 108 826 blocks and
did **5.2 blocks/s** (about 6 hours). The cause was not CPU and not algod:

- every bulk request uses `Refresh.WaitFor`, so it returns only after the next Elasticsearch
  refresh: 0.6-0.9 s **whatever its size** (one trade or 2 000);
- every block, with or without events, called `FlushPendingAsync` and queued on the one flush
  lock, so each refresh wait let only `MaxConcurrentTasks + 1` = 4 blocks through;
- the fetch loop itself paid two round trips per block (algod `wait-for-block-after`, the
  `indexers` document write): ~30 ms, i.e. a hard cap of ~30 blocks/s even with nothing else.

The same pipeline now does **~55 blocks/s** in the benchmark (8x), and a Release build run
against the public testnet algod did 58-69 blocks/s. **A catch-up fetches its blocks from the
network's archival relay nodes over the gossip protocol, not from an algod API** (rule 6): 128
blocks/s from the 13 mainnet archival relays, measured. An algod is the source at the chain tip
and the fallback; a *public* algod is limited to its `MaxRequestsPerSecond` (25 by default), our
own nodes are not, see rule 5. The rules below are covered by `SyncThroughputBenchmarkTests`,
`PendingBlockBatchesFastPathTests` and `IndexerSyncPolicyTests` (all in the `ci.yml` filter - a new
test class outside `Services.CoinGecko` / `Performance` must be added to that filter or it never
runs on a PR). The benchmark drives the real `PendingBlockBatches` and `IndexerSyncPolicy` with a
*copy* of the service's fetch loop: rules 1-3 and the policy are enforced, the wiring inside
`TradeReporterBackgroundService` (rule 4) is not - keep the copy in step with the service.

1. **A block without documents never touches the flush lock.** ~85% of mainnet blocks hold no DEX
   event; they complete through `PendingBlockBatches.TryCompleteEmpty`. Only when
   `PendingBlockBatches.NeedsRetry` says an earlier flush left documents behind does an empty
   block trigger a flush (on Voi / testnet the next block with a trade may be hours away).
   `NeedsRetry` is decided when a flush *ends* - raising it while one runs sends every empty block
   back behind the lock (measured: 55 -> 12 blocks/s).
2. **Flushes are a group commit.** A flush stores every closed batch; a block task that queued for
   the lock and finds its block already stored returns at once (`FlushAsync(onBehalfOf:)`). Without
   that each queued task spends one more refresh wait holding its slot (measured: 55 -> 17).
3. **Never put two refresh waits in a row.** Trades and liquidity are stored concurrently
   (`Task.WhenAll`), each with its own "already sent" set. A third index gets the same treatment.
4. **While catching up, the fetch loop does no per-block round trip and never processes a block
   itself.** `IndexerSyncPolicy`: algod is asked for the tip only when the last known tip is
   reached; the indexer document is written every `CatchUpIndexerPersistSeconds` (a crash replays
   at most that much - upserts are idempotent); a full set of slots means *wait for a slot*
   (`WaitForFreeSlotAsync`), not the synchronous path, which would park the loop behind a refresh
   wait. At the tip nothing changed: every block waits for algod, the document is written with
   every block, `MaxConcurrentTasks` slots.
5. **Concurrency follows the lag.** More than `BlockProcessing.CatchUpLagBlocks` (20) behind:
   `CatchUpMaxConcurrentTasks` (32) slots; a block task is almost only waiting. Fetching 200
   blocks from our own mainnet algod, `algorand-algod-public.de-4.biatec.io`, from outside the
   cluster (2026-11-12): 36 / 50 / 48 / 40 blocks/s at 4 / 8 / 16 / 32 parallel requests, 75 ms per
   block, no error - beyond 16 there is nothing to gain.
   **The request rate is limited per algod, not per block** (`AlgodConfiguration.MaxRequestsPerSecond`,
   `AlgodRateLimiter`: every block request - first attempt, retry, probe, recovery - takes the next
   slot, no bursts). Our own nodes are configured with 0 = no limit *explicitly, next to their
   host* (`k8s/main`, `k8s/voi`), so what they serve is not slowed down; an algod without that
   setting is limited, whatever its host. A public algod keeps the default of 25: stage (testnet) and Voi's fallback use
   Nodely's free tier - HTTP 429 above 50 requests per second per IP, plus a daily quota after
   which requests may be rejected - and every network deployed in the cluster shares one egress
   IP, so the default leaves room for a second pod catching up at the same time (three at once
   would still cross the line). A rejected fetch is not "a bit slower": it is retries, the 30
   minute lost-block path, and in the end lost events. Mainnet uses our own nodes; do not point
   its primary at Nodely.
   **An algod can only help a catch-up as far back as it keeps blocks.** `algorand-algod-public`
   answers 404 ("failed to retrieve information from the ledger") for blocks more than about 1 000
   rounds (45 minutes) behind the tip. A longer backlog is served by the archival relays (rule
   6); with `ArchivalRelays.Enabled = false` and no archival `Algod2` / `Algod3` those blocks go
   down the lost-block path and are given up.
6. **A backlog is fetched from the archival relays, over the gossip protocol**
   (`ArchivalRelayBlockSource`, `AppConfiguration.ArchivalRelays`, on by default). While catching
   up `TryFetchBlockAsync` asks the relays first for every block more than
   `ArchivalRelays.FirstBeyondLagBlocks` (500; stage: 0, its algod is a public service) behind
   the tip, and an algod only when they fail; nearer blocks and the tip go the other way round
   (own algod first, relays as the last resort). When no algod answers the tip wait at all, the
   relays keep the indexer going (they answer 404 for a round that does not exist yet). Why not an algod API:
   our own node keeps ~1 000 rounds, and a public algod service is rate limited and has a quota
   - on 2026-11-12 block fetches from the cluster failed for hours while production was 60 000
   blocks behind. Archival relays keep the whole chain and exist to serve blocks to nodes that
   sync (`GET /v1/{genesis}/block/{round in base 36}`, the SDK's `GossipHttpClient`); they are
   discovered through the `_archive._tcp` DNS SRV record of `GossipDiscovery.Network` (mainnet
   13, testnet 4, Voi 2). Rules for that source:
   - **all of them are used**: a block goes to the relay with the shortest expected wait
     (measured latency x requests in flight), at most `MaxInFlightPerRelay` (4) per relay.
     Measured against mainnet, 2 000 old blocks: 128 blocks/s at 32 parallel fetches (round-robin:
     110; 8 per relay: 92 - leaning on the fast relays slows them down), 138 at 64, no failure.
     Hence `CatchUpMaxConcurrentTasks` = 32;
   - a relay that fails rests (5 s doubling to 5 min; a 429 / 503 for as long as its Retry-After
     asks) and the block is asked from the next one. A 404 is an answer, not a failure - but a
     relay that lacks a block another relay has rests too. Requests carry the cancellation token
     and a 15 s timeout (own `HttpClient`, not the SDK's `GossipHttpClient`, which has neither);
   - when every relay is at its limit a block waits for a slot at most as long as a request may
     take, then falls back to algod (Voi has 2 relays = 8 slots for 32 block tasks);
   - **known limit**: a relay's block is trusted like an algod answer - round and genesis id are
     checked, the certificate and the hash chain are not, and the transport is plain HTTP;
   - **a block of another round or another genesis id is never accepted**, and a relay network
     whose genesis id differs from `AppConfiguration.GenesisId` disables the source (a wrong
     `GossipDiscovery.Network` must not feed another chain's blocks into the index);
   - the first blocks of a catch-up wait for the discovery instead of reporting "no relay".
   Do not add a public algod service as an archival fallback again; mainnet has no `Algod2`.
   **Among the algods, ask the one that has the block - our own node whenever it has it.** The algods are asked
   in their configured order, own node first. A node that does not keep round R (HTTP 404 "failed
   to retrieve information from the ledger" - only that; a timeout or a 5xx says nothing about
   the other rounds) while a later one returned it is skipped up to R + 200; then ONE block task
   probes it again, and a probe that succeeds makes it the first choice at once
   (`AlgodBlockAvailability`, forgotten at the tip). So the archival fallback serves exactly the
   blocks our node no longer keeps, and a catch-up does not pay a failed request plus a warning
   with a stack trace per block.
   `Algod2` / `Algod3` have **no default host**: they used to default to Nodely *mainnet* on every
   network (an implicit dependency nobody had configured, and the wrong chain for testnet / Voi).
   Mainnet configures none: its old blocks come from the archival relays.
7. **Speed must not widen a failure.** The skipped wait-for-block call was also what paused the
   loop during an algod outage, and a block no algod returns is given up after 30 minutes: while
   catching up, nothing new is started as long as a block is in `RecoverLostBlockAsync`
   (`_blocksInRecovery`). The known tip is as old as the last answer, so within `CatchUpLagBlocks`
   of it the indexer asks again *before* it leaves the mode (otherwise it flips out and back in
   once per stale tip). Under memory pressure (`MemoryThresholdMB`; the answer is cached for
   `MemoryCheckIntervalMs`, it used to be "no pressure" in between) a catch-up keeps the tip's
   `MaxConcurrentTasks` slots but still never processes a block on the loop. Blocks are not
   broadcast to the hub while catching up (hours-old blocks as "the newest block", dozens per
   second); trades and liquidity still are.
8. **Per-transaction work must be microseconds, because anyone can multiply the transactions.**
   One application call carries up to 256 inner transactions, at the fee of the call. Testnet app
   777733853 filled 18 blocks with 293 calls x 256 inner transactions each, and stage stopped for
   17 days (issue #54): the parent's work was repeated per inner transaction. Two rules follow:
   - Never call the SDK's `Transaction.TxID()` on this path: it builds a new Newtonsoft contract
     resolver per call, ~2-3 ms even for a payment, so a block of forged DEX-selector inner calls
     took ~97 s (issue #56). Use `Services/TxIds.Of(tx)`, which is the same id byte for byte
     (`TxIdsTests`, also against real blocks) with a shared resolver (microseconds).
   - Do per-parent work once per parent, not inside the loop over its inner transactions.
   `Performance/InnerTransactionFanOutPerformanceTests` build both block shapes offline and fail
   the PR if a block takes seconds again.

What must **not** be traded for speed: `Refresh.WaitFor` stays (a block counts as indexed only
once it is searchable); the watermark stays contiguous; documents are announced to the live feed
once; a block with documents completes only through its flush.

Before merging anything that adds work per block, per transaction or per flush on this path
(a new index, a lookup, a lock, a log line with an exception), run
`dotnet test AVMTradeReporterTests --filter "FullyQualifiedName~SyncThroughput" --logger "console;verbosity=normal"`
and compare the printed blocks/s; put the new latency into the model if it is a new round trip.
The model's "before" figure (6.6 blocks/s) reproduces what production did (5.2-7.8), which is
what makes its "after" figure worth reading. To measure a real catch-up, read
`/api/coingecko/latest-block` twice a few minutes apart: blocks/s = the difference in
`blockNumber` / seconds; the pod logs "catching up with N concurrent block tasks" when it enters
the mode and "caught up with the chain tip" when it leaves. Not done yet, in order of expected
gain: releasing a block's slot while it waits for its flush; a dedicated flusher task instead of
block tasks taking turns; one `_bulk` for both indices.

## OHLC outlier guard must protect every asset with an established price, not just trusted ones

`OHLCRepository.GetIntervalBuckets` has two independent guard concepts, easy
to conflate - keep them separate:

- **Anchor trust** (`GetTrustedAnchorPrice`, stays trusted-only): whether an
  asset's cached price may be used to derive ANOTHER asset's USD price. Only
  `{ALGO, UsdReferenceAssetId} ∪ TrustedReferenceAssetIds` qualify - an
  arbitrary long-tail token must never anchor someone else's price.
- **Outlier band** (`BandGuardReferencePrice`, applies to ANY asset with an
  established price, since 2026-08-15): whether a NEW print is a plausible
  continuation of THAT asset's OWN last-known price
  (`AppConfiguration.OhlcTrustedPriceBandFactor`, default ±50%). This used
  to be trusted-only too, on the theory that an untrusted asset's cached
  price might itself be garbage. That's only true before the asset has any
  established price - `BiatecAsset.PriceUSD` is depth-selected and
  continuously refreshed for every asset (see
  `AggregatedPoolRepository.SelectAssetUsdPrice`), trusted or not.

2026-08-15 incident: FOLKS (3203964481) is not a trusted reference asset but
trades in ~100 pools with real ~$35k/24h combined volume. Because the
outlier band was trusted-only, ANY of those pools could write an unguarded
print into FOLKS' own USD candles the moment its counter leg happened to be
trusted (ALGO, USDC, or one of the other ~17 `TrustedReferenceAssetIds`) -
producing persistently "stripy" 4h/1d candles (H/L 20-120% off the body) on
both historical AND live (same-day) data, confirmed by pulling production
trade/pool data via a locally-minted ARC-14 token (see "Local production API
access" below) and reconstructing per-pool implied prices directly from raw
trade amounts. Fixed by making the outlier band apply to every asset with an
`PriceUSD > 0`, not just trusted ones; a brand-new/never-priced asset stays
unguarded (first price discovery via a trusted anchor must still work).

One real tension surfaced by this: if an asset's cached price is itself
stale/wrong (not just noisy), the band now also blocks a trusted-anchored
trade from correcting it in one step - in production this is rare because
`PriceUSD` is continuously depth-selected, not a semi-permanent stale value,
so a genuinely wrong price gets pulled back in line by the SAME
depth-selection mechanism (`AggregatedPoolRepository`) independently of OHLC
candles; the OHLC band guard only decides what gets to permanently scar a
chart's High/Low, not what `PriceUSD` itself is.

The `pairRateOffMarket` check (drops the raw on-chain "-asset-" pair series
entirely, not just a USD derivation) deliberately stayed on the narrower
trusted-only `anchorPriceA`/`anchorPriceB`, not the generalized
`cachedPriceA`/`cachedPriceB` - the exact swap ratio is ground truth
regardless of how plausible either side's USD price looks, so a wrong/stale
cached price on an untrusted asset must never delete real on-chain trade
data, only suppress that asset's own derived USD print.

Regression tests: `OHLCRepositoryPriceBandTests.cs` (now covers
untrusted-with-established-price + still-unpriced bootstrap cases),
`OHLCRepositoryTrustedAnchorTests.cs` (renamed its scam-token test to use a
never-priced asset for the bootstrap case it was actually testing, added a
dedicated established-price-gets-guarded-too test).

## Stripy candles: check the trade amounts and the anchor price before blaming small pools

2026-12-23 (issue #64), 85 % of ALGO's 4h candles and 74 % of FOLKS' had wicks over 5 %. Three causes, all inside
the +-50 % outlier band, all to be kept fixed:

- **A fixed-output swap returns change.** Its first inner transaction pays the unspent deposit back. The input is
  `SwapDeposit.Net(deposit, refund)`; `a ?? 0 - b ?? 0` parses as `a ?? (0 - b ?? 0)` and drops the refund. The print
  was off by the trader's slippage setting (11 %), in the asset's *biggest* pool.
- **Stable swap pools are priced from `StableA/StableB`**, not `A/B`. Every event must move both
  (`PoolReserveUpdater.SetReserves`); the chain refresh runs only every 24 h. A stale mALGO/ALGO pool overpriced mALGO
  by 27 %, and as a trusted anchor mALGO passed that on to ALGO.
- **Dust pools.** `PoolDepthIndex`: a trade in a pool under `AppConfiguration.OhlcMinPoolDepthFraction` (1 %) of the
  biggest pool writes no candle, price and volume. Measured per series: the USD series against the asset's biggest pool
  with a trusted asset (FOLKS/ALGO prices FOLKS but not ALGO), the pair series against the pair's biggest pool. The
  pool of the trade counts with its larger side, the yardstick with its smaller one - a one-sided CLAMM order is neither
  dust nor a market. Unmeasurable pools pass; a pool that could not be loaded passes only where no other pool exists. Only a
  program shared by 10+ pools sets a yardstick, else one fake contract (issue #59) could silence a major pair.

`OhlcUsdRepairService` rebuilds USD candles from pair candles, which know none of this, so it must never run without its
run-once marker (it is skipped when Redis is off, as in Algorand production).

Candles are not written in trade order (batches run side by side, trades of a new pool wait for it), so open and close go
by `openAt` / `closeAt` in the update script. A script error stops all candles and only logs: after changing it run
`OHLCRepositoryElasticTests` against a throwaway Elasticsearch.

How it was found: rebuild the candles from `api/trade` with the counter asset's own market price. Where the rebuilt
candle has the stored wick, the trade amounts are wrong (compare with the reserves `a`/`b` of the trade); where it has
not, the cached anchor price was wrong. Tests: `FixedOutputSwapRefundTests`, `StableSwapReservesFollowEventsTests`,
`OHLCRepositoryPoolDepthTests`.

## OHLC history: a chart asks for a number of bars (`countback`), not a time window

`GET /api/OHLC/history` takes the UDF parameter `countback`: the newest N bars that start
before `to` (exclusive), whatever `from` says, at most `OHLCService.MaxHistoryBars` (5000);
`/api/OHLC/config` says so with `supports_countback`. Without it the endpoint is the old time
window (`from`..`to` inclusive, oldest first - with more than 5000 bars in the window that is
the *oldest* 5000, so a client that wants the latest bars must send `countback`).

2026-11-28 (issue #45): the chart of VOTE/FOLKS on the DEX was empty although 386 daily bars
were stored. The TradingView library asks for ~330 bars and derived a window of
"330 x resolution"; a pair that trades in 10-15 % of its 15 minute slots has 36 bars there, so
the library asked for the rest, again and again: **60 history requests in 6 seconds for one
chart load**, then the anonymous rate limit (60/min at the time) answered 429 and the widget showed
"No data here". Dense series (anything against ALGO, the USD charts) fill the first window,
which is why only cross pairs broke. The pair series itself was always stored: every trade
writes the `-asset-` candles of its pair (`OHLCRepository.GetIntervalBuckets`), whatever the
two assets are.

Rules: the request / response of the endpoint are pure functions
(`OHLCService.BuildHistoryRequest`, `BuildHistoryResponse`, `ResolveHistorySeries`), tested in
`OhlcHistoryCountbackTests` (in the `ci.yml` filter). A countback request sorts newest first
and must never get a lower time bound. For such a request "no_data" means "the history ends
here" and the chart stops asking, so a search that failed answers "error"
(`FailedSearchResponse`; only a missing index is no data) - a time window request keeps its
old "no_data". Before raising or dropping the anonymous rate limit
because "the chart needs it", count the chart's requests - one load should be a handful.

## TVL OHLC ticks are stamped with the compute time, never the pair's `LastUpdated`

`AggregatedPoolRepository.RecomputeSingleAssetAsync` writes a TVL tick to
`TvlOhlcRepository` (ES `tvlohlc` + SignalR) whenever an asset's real TVL
changes, and the tick timestamp must be `DateTimeOffset.UtcNow` - NOT the
`asOf` argument, which is the triggering pair's `LastUpdated` (its last trade,
possibly months old). ALGO and the USD reference asset are in the `affected`
set of EVERY aggregated-pool update and `VolumeUpdateBackgroundService`'s
periodic full sweep re-stores every pair, so stamping with `asOf` wrote today's
ALGO/USDC TVL into historical hourly buckets and made the 7d "Real TVL"
sparkline stripy (ES high/low only ever widen). `TvlOhlcRepository` enforces
the contract itself (`IsLiveTickTimestamp`: within a few minutes of now, else
the tick is dropped with a warning). Regression tests:
`AggregatedPoolTvlTickTimestampTests`, `TvlOhlcRepositoryTests`.

## TVL excludes dust pools (< 0.5% of the asset's biggest pair)

`RecomputeSingleAssetAsync` collects per-pair (real, total) USD contributions
and `SumTvlExcludingDustPools` drops every pair whose trusted-side valuation (not total - a lopsided pool must not inflate the threshold) is below
`DustPoolTvlFraction` (0.5%) of the asset's biggest pair before summing - for
BOTH Real and Total TVL. `PoolsCount` still counts all pairs. Documented in
`AVMTradeReporter/doc/TVL_CALCULATION.md`; tests in
`AggregatedPoolDustPoolTvlTests`.

## Local production API access for live-data debugging

`../biatec-scan-web` has `arc14`/`arc76`/`algosdk` in `package.json` (used
by `src/services/authService.ts`). To mint a throwaway ARC-14 token from a
shell and hit authed production endpoints (`api/asset`, `api/pool`,
`api/trade`, ...) without a browser: write a small ESM script that imports
`generateAlgorandAccount` (arc76, any session string), builds a tx via
`makeArc14TxWithSuggestedParams("BiatecScan#ARC14", addr, params)` with
`genesisID: "mainnet-v1.0"` / `genesisHash: "wGHE2Pwdvd7S12BL5FaOP20EGYesN73ktiC1qzkkit8="`
(base64-decoded), sign it, and pass through `makeArc14AuthHeader`. Run it
from inside `biatec-scan-web/` (or anywhere with those packages installed)
so Node resolves the packages - it fails with `ERR_MODULE_NOT_FOUND` from
other directories. `GET /api/OHLC/*` and `GET /api/OHLC/history` need no
auth at all (see `AVMTradeReporterTests/Diagnostics/*LiveConsistencyTests.cs`
for existing unauthenticated live-data acceptance checks in this style).

## Asset-level volume must equal the sum of its pools' volumes - no /2 "just in case"

Two different services independently compute USD trading volume, at two
different granularities, both from the `trades` index's `ValueUSD` field
(the single combined value of a trade - see `TradeReporterBackgroundService
.CombineSides`, not a per-leg half):

- `TradeQueryService.GetPoolVolumesAsync` — per **pool** (by `poolAddress`),
  credits each trade's full `ValueUSD` to that pool. Feeds `Pool.Volume1H/
  24H/7D`, shown on the pool details page.
- `TradeQueryService.GetAssetVolumeSumsAsync` (→ `GetAssetVolumeWindowsAsync`
  → `TopAssetsService.SyncAssetVolumeCountersAsync`) — per **asset** (terms
  aggregation on `AssetIdIn`/`AssetIdOut`), should likewise credit each
  trade's full `ValueUSD` to every asset it involves. Feeds
  `BiatecAsset.Volume1H/24H/7D`, shown on the Assets table and the Popular/
  Trending highlight cards.

These two must agree: an asset's total is the sum of its pools' individual
volumes, since every pool the asset trades in ultimately draws from the same
trade documents. 2026-08-14 incident: `GetAssetVolumeSumsAsync` divided every
asset's total by 2, on the mistaken belief it needed the same correction
`AggregatedPoolRepository`'s old (now-removed, see
`AggregatedPoolAssetVolumeConsistencyTests`) cache-summing code needed - that
code doubled because the aggregated-pool cache stores each pair twice, as
`(A,B)` and `(B,A)`. `GetAssetVolumeSumsAsync` has no such double storage:
`AssetIdIn` and `AssetIdOut` are different fields holding different asset
ids for any given trade, so a given asset is bucketed by exactly *one* of
the two terms aggregations per trade. The `/2` silently halved every asset's
displayed volume against the honest number visible per-pool (reported as:
$VOTE showed $4k overview-wide while $VOTE/ALGO alone was $4k and $VOTE/USDC
was $2k - true total ≥ $6k). Fixed by extracting the bucket-merge into a
pure, unit-testable `TradeQueryService.MergeAssetVolumeBuckets` (no ES client
needed) and dropping the division. Regression tests:
`AVMTradeReporterTests/Services/AssetVolumeAggregationTests.cs`.

**Rule going forward**: any "/2" or similar correction factor applied when
summing pool- or trade-derived figures must be justified by *that specific
data structure's* actual double-counting mechanism (e.g. the aggregated-pool
cache's dual-orientation storage) - never copied over "to be consistent"
into a different computation that sources from a different structure with
different storage semantics. When in doubt, check whether the asset-level
total equals the sum of the pool-level totals for a manually-picked real
asset.

## Adding [Authorize] to a controller: check the charting widget's dependency first

`../biatec-charting-widget` is a *separate*, unauthenticated browser client
(embedded as an iframe via `/charts` — see this frontend repo's
`assetChartUrl()`/`chartsBaseUrl` in `../biatec-scan-web/src/config/env.ts`)
with no ARC-14 signing capability: it can only call endpoints that stay
`[AllowAnonymous]`. It depends on `GET /api/asset` (asset id → ticker/symbol
resolution, `getAllSymbols()` in `biatec-charting-widget/src/datafeed.ts`)
in addition to the already-obviously-public `GET /api/OHLC/*` datafeed
endpoints and `GET /api/asset/image/{assetId}`.

2026-08-13 incident: the 2026-08-12 "secure remaining public endpoints"
commit added a controller-level `[Authorize]` to `AssetController` without
noticing the charting widget's dependency on `GET /api/asset`. Every mainnet
chart silently fell back to its hardcoded default symbol ("ALGORANDUSD")
with all-zero OHLC values, because `getAllSymbols()`'s anonymous fetch
started failing and `main.ts` swallows that error. Fixed by adding
`[AllowAnonymous]` back to `AssetController.GetAssets` specifically (not the
whole controller — future new actions there should default to authenticated
unless they have the same public/read-only justification). Regression test:
`AVMTradeReporterTests/Controllers/AssetControllerAuthorizationTests.cs`
(reflection-based — asserts the `[AllowAnonymous]` attribute is present,
rather than spinning up a full authenticated host).

**Rule going forward**: before adding `[Authorize]` to any controller/action
under `api/asset`, `api/OHLC`, or anything else the charting widget might
touch, grep `biatec-charting-widget/src/*.ts` for calls to that path first,
and update `doc/description.md`'s public-endpoint list either way.

## HA deploys: a new pod must be fully warm before it ever gets traffic

`Program.cs` blocks Kestrel's port bind on synchronously (`.Wait()`-ed)
loading every static in-memory cache: `AssetRepository.EnsureInitializedAsync`,
`PoolRepository.InitializeAsync` (which internally also drives
`AggregatedPoolRepository.InitializeFromExistingPoolsAsync`), and
`TradeReporterBackgroundService.StartAsync`. This is deliberate: the
readiness/liveness probes below are a bare `tcpSocket: {port: 8080}` check,
so "the port is open" is the *only* signal Kubernetes gets that this pod is
safe to receive traffic — there is no separate `/health/ready` HTTP endpoint.
That means **every** piece of state the API serves (asset prices/TVL/pool
counts/volumes, pool listings, aggregated pool pairs) must be fully computed
*before* `app.Run()` is reached, or a freshly-rolled pod will pass its
readiness check and start serving incomplete/zero data while the old pod
(which had it right) is already gone.

This exact bug happened once already (2026-08-13): `AggregatedPoolRepository
.InitializeFromExistingPoolsAsync` recomputed each asset's derived
PriceUSD/TVL_USD/PoolsCount/Volume figures from the pool cache, but did the
work in a fire-and-forget `_ = Task.Run(...)` instead of awaiting it. The
outer `poolRepository.InitializeAsync(...).Wait()` in `Program.cs` returned
(and Kestrel opened the port) long before that background task finished, so
a newly-deployed pod could look "ready", get real user traffic, and serve
stale/incomplete Assets-page numbers for however long the O(pairs²) recompute
took to catch up — with the previous, fully-warm pod already terminated.
Fixed by awaiting it inline as part of the blocking startup chain.

**Warm means ALL documents, not the first 10 000 (issue #53).** One
Elasticsearch search returns at most 10 000 hits (`index.max_result_window`),
and Algorand mainnet passed that with 12 232 pools: every start silently left
~2 200 pools out of listings, pairs, TVL and prices. A cache that loads a whole
index must read it with `Repository/ElasticIndexReader.ReadAllAsync` (a point in
time, `_shard_doc` order, `search_after`; it falls back to the old single search,
with a warning, only when the cluster cannot open a point in time). Never write
`.Size(10000)` to "load everything". `ElasticIndexReaderTests` pins the paging
and the pool load of a start against the real client.

**Rule going forward**: any new repository with a static in-memory cache
(the `AssetRepository` / `PoolRepository` / `AggregatedPoolRepository`
pattern) must have its full warmup — including any derived/computed fields,
not just the raw cache entries — awaited synchronously from `Program.cs`
before `app.Run()`. Never fork startup-critical population work into a
fire-and-forget `Task.Run`; if you need it off the request path, that's what
`IHostedService`/`BackgroundService` is for *after* the pod is already
serving traffic on data that's already correct, not for the initial load.
Same rule applies to any future readiness signal: as long as the k8s probes
stay TCP-only, "port open" must remain synonymous with "fully warm",
because there's no finer-grained HTTP health check to fall back on.

**Follow-up incident (2026-08-13, same day, commit `aaa7750` → broke the very
next Algorand mainnet promote): making that warmup awaited instead of
fire-and-forget turned a *correctness* bug into an *availability* one.**
`AggregatedPoolRepository.InitializeFromExistingPoolsAsync` called
`UpdateRelatedAssetsAsync` once per pool, and that method's last step
(`RefreshPoolHistoricalPricesAsync` today) rescanned the *entire* aggregated-
pool cache to refresh denormalized historical-price fields on every cached
pool — an O(pools) rescan repeated once per pool, i.e. O(pools²). While this
ran fire-and-forget in the background, nobody noticed. Once it became
startup-blocking, production's real pool count made it take longer than both
the `startupProbe` budget and `kubectl rollout status`'s default 10-minute
progress deadline — the promote workflow's "Roll out production deployments"
step failed with `deployment ... exceeded its progress deadline`, stuck at
"N old replicas are pending termination" the whole time (translation: the new
pod never became healthy; `maxUnavailable: 0` meant the old pod was never
touched, so this was a failed *deploy*, not an outage — but every retry would
fail identically until fixed). Voi's smaller pool count deployed fine in the
same run, which is why this didn't show up as a generic "the probes are
broken" symptom.

Fixed by splitting the per-pool-call path from the bulk-init path:
`RecomputeAssetStatsAsync` now takes an explicit list of asset ids and is
called once with the *small, fixed-size* "affected" set (updated pool's two
assets + ALGO + usdRef) from the live per-trade path
(`UpdateRelatedAssetsAsync`), or once with *every distinct asset in the whole
cache, deduplicated* from the bulk path (`RefreshAllAssetStatsAsync`, called
once total by `InitializeFromExistingPoolsAsync`, not once per pool). Same
for the historical-price cache rescan. Net effect: bulk startup is
O(pools + distinct assets), not O(pools²). Regression test:
`AVMTradeReporterTests/Repository/AggregatedPoolBulkInitPerformanceTests.cs`
(asserts `GetAssetAsync` call count during bulk init stays linear in pool
count using a counting `IAssetRepository`, via the new
`AggregatedPoolRepository.ResetForTests()` test-only cache-clear hook).

**Rule going forward**: any code path that runs once per pool/asset/trade
during *live* operation and is safe there (small, fixed fan-out) must not be
reused unmodified for *bulk* operations (startup, full resync) without first
checking whether it internally scans the whole cache/collection - that scan
is O(1) amortized over a stream of independent live events, but O(N) if
repeated once per item during a bulk load of N items. When adding a new bulk
path, prefer a dedicated method that does each expensive collection-wide scan
exactly once, the way `RefreshAllAssetStatsAsync`/`RefreshPoolHistoricalPricesAsync`
do.

**Second follow-up (2026-08-14): O(N) still wasn't fast enough on its own.**
Production has 3000+ pools. Even after fixing the O(pools²) bug above, a
*sequential* O(pools) loop - one ES write + two Redis calls + a hub-
subscription scan per pool, then later one asset recompute (1-3 ES OHLC
queries) per distinct asset - still added up to roughly ten minutes of pure
network round-trip latency (confirmed: production logs went silent for ~10
minutes right after "Updated volumes for 3394 pools", then the rollout timed
out again). Fixed by running both the per-pool store/publish loop
(`InitializeFromExistingPoolsAsync`) and the per-asset recompute loop
(`RecomputeAssetStatsAsync`'s non-priority tier, i.e. everything except
ALGO/usdRef) with `Parallel.ForEachAsync` at a bounded degree of parallelism
(`BulkInitDegreeOfParallelism = 32`) instead of a sequential `foreach`+`await`.
ALGO and usdRef are still resolved *sequentially first* (every other asset's
price can derive from theirs) before the rest fan out. This required
switching the shared `priceCache` from `Dictionary` to `ConcurrentDictionary`
since multiple asset recomputations now run concurrently.

Also bumped, on the same reasoning as above (production's real data volume,
not a bug in the probe config itself): `startupProbe.failureThreshold`
90→180 (~15 min budget) and added an explicit `progressDeadlineSeconds: 1200`
(20 min) on every API Deployment - `kubectl rollout status` (no `--timeout`
flag in the workflows) fails as soon as the Deployment's own
`progressDeadlineSeconds` condition fires, which defaults to 600s and was
the literal error message in both timeout incidents. If a future change
increases startup cost again (more pools, slower ES), raise these three
numbers together - `progressDeadlineSeconds` must always stay comfortably
above `startupProbe`'s own budget, which must stay above whatever the
bulk-warmup path actually takes end to end.

If bulk startup ever needs to be faster again: `BulkInitDegreeOfParallelism`
is the first knob to turn (raise it, watch ES/Redis load), before reaching
for a bigger algorithmic change.

## Asset icons: a failed lookup is a short-lived negative entry, never a cached icon

2026-12-04 (#47): ALGO and USDC had no icon on production. `/api/asset/image/{id}` served the
68-byte 1x1 placeholder from the images PV. A transient failure (client abort, Tinyman/Pera
429/5xx/timeout) had written the placeholder, and the cache-hit path served *any* cached file,
placeholder included, for the full 7-day refresh interval.

Rules (`Processors/Image/MainnetImageProcessor.cs`, docs/ICON_SHARING.md):
- Only a file passing `IsUsableImage` is an icon (trusted 7 days, then stale-while-revalidate):
  not a placeholder, and either a PNG by signature (no size floor) or any body >= 256 bytes (a
  superset of the old rule, so legacy JPEG/WebP bodies cached by older versions stay icons).
- A miss is cached by the providers' typed outcome: Failed → `Placeholder` (1 h), NoIcon →
  `MissingIconPlaceholder` (1 day), NotFound everywhere → nothing persisted (random ids) plus an
  in-memory 1-hour marker. A failed lookup where nothing confirmed the asset exists, for an id with
  no cache file, is only remembered in memory (1 h). Separate resolve budgets for new ids vs ids with a cache file.
- Resolution is single-flight per asset id on its own timeout, never on the request token: a
  disconnecting client stops waiting but can't cause a placeholder write. Any exception persists
  nothing. A process-wide `AssetImageResolvesPerMinute` budget bounds upstream work.
- On mainnet, don't call `IAssetRepository.GetAssetAsync` before a provider has found an icon:
  it persists a tombstone for every unknown id.
- A failed refresh of a stale real icon keeps serving it and backs off **in memory**. Never
  fake the mtime: a backed-off icon must stay "stale" so it keeps the short Cache-Control.
- Cache writes are temp-file (`.tmp/`, swept when the processor singleton is first created, i.e. on
  the first image request) + rename and never throw.

The same incident showed the image endpoint inside the 60/min anonymous rate-limit bucket (one
page embeds dozens of icons, so ~50 icon requests already got 429). It now has its own bucket
(`AppConfiguration:RateLimit:AssetImagePerMinute`; partition logic in
`Middleware/ApiRateLimitPartitioner.cs`). The Hetzner LB path does **not** preserve the client
IP (verified 2026-12-04 via `/api/diagnostics/client-ip`: every caller resolves to the LB/node
address `188.34.137.167`), so every per-IP bucket is site-wide. Anonymous (600) and image (20000)
defaults are interim values sized for that. Once proxy protocol (docs/CLIENT_IP.md) is in place,
re-verify and lower them. Note: an earlier test via the web-fetch tool proved nothing - it egresses
from the same IP as the local machine.

## Kubernetes rollout config (all `k8s/*/deployment-api*.yaml`)

Every API Deployment (`k8s/main/deployment-api.yaml`,
`k8s/main/deployment2-api.yaml`, `k8s/stage/deployment-api-stage.yaml`,
`k8s/voi/deployment-api-voi.yaml`) runs `replicas: 1` and must keep this
shape, fixed 2026-08-13 after a report that mainnet deploys were visibly
dropping/serving-stale data:

- `strategy.rollingUpdate: {maxUnavailable: 0, maxSurge: 1}` +
  `minReadySeconds: 15` — a deploy surges a second pod running the new
  image and only kills the old one once the new one has been continuously
  Ready for 15s. Never remove this or let it default (the bare Deployment
  default is the same numbers, but leave it explicit — it's load-bearing
  for "nobody notices a deploy").
- `startupProbe` (tcpSocket, generous `failureThreshold` ~180 at 5s
  intervals ≈ 15 minutes) must exist on every API container, and the
  Deployment needs an explicit `progressDeadlineSeconds` (1200 = 20 min)
  comfortably above that budget — `kubectl rollout status` in the deploy
  workflows has no `--timeout` of its own and just relays this condition.
  `readinessProbe`/`livenessProbe` share the pod's only real signal (the
  TCP port), so without a `startupProbe` a slow-but-legitimate warmup
  (many pools, cold ES) can get killed mid-startup by the liveness probe's
  short `failureThreshold`, producing an endless restart loop that never
  finishes preloading. A `startupProbe` suppresses liveness/readiness
  until it passes once, however long that takes.
- `livenessProbe.terminationGracePeriodSeconds` must stay reasonable
  (30s, not the old `1s`) — a liveness failure should give in-flight
  requests/SignalR connections a real chance to drain, not an instant
  SIGKILL.

If you add a new production/stage/voi API deployment manifest, copy this
probe/strategy shape rather than the historical bare
`readinessProbe.tcpSocket` + `initialDelaySeconds` pattern.

## Backend counterpart repo

`../biatec-scan-web` is the Vue 3 frontend that consumes this API. See
its `CLAUDE.md` for the cross-repo workflow (backend change → stage deploy →
regenerate typed client → frontend change).

## A pool is only ever stored under its own escrow address (`PoolAddressValidator`)

Pools are keyed by `PoolAddress` everywhere (cache, Redis, Elasticsearch id, aggregated
pairs). A pool stored under any other key is a second copy of that pool and counts its
reserves again in the pair. Until 2026-12-17 `GET /api/pool/reload` handed its `poolAddress`
query parameter to `IPoolProcessor.LoadPoolAsync`, which stored the application's state under
whatever string it got; mainnet had six such records (`FAKEPOOLWRITE1`, `a/b`, `../../x`, ...,
issue #50). `[Authorize]` does not help: any self-signed ARC-14 session passes it, so every
query parameter of every endpoint is anonymous input.

The rules, each deliberately simple - three review rounds of cleverer variants (replacing a
wrong record from an event, reloading pools the cache does not hold, removing load locks)
each opened a new hole and were taken out again:

- **Every `LoadPoolAsync` starts with `PoolAddressValidator.EnsureValid`** - before any algod
  read or repository lookup. Biatec and Pact pools are applications: the address must be
  `Address.ForApplication(appId)`. A Tiny pool is a logic signature account, so its address
  is only checked for format (valid address, canonical spelling) - but its application must be
  a Tinyman validator of this network (see the Tiny rule below). A new pool processor needs
  the same first line.
- **The reload endpoint only refreshes a pool the cache already holds, with the application id
  it is stored with** (404 otherwise), through a protocol the pool can be
  (`PoolController.MayReloadAs`: its own, or the Tiny / Pact corrections the periodic refresh
  makes; a pool labelled `Scam` is never reloaded). An API call never creates a pool - the
  indexer does, from chain events; otherwise anyone could add a look-alike contract to a pair
  without even a transaction. (A real pool missing from a pod's cache is issue #53, not a
  reason to open this.)
- **An event is an event of a pool only if it is of that pool's application.** The swap /
  liquidity processors are selected by the first application argument and several take the
  pool address from the receiver of the deposit, so `[pay -> real pool][call of my own app
  with a swap selector]` yields a "trade" of a foreign application at a real pool's address.
  `TransactionProcessor.IsEventOfItsPool` drops such an event before it is registered -
  for the indexer and for the gossip previews alike, so it is never priced, indexed,
  broadcast or charted: a Biatec / Pact event whose address is not the called application's,
  a Tiny event of an application that is not a Tinyman validator, and any event at the
  address of a known, consistent pool of another application (a cache lookup, no round
  trip). Behind it, `PoolRepository.AcceptEventForPool`
  never applies an event to a pool of another application.
  Checked against 9 000 mainnet trades and 3 000 liquidity events: the event's application
  id always equals the pool's.
- **A start removes loaded records that cannot be a pool**
  (`PoolRepository.PurgeInvalidPoolsAsync`: cache, Redis, Elasticsearch), before volumes and
  aggregated pairs are derived: a key that is not an address at all, and a record of an
  application protocol under a valid address that is not the application's. The latter holds
  the state of that application under a foreign address - a copy of its pool; no event is
  applied to it and no processor refreshes it, so it would keep stale reserves in a pair for
  good. If the address is a real Tiny pool, its next event registers it properly. One
  exception: algod shows Tiny pool state of the address in that application - a real Tiny
  pool with the wrong label (the label of a stored pool is not evidence), kept and corrected
  by its events and the refresh. Without an answer from algod the record is kept: removed
  only on evidence. No event rewrites or evicts a record.
  The start waits for the purge, so it is bounded: the algod reads run 8 at a time, 5 s each,
  30 s in all (a record not judged in time is kept and checked at the next start), and the
  stores are cleaned in batches of 500. When Redis supplied the pools, the Elasticsearch
  documents are checked too (ids and three fields only) - otherwise junk only Elasticsearch
  holds would survive every start and stay searchable.
- **Never build a store command from a stored key without thinking what else it can name.**
  The purge deletes from Elasticsearch with a delete-by-query on `ids`: the client leaves
  the document id `..` unescaped, and `DELETE /pools/_doc/..` is `DELETE /pools/` - the whole
  index. In Redis a record is `{prefix}{key}` and the list of keys is the set
  `{prefix}index`: the key `index` is that set, and the purge never deletes it. (A record
  stored under `index` had replaced the set by a string. Such an index is not deleted - while
  it is a string, other pods' `SADD` fails instead of starting a set with a few members that
  the next start would take for the list. The pools are loaded by key scan and the set is
  built under a temporary key and `RENAME`d over the index: `RebuildRedisIndexAsync`. A
  healthy index is only ever added to, `SUNIONSTORE` - it may list pools this pod did not
  load, and replacing it would make the next start load a fraction.)
- **`PoolRepository` is one instance** (`Program.cs`: `IPoolRepository` resolves the concrete
  singleton). Two registrations meant two instances, and the second ran the whole
  initialisation - reload, purge, algod checks - on the first trade it stored.
- **A Tiny pool is a pool of a Tinyman validator, nothing else** (issue #52,
  `TinymanValidators`). The Tiny processors read the reserves from the local delta of
  whatever application was called with `swap`, so `[pay -> X][call of my own app with
  "swap"]`, X opted into it with Tiny-shaped local state, registered a "Tiny" pool with
  made-up assets and reserves. Only the validator writes its local state and only real pools
  opt in, so the application id is the proof. The list is per network, by
  `AppConfiguration.GenesisId` (every official version, checked on chain - mainnet v2
  1002541853, v1.1 552635992, v1.0 350338509; testnet v2 148607000, v1.1 62368684, v1.0
  21580889; Voi none); `AppConfiguration.TinymanValidatorAppIds` ADDS to those defaults, it
  can never drop one. `Program.cs` configures it before anything loads a pool and prints it.
  `PoolAddressValidator.GetViolation` refuses other applications, so the events, the
  processor, the reload endpoint and the CoinGecko unknown-pool loader (which skips such a
  Tiny event before its per-application attempts bookkeeping) all follow it.
- **Stored Tiny records are not judged by the validator list at start; five known ones are
  removed** (issue #61, `KnownNonPools`, applied in `PurgeInvalidPoolsAsync`). #52 stops new
  ones at ingest, so the stored ones were a closed set: on 2026-12-20 mainnet had 1
  (OGB5PTID..., the escrow of the lending-pool router 1385499515, whose frozen reserves were
  nearly the whole liquidity of its pair), testnet 4 (of 771952088, a copy of the validator
  program by another creator), Voi 0. The list matches address AND application id, checked on
  chain by hand. Don't replace it by a rule that judges unknown records at start: 11 review
  rounds of one (PR #60) kept finding ways to delete a real pool. A new network with Tinyman
  needs its validator ids configured first, or every Tiny pool of it is refused at ingest.
- Not covered: a look-alike Pact or Biatec contract. Its escrow is its own application
  address, so the address check passes; only the scam rating stands against those (issue #59).

Tests: `AVMTradeReporterTests/Security/PoolAddressValidationTests.cs` (in the `ci.yml` filter).

## Pool scam rating (`Pool.ScamRating`, 0..100)

Every pool write funnels through `PoolRepository.StorePoolAsync`, which calls
`IScamRatingService.ApplyAsync` before the pool reaches any cache/store/hub:

- `ScamRatingConfiguration.KnownScamPools` (app id -> rating) wins outright;
  100 = known scammer pool. Mainnet default lists 3680724745, a fake "Biatec
  CLAMM" pool (copies the CLAMM global-state layout and points `bc` at the
  real config app 3074197827, but runs a foreign 470-byte approval program
  and is not registered in the Biatec pool provider).
- Otherwise the approval program hash is looked up in the ARC-56 registry
  (`Arc56RegistryClient`, `https://scholtz.github.io/ARC56Registry/approval-programs/<h[:3]>/<h>.txt`);
  a 404 adds `UnregisteredContractPoints` (5). A registry outage / unknown
  answer adds nothing - never penalise on missing evidence.
- `ScamRatingPolicy.Enforce`: rating > 80 forces A/B (and AF/BF,
  StableA/StableB) to 0 so the pool contributes no TVL/price/depth anywhere,
  and re-labels the pool `DEXProtocol.Scam`. That label is sticky:
  `UpdatePoolFromTrade`/`UpdatePoolFromLiquidity` skip the protocol rewrite
  when `ScamRatingPolicy.IsProtocolLocked`, and any pool-processor refresh
  that flips it back to Biatec/Pact/Tiny is undone again in `StorePoolAsync`
  (`ScamPoolProtocolStickinessTests.cs`).

Tests: `AVMTradeReporterTests/Services/ScamRating/*` (pure policy, mocked
registry HTTP, plus `[Category("Live")]` checks of the real CLAMM hash and
the fake pool against the public registry + mainnet algod).

## GeckoTerminal / CoinGecko integration (`/api/coingecko/*`)

`CoinGeckoController` + `Services/CoinGecko/*` implement the "GeckoTerminal Integration API
Standards v0.1" (`latest-block`, `asset`, `pair`, `events`) for the **Biatec DEX only**
(`CoinGecko.Protocols`; Pact/Tiny pools in the same index belong to other DEXes). Anonymous on
purpose (CoinGecko's indexer cannot sign ARC-14). Rules that are easy to break:

- **`latest-block` is `IIndexedBlockTracker`'s watermark, never `Indexer.Round`.** Blocks are
  processed concurrently (`BlockProcessing.MaxConcurrentTasks`), so `Indexer.Round` runs ahead of
  the blocks whose trades are actually stored; GeckoTerminal treats latest-block as "all events up
  to here exist" and would skip the rest for good. The watermark is the highest *contiguous*
  completed block, held back `LatestBlockVisibilityDelaySeconds` for the Elasticsearch refresh and
  mirrored to Redis for other replicas. Documents are batched **per block** (`PendingBlockBatches`):
  a block counts only once its own documents were acknowledged; a failed store keeps the batch
  for the next flush. A block whose processing threw is closed as is and completes with the next
  successful flush (its registered documents go out with it).
- **`/events` must never truncate or emit an invalid event** (GeckoTerminal halts indexing on a bad
  event). Page-full ranges are bisected on `blockId`, not paginated; oversize ranges are a 400;
  unmappable events (unknown pool, zero amount, asset mismatch) are skipped + logged. Query only
  `blockId`/state/protocol and sort only by `blockId` - `txId` is a *text* field in the old
  production `trades` index.
- `(txnIndex, eventIndex)` must be unique per block: `Trade/Liquidity.TxnIndex/EventIndex` are
  stamped by `TransactionProcessor` (`EventPosition`); older documents get a deterministic synthetic
  position (`CoinGeckoEventOrdering`).
- Biatec pool reserves (`Trade.A/B`) are 1e9-scaled whatever the asset decimals; swap/liquidity
  amounts are base units of their asset. `priceNative` = asset1 per asset0; asset0/asset1 = pool
  asset A/B (immutable on-chain order).
- **Known limits (deliberate, same data the website has):** a block that algod cannot return
  within 4 quick attempts is retried in the background for 30 minutes (`RecoverLostBlockAsync`,
  the watermark and `StoredThrough` wait for it, so a restart re-processes it too) and only then
  given up; a transaction whose processing still throws after 3 attempts (`ProcessBlock`
  returns the failed positions and re-processes only those; idempotent), is lost for the indexer
  itself, so the block still counts as processed - freezing `latest-block` for ever would be worse
  than that gap (a block without a known timestamp is covered but never advertised).
  `Indexer.Round` is persisted when a block task *starts*, so after a crash it may sit above
  blocks that were never stored: the indexer therefore also persists `Indexer.StoredThrough`
  (the contiguous completed watermark, written with every increment and on graceful shutdown)
  and on startup **rewinds** `Round` to `StoredThrough + 1` - or to the Redis mirror + 1 when that
  is higher, it is written only after contiguous completion (`ResolveStartupSeed`; stores are
  idempotent upserts, so a replay only briefly double-counts pool volume until the next
  recompute and re-publishes those trades to the hub). The Redis mirror may only *raise* the
  persisted `StoredThrough`, never replace it: a deliberate forward jump of `Round` clears
  `StoredThrough` and is then respected whatever the mirror says. A seed without `StoredThrough`
  is *unverified*: advertised, but neither mirrored nor persisted until this run completed a
  block; a seed whose block header cannot be read is covered but not advertised. A pool that
  has stored events but is missing from the pool cache is loaded from chain and registered on
  demand (`TryRegisterUnknownPoolAsync`, `UnknownPoolLoadAttempts`). Single-sided join/exit
  events (one reserve absent from the state delta, stored as 0) are not reported - the live pool
  cache is not "the reserve before the event" under concurrent block processing, so it cannot
  fill the gap; swaps carry authoritative reserves. A published pool whose asset decimals cannot be read stays
  *transient* (503 for ranges touching it) until they resolve - the assets of a live pool exist;
  only a destroyed-asset tombstone (`IAssetRepository.IsDeletedAsync`) excludes a pool for good.
  `Protocols` is not pre-filled (config binding appends to a default list) - use
  `PublishedProtocols`.
- **A hung block task restarts the pod (`IndexerStallMonitor` + `indexer-stall` health check).** The
  watermark and `StoredThrough` wait for every block, so one block task that never returns (an
  await that never completes) freezes `latest-block` for ever without a log line, and once every
  `MaxConcurrentTasks` slot plus the synchronous path hang, the fetch loop stops too. 2026-11
  mainnet incident (reconstructed from the indexer document - `StoredThrough` frozen at a block of
  11-07, `Round` at a block of 11-11 - the old pod's log was gone, so the hanging await itself is
  unknown): first hang 11-07, loop dead 11-11, pod "healthy" throughout; the next deploy
  rewound 108 826 blocks and the post-promote smoke test failed on a stale `latest-block` while it
  replayed (hours - not a reason to roll back, the rollback replays the same range). A block in
  flight (or a silent fetch loop) for more than `BlockProcessing.StallRestartMinutes` (30, 0 = off)
  now makes `/health` unhealthy; the liveness restart resumes at `StoredThrough + 1`, i.e. the hung
  block. Never "fix" a hang by completing the block anyway (that is silent data loss), and keep
  the threshold above the worst legitimate block (4 fetch attempts x every algod's HTTP timeout);
  the bounded lost-block retry (`RecoverLostBlockAsync`) is deliberately not counted while it waits.
- More deliberate limits: stores report per document (`StoreResult`); a document Elasticsearch
  rejects is retried on the next flushes `PendingBlockBatches.DefaultMaxRejections` (3) times, then
  dropped (logged, the block completes without it), while an *unreachable* Elasticsearch keeps
  every batch pending indefinitely - the watermark waits (re-sends pass `publish: false`, so the
  live feed sees a document once - `FirstSend.Split`, also used by the gossip preview buffer, whose
  TxPool previews are create-only bulk ops so a late re-send never overwrites a confirmed
  document; a graceful stop cancels only the fetch loop and lets in-flight blocks finish on
  `_processingCts`); the backlog is re-tried every 10 s in 2000-document slices and
  the loop stops fetching at `MaxPendingBlocks` = 500 waiting blocks); a forward jump of `Round`
  is done with `CoinGecko.ClearStoredThroughOnStartup` for one start; an indexer document without
  `StoredThrough` re-processes the last `MaxConcurrentTasks` blocks just in case. Follow-up (#23):
  persisting the resume point as the contiguous watermark itself would make `StoredThrough`, the
  mirror rules and the flag unnecessary - `Indexer.Round` is read by other tooling, so not done
  here; `metadata.fees*In` uses the pool's *current* LP fee; synthetic
  positions of documents indexed before `TxnIndex` existed are deterministic per block but not
  chronological; the Redis latest-block mirror never lowers a higher value (delete the key after
  an intentional re-index); uncached `/events` ranges are built at most
  `MaxConcurrentEventQueries` at a time and an event of a pool the cache has never heard of is
  held back (503) for `UnknownPoolGraceSeconds` so a brand new pool's first events are not lost;
  an **empty** pair snapshot (pool cache not initialised on this pod) makes every pair lookup
  transient so a range is never cached as "no events". The snapshot is warmed from `Program.cs`
  before the port opens (`ICoinGeckoService.WarmUpAsync`); a forced refresh for an unknown id only
  re-reads the in-memory pool cache (unresolved pools retry algod on the regular cadence only,
  tracked separately as `FullRefreshAt` so steady probing cannot postpone it); an expired snapshot
  is served stale while one background rebuild runs (only the first build and "unknown id"
  lookups wait for it). A single block with 10 000+ events is a deterministic 400 (cannot be
  served by one query); the events cache key carries the protocol list.
