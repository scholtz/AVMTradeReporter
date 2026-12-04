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
    /// Serves ASA icons from the on-disk cache (the shared images PV), resolving misses from Tinyman's ASA list and
    /// Pera's asset API on Algorand mainnet. See docs/ICON_SHARING.md. Cache freshness is the file's mtime:
    /// <list type="bullet">
    /// <item>real icon - fresh for <see cref="RefreshInterval"/>; once stale it keeps being served while a background
    /// refresh runs (stale-while-revalidate), and a failed refresh never replaces it.</item>
    /// <item><see cref="Placeholder"/> - transient miss (a provider failed: 429/5xx/timeout), retried after
    /// <see cref="NegativeCacheRetryInterval"/>.</item>
    /// <item><see cref="MissingIconPlaceholder"/> - confirmed miss (the asset exists, no provider has an icon),
    /// retried after <see cref="ConfirmedMissRetryInterval"/>.</item>
    /// <item>an id no provider knows (or an unknown asset on non-mainnet) - nothing is persisted.</item>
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
        /// Upper bound of one background resolution (all providers), so a hung upstream can't pin an in-flight entry.
        /// </summary>
        private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Smallest structurally valid PNG (signature + IHDR + IDAT + IEND chunks).</summary>
        private const int MinPngBytes = 67;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// A real icon: a PNG (every provider result and cached file is one - Tinyman serves image/png, Pera's logo is
        /// signature-checked) that isn't one of our placeholders. Deliberately no "plausible size" floor: a flat logo
        /// can legitimately be a ~150-byte PNG, and rejecting it would replace a real icon with a placeholder.
        /// </summary>
        public static bool IsUsableImage(byte[] data) =>
            data.Length >= MinPngBytes
            && data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature)
            && !IsPlaceholder(data);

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
        /// Process-wide budget of upstream resolutions per minute (cache misses / expiries). Bounds what a client
        /// walking random ids can make us do - provider requests, asset lookups, files on the volume - regardless of
        /// how the per-IP rate limit buckets look behind the load balancer. Over budget, the request gets the
        /// cached icon or a placeholder and nothing is persisted.
        /// </summary>
        private readonly RateLimiter _resolveBudget;

        /// <param name="assetRepository">Asset lookup, used for the unit-name (ticker) cache.</param>
        /// <param name="config">App configuration: network, <see cref="RateLimitConfiguration.AssetImageResolvesPerMinute"/>.</param>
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
            _resolveBudget = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, (_config.RateLimit ?? new RateLimitConfiguration()).AssetImageResolvesPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });
            ByIdLoader.SweepTempFiles(TimeSpan.FromHours(1));
        }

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
            var age = lastWriteUtc.HasValue ? _timeProvider.GetUtcNow().UtcDateTime - lastWriteUtc.Value : TimeSpan.Zero;
            return new CacheEntry(data, kind, lastWriteUtc, age <= ttl);
        }

        public async Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            var cached = await ReadCacheAsync(ByIdLoader, $"{assetId}.png", cancellationToken);
            if (cached.IsFresh)
            {
                return cached.Response;
            }

            var resolution = GetOrStartResolution(assetId);
            if (cached.IsIcon)
            {
                // Stale-while-revalidate: serve the old-but-working icon now; the refresh replaces it on disk if it
                // finds a usable one.
                return cached.Data;
            }
            // The resolution runs on its own token: a client that disconnects stops waiting (and gets the
            // OperationCanceledException), but the lookup completes and its genuine result is cached for the next
            // request. A client abort can therefore never cause a placeholder write.
            return await resolution.WaitAsync(cancellationToken);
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
                if (cached.IsFresh)
                {
                    return cached.Response;
                }
                using var permit = _resolveBudget.AttemptAcquire();
                if (!permit.IsAcquired)
                {
                    _logger.LogDebug("Icon resolution budget exhausted; not resolving asset {AssetId} now", assetId);
                    return cached.Response;
                }
                return await ResolveAsync(assetId, byIdLoader, fsPath, cached, timeout.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Icon resolution for asset {AssetId} failed; nothing cached", assetId);
                return cached.Response;
            }
        }

        private enum MissKind { Transient, Confirmed, Unknown }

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
            var byUnitNameLoader = new FilesystemImageLoader(Path.Combine(_imagesRoot, "by-unitname"));
            MissKind miss;

            if (IsMainnet)
            {
                // Providers first; the asset repository (which persists a tombstone for an id algod doesn't know)
                // is only consulted once a provider has proven the asset exists by returning its icon.
                var statuses = new List<AssetImageLookupStatus>(_mainnetSources.Count);
                foreach (var source in _mainnetSources)
                {
                    var lookup = await source.LoadImageAsync(assetId, cancellationToken);
                    if (lookup.Status == AssetImageLookupStatus.Found && IsUsableImage(lookup.Image))
                    {
                        await byIdLoader.SaveImageAsync(fsPath, lookup.Image);
                        var asset = await _assetRepository.GetAssetAsync(assetId, cancellationToken);
                        await SaveSharedUnitNameIfAbsentAsync(byUnitNameLoader, NormalizeUnitName(asset?.Params?.UnitName), lookup.Image, cancellationToken);
                        return lookup.Image;
                    }
                    // a "found" body that isn't a usable PNG is treated like a failed lookup
                    statuses.Add(lookup.Status == AssetImageLookupStatus.Found ? AssetImageLookupStatus.Failed : lookup.Status);
                }
                miss = statuses.Contains(AssetImageLookupStatus.Failed) ? MissKind.Transient
                    : statuses.Contains(AssetImageLookupStatus.NoIcon) ? MissKind.Confirmed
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
                        await byIdLoader.SaveImageAsync(fsPath, sharedImage);
                        return sharedImage;
                    }
                }
                // retried hourly: the mainnet deployment may populate the ticker's shared icon at any time
                miss = asset == null ? MissKind.Unknown : MissKind.Transient;
            }

            // The single-flight only covers this process; another API pod sharing the images volume may have
            // written the file meanwhile. Never overwrite or back-date what it wrote.
            if (byIdLoader.GetLastWriteTimeUtc(fsPath) != cached.LastWriteUtc)
            {
                var current = await ReadCacheAsync(byIdLoader, fsPath, cancellationToken);
                return current.Response;
            }

            if (cached.IsIcon)
            {
                // Refresh found nothing usable. Never let a failed refresh destroy a working icon - keep it, and
                // push its mtime so the next attempt happens after the retry interval instead of on every request.
                var retryIn = miss == MissKind.Transient ? NegativeCacheRetryInterval : ConfirmedMissRetryInterval;
                byIdLoader.SetLastWriteTimeUtc(fsPath, _timeProvider.GetUtcNow().UtcDateTime - RefreshInterval + retryIn);
                return cached.Data;
            }

            switch (miss)
            {
                case MissKind.Unknown:
                    // No provider (or, off mainnet, the asset repository) knows this id: persist nothing, so walking
                    // random ids can't fill the volume.
                    return Placeholder;
                case MissKind.Confirmed:
                    await byIdLoader.SaveImageAsync(fsPath, MissingIconPlaceholder);
                    return Placeholder;
                default:
                    if (IsMainnet)
                    {
                        _logger.LogInformation("Icon lookup for asset {AssetId} failed upstream; retrying after {RetryInterval}", assetId, NegativeCacheRetryInterval);
                    }
                    await byIdLoader.SaveImageAsync(fsPath, Placeholder);
                    return Placeholder;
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
