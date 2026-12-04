using Algorand.Gossip;
using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Repository;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AVMTradeReporter.Processors.Image
{
    public class MainnetImageProcessor
    {
        /// <summary>
        /// 1x1 transparent PNG returned (and cached) when no provider has a usable icon. It is a negative-cache
        /// entry, not an icon: it's retried after <see cref="NegativeCacheRetryInterval"/>, never kept for the full
        /// <see cref="RefreshInterval"/>.
        /// </summary>
        public static readonly byte[] Placeholder = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

        /// <summary>
        /// A cached icon older than this is re-resolved from source on the next request, so a
        /// once-bad icon (e.g. the Meld Gold / ASA.Gold ticker-collision mixup, see
        /// docs/ICON_SHARING.md) or a since-corrected upstream icon eventually self-heals without
        /// manual cache-file surgery. The re-resolution result must pass <see cref="IsUsableImage"/>
        /// before it overwrites anything - see the comment at the refresh call site.
        /// </summary>
        public static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);

        /// <summary>
        /// How long a "no usable icon" result (cached placeholder) is trusted before the providers are asked again,
        /// and how long a failed refresh of a stale real icon waits before the next attempt. Short, because most
        /// failures are transient - a client that aborted the request, a provider 429/5xx or timeout - and caching
        /// such a failure for the full <see cref="RefreshInterval"/> is exactly what hid the ALGO and USDC icons on
        /// production for days (AVMTradeReporter#47). Long enough that a genuinely icon-less asset costs at most one
        /// upstream round-trip per interval.
        /// </summary>
        public static readonly TimeSpan NegativeCacheRetryInterval = TimeSpan.FromHours(1);

        /// <summary>
        /// Smallest structurally valid PNG (signature + IHDR + IDAT + IEND chunks).
        /// </summary>
        private const int MinPngBytes = 67;

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// A real icon: a PNG (every provider and cached file is one - Tinyman serves image/png, Pera's logo is
        /// signature-checked) that isn't our placeholder. Guards both the initial resolution and the staleness
        /// refresh against writing an error page / empty / garbage body over a working cached file. Deliberately no
        /// "plausible size" floor beyond <see cref="MinPngBytes"/>: a simple flat logo can legitimately be a
        /// ~150-byte PNG, and rejecting it would replace a real icon with the placeholder on every refresh.
        /// </summary>
        public static bool IsUsableImage(byte[] data) =>
            data.Length >= MinPngBytes
            && data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature)
            && !data.AsSpan().SequenceEqual(Placeholder);

        /// <summary>
        /// Upstream resolutions are serialized per asset (striped, bounded memory), so concurrent requests for an
        /// expired entry don't all hit the providers and a failing request can't overwrite (or back-date) the icon a
        /// succeeding one just saved. Cache hits never take a lock.
        /// </summary>
        private readonly SemaphoreSlim[] _resolveLocks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        private readonly IAssetRepository _assetRepository;
        private readonly AppConfiguration _config;
        private readonly ILogger _logger;
        private readonly IReadOnlyList<IAssetImageSource> _mainnetSources;
        private readonly string _imagesRoot;
        private readonly TimeProvider _timeProvider;

        /// <param name="assetRepository">Asset lookup, used for the unit-name (ticker) fallback cache.</param>
        /// <param name="config">App configuration; selects the network.</param>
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

        private readonly record struct CacheEntry(byte[] Data, bool IsIcon, DateTime? LastWriteUtc, bool IsFresh);

        private async Task<CacheEntry> ReadCacheAsync(FilesystemImageLoader byIdLoader, string fsPath, DateTime now, CancellationToken cancellationToken)
        {
            var data = await byIdLoader.LoadImageAsync(fsPath, cancellationToken);
            if (data.Length == 0)
            {
                return new CacheEntry(data, false, null, false);
            }
            var isIcon = IsUsableImage(data);
            var lastWriteUtc = byIdLoader.GetLastWriteTimeUtc(fsPath);
            var age = lastWriteUtc.HasValue ? now - lastWriteUtc.Value : TimeSpan.Zero;
            // A real icon is trusted for a week; a placeholder (or a corrupt file) is only a negative-cache entry
            // and is retried after a short interval. Files written by older versions that cached a transient
            // failure as a placeholder for 7 days are healed by this too.
            var ttl = isIcon ? RefreshInterval : NegativeCacheRetryInterval;
            return new CacheEntry(data, isIcon, lastWriteUtc, age <= ttl);
        }

        public async Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            var byIdLoader = new FilesystemImageLoader(Path.Combine(_imagesRoot, NetworkFolder));
            var fsPath = $"{assetId}.png";

            var cached = await ReadCacheAsync(byIdLoader, fsPath, _timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            if (cached.IsFresh)
            {
                return cached.IsIcon ? cached.Data : Placeholder;
            }

            var gate = _resolveLocks[assetId % (ulong)_resolveLocks.Length];
            await gate.WaitAsync(cancellationToken);
            try
            {
                // Another request may have resolved this asset while we waited for the gate.
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                cached = await ReadCacheAsync(byIdLoader, fsPath, now, cancellationToken);
                if (cached.IsFresh)
                {
                    return cached.IsIcon ? cached.Data : Placeholder;
                }
                return await ResolveAsync(assetId, byIdLoader, fsPath, cached, now, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Cache miss or expired entry: resolve from the unit-name cache (non-mainnet) or the providers (mainnet).
        /// An expired real icon in <paramref name="cached"/> is kept as the fallback: if the fresh attempt fails or
        /// comes back as garbage, the old-but-working icon keeps being served rather than replaced with junk.
        /// </summary>
        private async Task<byte[]> ResolveAsync(ulong assetId, FilesystemImageLoader byIdLoader, string fsPath, CacheEntry cached, DateTime now, CancellationToken cancellationToken)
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
            var asset = await _assetRepository.GetAssetAsync(assetId, cancellationToken);
            if (asset == null && !cached.IsIcon)
            {
                // Unknown, destroyed or (algod hiccup) unresolvable id: don't spend provider requests on it and
                // don't persist anything. Otherwise a client walking random ids could make the server hammer
                // Tinyman/Pera (getting our egress IP throttled, which breaks real icons) and fill the images
                // volume with placeholder files. A transient lookup failure leaves no trace either.
                return Placeholder;
            }
            var unitNameKey = NormalizeUnitName(asset?.Params?.UnitName);

            if (!IsMainnet && unitNameKey != null)
            {
                var sharedImage = await byUnitNameLoader.LoadImageAsync($"{unitNameKey}.png", cancellationToken);
                if (IsUsableImage(sharedImage))
                {
                    await byIdLoader.SaveImageAsync(fsPath, sharedImage);
                    return sharedImage;
                }
            }

            // Tinyman's ASA list and Pera's asset API only index Algorand mainnet - skip them on
            // non-mainnet deployments so we don't burn requests on ids that can never resolve
            // there, and don't poison the by-id cache with a placeholder before the by-unitname
            // fallback above ever gets a chance to be populated by the mainnet deployment.
            if (IsMainnet && asset != null)
            {
                foreach (var source in _mainnetSources)
                {
                    // Sources rethrow OperationCanceledException when the client disconnects, so an aborted
                    // request never reaches the placeholder write below.
                    var image = await source.LoadImageAsync(assetId, cancellationToken);
                    if (IsUsableImage(image))
                    {
                        await byIdLoader.SaveImageAsync(fsPath, image);
                        await SaveSharedUnitNameIfAbsentAsync(byUnitNameLoader, unitNameKey, image, cancellationToken);
                        return image;
                    }
                }
            }

            // Belt and braces for any source/loader that swallowed a cancellation: never record a result
            // for a request whose client already went away.
            cancellationToken.ThrowIfCancellationRequested();

            // The per-asset gate only covers this process; another API pod sharing the images volume may have
            // written the file meanwhile. Never overwrite or back-date what it wrote.
            if (byIdLoader.GetLastWriteTimeUtc(fsPath) != cached.LastWriteUtc)
            {
                var current = await byIdLoader.LoadImageAsync(fsPath, cancellationToken);
                if (IsUsableImage(current))
                {
                    return current;
                }
                if (!cached.IsIcon)
                {
                    return Placeholder;
                }
            }

            if (cached.IsIcon)
            {
                // Staleness refresh found nothing usable (network failure, upstream throttling or still
                // serving a placeholder, etc). Never let a failed refresh attempt destroy a working cached
                // icon - keep serving the stale-but-valid one, and push its mtime so the next attempt happens
                // after NegativeCacheRetryInterval instead of on every single request.
                byIdLoader.SetLastWriteTimeUtc(fsPath, now - RefreshInterval + NegativeCacheRetryInterval);
                return cached.Data;
            }

            if (IsMainnet)
            {
                _logger.LogInformation("No usable icon for asset {AssetId} from any provider; caching placeholder for {RetryInterval}", assetId, NegativeCacheRetryInterval);
            }
            await byIdLoader.SaveImageAsync(fsPath, Placeholder);
            return Placeholder;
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
