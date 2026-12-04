using Algorand.Gossip;
using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Repository;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace AVMTradeReporter.Processors.Image
{
    /// <summary>
    /// Result of <see cref="MainnetImageProcessor.GetImageAsync"/>.
    /// </summary>
    /// <param name="Data">Icon bytes or <see cref="MainnetImageProcessor.Placeholder"/>.</param>
    /// <param name="IsIcon">True for a real icon, false for a placeholder.</param>
    /// <param name="IsStale">A cached icon past its refresh interval, served while a background refresh runs.</param>
    public readonly record struct AssetImageResult(byte[] Data, bool IsIcon, bool IsStale);

    /// <summary>
    /// Serves ASA icons from the on-disk cache (the shared images PV), resolving misses from Tinyman's ASA list and
    /// Pera's asset API on Algorand mainnet. See docs/ICON_SHARING.md. Cache freshness is the file's mtime:
    /// <list type="bullet">
    /// <item>real icon - fresh for <see cref="RefreshInterval"/>; once stale it keeps being served while a background
    /// refresh runs (stale-while-revalidate), and a failed refresh never replaces it.</item>
    /// <item><see cref="Placeholder"/> - transient miss (a provider failed: 429/5xx/timeout), retried after
    /// <see cref="NegativeCacheRetryInterval"/>.</item>
    /// <item><see cref="MissingIconPlaceholder"/> - confirmed miss (the asset exists, no provider has an icon),
    /// retried after <see cref="ConfirmedMissRetryInterval"/>.</item>
    /// <item>an id no provider knows (or an unknown asset on non-mainnet) - nothing is persisted; an in-memory
    /// marker suppresses re-resolving it for <see cref="UnknownIdRetryInterval"/>.</item>
    /// <item>a failed refresh of a stale icon (or a miss whose cache write failed) backs off in memory, so the icon
    /// keeps being reported stale (short HTTP cache headers) while the retry waits.</item>
    /// </list>
    /// </summary>
    public class MainnetImageProcessor
    {
        /// <summary>
        /// 1x1 transparent PNG (gray+alpha) returned when there's no icon. Persisted, it marks a TRANSIENT miss and is
        /// retried after <see cref="NegativeCacheRetryInterval"/>. Files written by older versions are all this one,
        /// so they get the short retry too - which is what heals the ALGO/USDC placeholders of AVMTradeReporter#47.
        /// </summary>
        public static readonly byte[] Placeholder = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

        /// <summary>
        /// 1x1 transparent PNG (RGBA), visually identical to <see cref="Placeholder"/>; persisted, it marks a CONFIRMED
        /// miss and is retried after <see cref="ConfirmedMissRetryInterval"/>.
        /// </summary>
        public static readonly byte[] MissingIconPlaceholder = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=");

        /// <summary>
        /// A cached icon older than this is re-resolved from source, so a once-bad icon (e.g. the Meld Gold /
        /// ASA.Gold ticker-collision mixup, see docs/ICON_SHARING.md) or a since-corrected upstream icon eventually
        /// self-heals without manual cache-file surgery.
        /// </summary>
        public static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);

        /// <summary>
        /// Retry interval of a transient miss (a provider failed), and back-off of a failed refresh of a stale real
        /// icon. Short, because caching such a failure for the full <see cref="RefreshInterval"/> is exactly what hid
        /// the ALGO and USDC icons on production for days (AVMTradeReporter#47).
        /// </summary>
        public static readonly TimeSpan NegativeCacheRetryInterval = TimeSpan.FromHours(1);

        /// <summary>
        /// Retry interval of a confirmed miss: the asset exists but no provider has an icon. Long enough that thousands
        /// of icon-less ASAs listed on the Assets/Pools pages don't turn into a steady stream of provider requests
        /// (which could get our egress IP throttled and break real icons), short enough that a newly added icon shows
        /// up within a day.
        /// </summary>
        public static readonly TimeSpan ConfirmedMissRetryInterval = TimeSpan.FromDays(1);

        /// <summary>
        /// How long an id no provider knows isn't re-resolved (in-memory only, nothing on disk).
        /// </summary>
        public static readonly TimeSpan UnknownIdRetryInterval = TimeSpan.FromHours(1);

        /// <summary>
        /// Cap of the in-memory retry markers. Well above what the new-id resolve budget can produce within one
        /// marker lifetime (300/min x 60 min), so a flood of random ids can't reset the markers of real assets.
        /// </summary>
        private const int MaxRetryMarkers = 100_000;

        /// <summary>
        /// Upper bound of one background resolution, so a hung upstream can't pin an in-flight entry. Longer than the
        /// worst case of the providers' own timeouts (Tinyman + Pera metadata + Pera logo, 20 s each), so a slow but
        /// answering upstream still completes; when it does fire, the miss is cached as transient (1 h).
        /// </summary>
        private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(90);

        /// <summary>
        /// How long a request without a usable cached icon waits for the resolution before it's answered with a
        /// (short-lived) placeholder while the resolution continues in the background.
        /// </summary>
        public static readonly TimeSpan MaxResolutionWait = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Back-off after a found icon couldn't be written to the cache (full/read-only volume), so it isn't
        /// re-downloaded on every view. Short: the icon shows as a placeholder meanwhile.
        /// </summary>
        private static readonly TimeSpan CacheWriteFailureRetryInterval = TimeSpan.FromMinutes(10);

        /// <summary>Smallest structurally valid PNG (signature + IHDR + IDAT + IEND chunks).</summary>
        private const int MinPngBytes = 67;

        /// <summary>
        /// Size from which a non-PNG body is still accepted as an icon - the acceptance rule of earlier versions.
        /// Tinyman's loader only ever checked the image/png content type, never the bytes, so the cache holds icons
        /// that are really JPEG/WebP bodies; browsers sniff the format and show them fine, and they must not be
        /// reclassified as misses and replaced by a placeholder.
        /// </summary>
        private const int MinLegacyIconBytes = 256;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// A real icon: not one of our placeholders, and either a PNG by signature (no size floor: a flat logo can
        /// legitimately be a ~150-byte PNG) or at least <see cref="MinLegacyIconBytes"/> (see there). Provider bodies
        /// are already filtered (Tinyman: image/png content type; Pera: PNG signature), so an error page can't get
        /// here.
        /// </summary>
        public static bool IsUsableImage(byte[] data)
        {
            if (IsPlaceholder(data))
            {
                return false;
            }
            // A superset of the old acceptance rule (>= 256 bytes), so nothing an older version served as an icon is
            // reclassified as a miss and replaced by a placeholder; plus small PNGs the old rule wrongly rejected.
            return (data.Length >= MinPngBytes && data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
                || data.Length >= MinLegacyIconBytes;
        }

        private static bool IsPlaceholder(byte[] data) =>
            data.AsSpan().SequenceEqual(Placeholder) || data.AsSpan().SequenceEqual(MissingIconPlaceholder);

        private readonly IAssetRepository _assetRepository;
        private readonly AppConfiguration _config;
        private readonly ILogger _logger;
        private readonly IReadOnlyList<IAssetImageSource> _mainnetSources;
        private readonly string _imagesRoot;
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Single-flight: one upstream resolution per asset id at a time, shared by every request that needs it
        /// (keyed per id, so a slow asset never blocks another one).
        /// </summary>
        private readonly ConcurrentDictionary<ulong, Lazy<Task<byte[]>>> _inFlight = new();

        /// <summary>
        /// Process-wide budgets of upstream resolutions per minute. They bound what a client walking random ids can
        /// make us do - provider requests, asset lookups, files on the volume - regardless of how the per-IP rate
        /// limit buckets look behind the load balancer. Over budget, the request gets the cached icon or a placeholder
        /// and nothing is persisted. Two separate budgets: refreshing ids that already have a cache file (real icons,
        /// expired misses - e.g. the ALGO/USDC placeholders of #47) can't be starved by never-seen ids, because random
        /// unknown ids never get a cache file.
        /// </summary>
        private readonly RateLimiter _newIdResolveBudget;
        private readonly RateLimiter _cachedIdRefreshBudget;

        /// <summary>
        /// "Don't resolve before" per asset id: unknown ids, unconfirmed failures, and failed refreshes of stale
        /// icons. In memory (per pod), so a stale icon's mtime is never faked into looking fresh.
        /// </summary>
        private readonly ExpiringMarkers _retryNotBefore = new(MaxRetryMarkers);

        /// <param name="assetRepository">Asset lookup, used for the unit-name (ticker) cache.</param>
        /// <param name="config">App configuration: network, <see cref="RateLimitConfiguration.AssetImageResolvesPerMinute"/>,
        /// <see cref="RateLimitConfiguration.AssetImageRefreshesPerMinute"/>.</param>
        /// <param name="logger">Optional logger for provider failures.</param>
        /// <param name="mainnetSources">Icon providers tried in order on Algorand mainnet. Defaults to Tinyman's ASA
        /// list, then Pera's asset API; tests inject fakes.</param>
        /// <param name="imagesRoot">Root of the on-disk cache (the shared images PV in k8s). Defaults to
        /// <c>{AppContext.BaseDirectory}/images</c>, which is where the volume is mounted (<c>/app/images</c>).</param>
        /// <param name="timeProvider">Clock used for cache-age decisions; defaults to the system clock.</param>
        public MainnetImageProcessor(
            IAssetRepository assetRepository,
            IOptions<AppConfiguration> config,
            ILogger<MainnetImageProcessor>? logger = null,
            IReadOnlyList<IAssetImageSource>? mainnetSources = null,
            string? imagesRoot = null,
            TimeProvider? timeProvider = null)
        {
            _assetRepository = assetRepository;
            _config = config.Value;
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            _mainnetSources = mainnetSources ?? new IAssetImageSource[]
            {
                new TinymanAsaListImageLoader(_logger),
                new PeraImageLoader(_logger),
            };
            _imagesRoot = imagesRoot ?? Path.Combine(AppContext.BaseDirectory, "images");
            _timeProvider = timeProvider ?? TimeProvider.System;
            var limits = _config.RateLimit ?? new RateLimitConfiguration();
            _newIdResolveBudget = PerMinute(limits.AssetImageResolvesPerMinute);
            _cachedIdRefreshBudget = PerMinute(limits.AssetImageRefreshesPerMinute);
            // orphans of a pod killed between temp write and rename (runs when the singleton is first resolved)
            ByIdLoader.SweepTempFiles(TimeSpan.FromHours(1));
            ByUnitNameLoader.SweepTempFiles(TimeSpan.FromHours(1));
        }

        private static RateLimiter PerMinute(int permits) => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, permits),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });

        private bool IsMainnet => _config.GossipDiscovery.Network == GossipNetwork.AlgorandMainNet;

        /// <summary>
        /// Per-network subfolder for the id-keyed cache. Kept separate per network because
        /// Algorand mainnet and testnet (and other AVM networks) use independent asset id
        /// numbering spaces, so the same numeric id can mean two unrelated assets.
        /// </summary>
        private string NetworkFolder => _config.GossipDiscovery.Network switch
        {
            GossipNetwork.AlgorandMainNet => "mainnet-v1.0",
            GossipNetwork.AlgorandTestNet => "testnet-v1.0",
            var n => n.ToString().ToLowerInvariant(),
        };

        private FilesystemImageLoader ByIdLoader => new(Path.Combine(_imagesRoot, NetworkFolder));

        private FilesystemImageLoader ByUnitNameLoader => new(Path.Combine(_imagesRoot, "by-unitname"));

        private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

        private bool IsBackedOff(ulong assetId) => _retryNotBefore.IsActive(assetId, UtcNow);

        private void BackOff(ulong assetId, TimeSpan retryIn)
        {
            var now = UtcNow;
            _retryNotBefore.Set(assetId, now + retryIn, now);
        }

        private enum CachedKind { None, Icon, TransientMiss, ConfirmedMiss }

        private readonly record struct CacheEntry(byte[] Data, CachedKind Kind, DateTime? LastWriteUtc, bool IsFresh)
        {
            public bool IsIcon => Kind == CachedKind.Icon;
            /// <summary>What to serve for this entry: the icon, or a placeholder for any kind of miss.</summary>
            public byte[] Response => IsIcon ? Data : Placeholder;
        }

        private async Task<CacheEntry> ReadCacheAsync(FilesystemImageLoader byIdLoader, string fsPath, CancellationToken cancellationToken)
        {
            var data = await byIdLoader.LoadImageAsync(fsPath, cancellationToken);
            if (data.Length == 0)
            {
                return new CacheEntry(data, CachedKind.None, null, false);
            }
            var kind = IsUsableImage(data) ? CachedKind.Icon
                : data.AsSpan().SequenceEqual(MissingIconPlaceholder) ? CachedKind.ConfirmedMiss
                : CachedKind.TransientMiss; // the transient placeholder, or anything that isn't a valid icon
            var ttl = kind switch
            {
                CachedKind.Icon => RefreshInterval,
                CachedKind.ConfirmedMiss => ConfirmedMissRetryInterval,
                _ => NegativeCacheRetryInterval,
            };
            var lastWriteUtc = byIdLoader.GetLastWriteTimeUtc(fsPath);
            var age = lastWriteUtc.HasValue ? UtcNow - lastWriteUtc.Value : TimeSpan.Zero;
            return new CacheEntry(data, kind, lastWriteUtc, age <= ttl);
        }

        /// <summary>
        /// The image bytes for <paramref name="assetId"/> (an icon or <see cref="Placeholder"/>).
        /// </summary>
        public async Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken) =>
            (await GetImageAsync(assetId, cancellationToken)).Data;

        /// <summary>
        /// The image plus what the HTTP layer needs for caching headers: a stale icon (served while its refresh
        /// runs) or a placeholder must not be pinned in browsers / CDNs for a week.
        /// </summary>
        public async Task<AssetImageResult> GetImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            var cached = await ReadCacheAsync(ByIdLoader, $"{assetId}.png", cancellationToken);
            if (cached.IsFresh)
            {
                return new AssetImageResult(cached.Response, cached.IsIcon, IsStale: false);
            }
            if (IsBackedOff(assetId))
            {
                // a recent resolution of this id found nothing usable: serve what we have, retry later
                return new AssetImageResult(cached.Response, cached.IsIcon, IsStale: cached.IsIcon);
            }

            var resolution = GetOrStartResolution(assetId);
            if (cached.IsIcon)
            {
                // Stale-while-revalidate: serve the old-but-working icon now; the refresh replaces it on disk if it
                // finds a usable one.
                return new AssetImageResult(cached.Data, IsIcon: true, IsStale: true);
            }
            // The resolution runs on its own token: a client that disconnects stops waiting (and gets the
            // OperationCanceledException), but the lookup completes and its genuine result is cached for the next
            // request. A client abort can therefore never cause a placeholder write. Wait a few seconds - a healthy
            // upstream answers well within that, so a missing icon (e.g. the ALGO heal) appears on this very request -
            // but never let a slow upstream hold the <img> for the whole resolution timeout: answer with a
            // short-lived placeholder and let the resolution finish in the background.
            try
            {
                var data = await resolution.WaitAsync(MaxResolutionWait, _timeProvider, cancellationToken);
                return new AssetImageResult(data, IsUsableImage(data), IsStale: false);
            }
            catch (TimeoutException)
            {
                return new AssetImageResult(cached.Response, cached.IsIcon, IsStale: false);
            }
        }

        /// <summary>
        /// The in-flight resolution of <paramref name="assetId"/>, or a completed task if none is running. For
        /// tests and diagnostics (lets a caller wait for a stale-while-revalidate refresh to land).
        /// </summary>
        public Task WhenResolvedAsync(ulong assetId) =>
            _inFlight.TryGetValue(assetId, out var pending) ? pending.Value : Task.CompletedTask;

        private Task<byte[]> GetOrStartResolution(ulong assetId)
        {
            var created = new Lazy<Task<byte[]>>(() => ResolveGuardedAsync(assetId), LazyThreadSafetyMode.ExecutionAndPublication);
            var entry = _inFlight.GetOrAdd(assetId, created);
            var task = entry.Value;
            if (ReferenceEquals(entry, created))
            {
                _ = task.ContinueWith(
                    _ => _inFlight.TryRemove(new KeyValuePair<ulong, Lazy<Task<byte[]>>>(assetId, created)),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return task;
        }

        /// <summary>
        /// One resolution, never faulting: any failure (timeout, unexpected exception) serves the cached icon or a
        /// placeholder and persists nothing.
        /// </summary>
        private async Task<byte[]> ResolveGuardedAsync(ulong assetId)
        {
            await Task.Yield(); // never run provider I/O inline under GetOrAdd / Lazy
            var byIdLoader = ByIdLoader;
            var fsPath = $"{assetId}.png";
            var cached = new CacheEntry(Array.Empty<byte>(), CachedKind.None, null, false);
            using var timeout = new CancellationTokenSource(ResolveTimeout);
            try
            {
                // Another pod on the shared volume may have refreshed it meanwhile.
                cached = await ReadCacheAsync(byIdLoader, fsPath, timeout.Token);
                if (cached.IsFresh || IsBackedOff(assetId))
                {
                    // fresh, or a resolution that just finished backed this id off (race with the caller's check)
                    return cached.Response;
                }
                var budget = cached.Kind == CachedKind.None ? _newIdResolveBudget : _cachedIdRefreshBudget;
                using var permit = budget.AttemptAcquire();
                if (!permit.IsAcquired)
                {
                    _logger.LogDebug("Icon resolution budget exhausted; not resolving asset {AssetId} now", assetId);
                    return cached.Response;
                }
                return await ResolveAsync(assetId, byIdLoader, fsPath, cached, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // Upstream too slow even for the generous resolution timeout: a transient miss (1 h), so the next
                // requests don't each wait out another full timeout. Existence wasn't confirmed, so an id without a
                // cache file is only remembered in memory.
                _logger.LogWarning("Icon resolution for asset {AssetId} timed out after {Timeout}", assetId, ResolveTimeout);
                try
                {
                    return await RecordMissAsync(assetId, byIdLoader, fsPath, cached, MissKind.TransientUnconfirmed, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Recording the timed-out icon resolution for asset {AssetId} failed", assetId);
                    return cached.Response;
                }
            }
            catch (Exception ex)
            {
                // e.g. the asset repository throwing during an ES/algod outage: back off instead of hitting the failing
                // dependency again on the next request
                _logger.LogWarning(ex, "Icon resolution for asset {AssetId} failed; nothing cached, retrying after {RetryInterval}", assetId, NegativeCacheRetryInterval);
                BackOff(assetId, NegativeCacheRetryInterval);
                return cached.Response;
            }
        }

        /// <summary>
        /// <c>Transient</c>: a lookup failed, for an asset known to exist. <c>TransientUnconfirmed</c>: a lookup failed
        /// and nothing confirmed the asset exists (could be a random id). <c>Confirmed</c>: the asset exists, no icon.
        /// <c>Unknown</c>: nobody knows the id.
        /// </summary>
        private enum MissKind { Transient, TransientUnconfirmed, Confirmed, Unknown }

        /// <summary>
        /// Cache miss or expired entry: resolve from the providers (mainnet) or the unit-name cache (non-mainnet).
        /// </summary>
        private async Task<byte[]> ResolveAsync(ulong assetId, FilesystemImageLoader byIdLoader, string fsPath, CacheEntry cached, CancellationToken cancellationToken)
        {
            // Shared cache keyed by ASA unit name (ticker), stored on the images volume shared
            // between every network's deployment (see docs/ICON_SHARING.md). Populated by mainnet
            // resolutions below and consumed ONLY by non-mainnet deployments as a best-effort
            // fallback for a testnet asset with the same ticker as a real mainnet asset.
            //
            // Mainnet must NEVER read from this cache for its own lookups: distinct mainnet assets
            // can share a UnitName (e.g. "Meld Gold" and "ASA.Gold" both using a GOLD-style
            // ticker), and reading it back here would silently paint one real project's icon onto
            // an unrelated real project's asset. Mainnet identity must stay strictly asset-id-keyed
            // - see docs/ICON_SHARING.md.
            var byUnitNameLoader = ByUnitNameLoader;
            MissKind miss;

            if (IsMainnet)
            {
                // Providers first; the asset repository (which persists a tombstone for an id algod doesn't know)
                // is only consulted once a provider has proven the asset exists by returning its icon.
                var statuses = new List<AssetImageLookupStatus>(_mainnetSources.Count);
                foreach (var source in _mainnetSources)
                {
                    var lookup = await source.LoadImageAsync(assetId, cancellationToken);
                    // Replacing a regular-size icon needs the old size floor too: a provider's generic tiny "no logo"
                    // PNG or a cut-off body must never overwrite it. A first resolution, or the refresh of an icon that
                    // is itself small (a flat logo), accepts small PNGs.
                    if (lookup.Status == AssetImageLookupStatus.Found && IsUsableImage(lookup.Image)
                        && (!cached.IsIcon || lookup.Image.Length >= MinLegacyIconBytes || cached.Data.Length < MinLegacyIconBytes))
                    {
                        if (!await byIdLoader.SaveImageAsync(fsPath, lookup.Image))
                        {
                            // volume full/read-only: don't re-download this icon on every view
                            _logger.LogError("Caching the icon of asset {AssetId} failed (images volume full or read-only?)", assetId);
                            BackOff(assetId, CacheWriteFailureRetryInterval);
                        }
                        await ShareByUnitNameAsync(assetId, byUnitNameLoader, lookup.Image, cancellationToken);
                        return lookup.Image;
                    }
                    // a "found" body that isn't a usable PNG: the provider has no icon we can serve (it will keep
                    // answering the same), so it's a confirmed miss, not a transient one
                    statuses.Add(lookup.Status == AssetImageLookupStatus.Found ? AssetImageLookupStatus.NoIcon : lookup.Status);
                }
                var exists = statuses.Contains(AssetImageLookupStatus.NoIcon);
                miss = statuses.Contains(AssetImageLookupStatus.Failed)
                    ? (exists ? MissKind.Transient : MissKind.TransientUnconfirmed)
                    : exists ? MissKind.Confirmed
                    : MissKind.Unknown;
            }
            else
            {
                // Tinyman's ASA list and Pera's asset API only index Algorand mainnet - skip them on non-mainnet
                // deployments; the by-unitname cache (filled by the mainnet deployment) is the only source here.
                var asset = await _assetRepository.GetAssetAsync(assetId, cancellationToken);
                var unitNameKey = NormalizeUnitName(asset?.Params?.UnitName);
                if (unitNameKey != null)
                {
                    var sharedImage = await byUnitNameLoader.LoadImageAsync($"{unitNameKey}.png", cancellationToken);
                    if (IsUsableImage(sharedImage))
                    {
                        if (!await byIdLoader.SaveImageAsync(fsPath, sharedImage))
                        {
                            BackOff(assetId, CacheWriteFailureRetryInterval); // volume full/read-only
                        }
                        return sharedImage;
                    }
                }
                // The mainnet deployment may populate the ticker's shared icon at some point; a daily re-check is
                // plenty and keeps hundreds of icon-less assets from costing asset lookups every hour.
                // GetAssetAsync also returns null when the lookup itself failed (algod/ES hiccup); only an on-chain
                // tombstone means the id really doesn't exist.
                miss = asset != null ? MissKind.Confirmed
                    : await _assetRepository.IsDeletedAsync(assetId, cancellationToken) ? MissKind.Unknown
                    : MissKind.TransientUnconfirmed;
            }

            return await RecordMissAsync(assetId, byIdLoader, fsPath, cached, miss, cancellationToken);
        }

        /// <summary>
        /// Records a resolution that found no icon, according to the kind of miss.
        /// </summary>
        private async Task<byte[]> RecordMissAsync(ulong assetId, FilesystemImageLoader byIdLoader, string fsPath, CacheEntry cached, MissKind miss, CancellationToken cancellationToken)
        {
            // The single-flight only covers this process; another API pod sharing the images volume may have
            // written the file meanwhile. Never overwrite, back-date or delete what it wrote.
            if (byIdLoader.GetLastWriteTimeUtc(fsPath) != cached.LastWriteUtc)
            {
                var current = await ReadCacheAsync(byIdLoader, fsPath, cancellationToken);
                return current.Response;
            }

            if (cached.IsIcon)
            {
                // Refresh found nothing usable. Never let a failed refresh destroy a working icon - keep it, and back
                // off in memory so the next attempt happens after the retry interval instead of on every request. The
                // file's mtime is left alone, so the icon keeps being reported stale (short HTTP cache headers).
                var retryIn = miss is MissKind.Transient or MissKind.TransientUnconfirmed ? NegativeCacheRetryInterval : ConfirmedMissRetryInterval;
                BackOff(assetId, retryIn);
                return cached.Data;
            }

            switch (miss)
            {
                case MissKind.Unknown:
                    // No provider (or, off mainnet, the asset repository) knows this id: persist nothing, so walking
                    // random ids can't fill the volume, and drop a stale miss file (e.g. one written by an older
                    // version) so it isn't re-resolved on every request. The in-memory marker provides the back-off.
                    if (cached.Kind != CachedKind.None)
                    {
                        // narrow the race with another pod writing a real icon right now (check-then-act on a shared
                        // volume can't be fully atomic; worst case an icon is re-resolved on a later request)
                        var current = await byIdLoader.LoadImageAsync(fsPath, cancellationToken);
                        if (IsUsableImage(current))
                        {
                            return current;
                        }
                        byIdLoader.Delete(fsPath);
                    }
                    BackOff(assetId, UnknownIdRetryInterval);
                    return Placeholder;
                case MissKind.TransientUnconfirmed when cached.Kind == CachedKind.None:
                    // A failed lookup for an id never cached and not known to exist (e.g. a random id while a provider
                    // throttles us): remember it in memory only, so a flood of random ids can't create files that
                    // would later compete with real icons for the refresh budget.
                    BackOff(assetId, NegativeCacheRetryInterval);
                    return Placeholder;
                case MissKind.Confirmed:
                    if (!await byIdLoader.SaveImageAsync(fsPath, MissingIconPlaceholder))
                    {
                        BackOff(assetId, ConfirmedMissRetryInterval); // volume full/read-only: back off in memory
                    }
                    return Placeholder;
                default:
                    if (IsMainnet)
                    {
                        _logger.LogInformation("Icon lookup for asset {AssetId} failed upstream; retrying after {RetryInterval}", assetId, NegativeCacheRetryInterval);
                    }
                    if (!await byIdLoader.SaveImageAsync(fsPath, Placeholder))
                    {
                        BackOff(assetId, NegativeCacheRetryInterval); // volume full/read-only: back off in memory
                    }
                    return Placeholder;
            }
        }

        /// <summary>
        /// Best-effort: offers a freshly resolved mainnet icon to the by-unitname cache. A failure here (asset lookup
        /// against ES/Redis/algod, file error) must not cost the request the icon it already has.
        /// </summary>
        private async Task ShareByUnitNameAsync(ulong assetId, FilesystemImageLoader byUnitNameLoader, byte[] image, CancellationToken cancellationToken)
        {
            try
            {
                var asset = await _assetRepository.GetAssetAsync(assetId, cancellationToken);
                await SaveSharedUnitNameIfAbsentAsync(byUnitNameLoader, NormalizeUnitName(asset?.Params?.UnitName), image, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // includes a dependency's own timeout (TaskCanceledException) - only the resolution's token aborts
                _logger.LogWarning(ex, "Sharing the icon of asset {AssetId} by unit name failed", assetId);
            }
        }

        /// <summary>
        /// First-writer-wins: if two distinct mainnet assets share a UnitName (e.g. two different
        /// "GOLD"-ticker tokens), whichever resolves its icon first claims the shared slot and
        /// later ones don't overwrite it. Keeps the testnet-facing fallback stable instead of
        /// flip-flopping between two unrelated projects' icons on every re-resolution.
        /// </summary>
        private static async Task SaveSharedUnitNameIfAbsentAsync(FilesystemImageLoader byUnitNameLoader, string? unitNameKey, byte[] imageData, CancellationToken cancellationToken)
        {
            if (unitNameKey == null)
            {
                return;
            }

            var fileName = $"{unitNameKey}.png";
            var existing = await byUnitNameLoader.LoadImageAsync(fileName, cancellationToken);
            if (existing.Length == 0)
            {
                await byUnitNameLoader.SaveImageAsync(fileName, imageData);
            }
        }

        private static string? NormalizeUnitName(string? unitName)
        {
            if (string.IsNullOrWhiteSpace(unitName))
            {
                return null;
            }

            var cleaned = new string(unitName.Trim().ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')
                .ToArray());
            return cleaned.Length == 0 ? null : cleaned;
        }
    }
}
