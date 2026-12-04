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
        /// Minimum plausible size for a real icon PNG, comfortably above the 68-byte 1x1
        /// placeholder. Guards both the initial resolution and the staleness refresh against
        /// writing a corrupt/truncated/near-empty download over a working cached file.
        /// </summary>
        private const int MinUsableImageBytes = 256;

        public static bool IsUsableImage(byte[] data) =>
            data.Length >= MinUsableImageBytes && !data.AsSpan().SequenceEqual(Placeholder);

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

        public async Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            var byIdLoader = new FilesystemImageLoader(Path.Combine(_imagesRoot, NetworkFolder));
            var fsPath = $"{assetId}.png";
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            var imageFromSystem = await byIdLoader.LoadImageAsync(fsPath, cancellationToken);
            var cachedIsUsable = IsUsableImage(imageFromSystem);
            if (imageFromSystem.Length > 0)
            {
                var lastWriteUtc = byIdLoader.GetLastWriteTimeUtc(fsPath);
                var age = lastWriteUtc.HasValue ? now - lastWriteUtc.Value : TimeSpan.Zero;
                // A real icon is trusted for a week; a placeholder (or a corrupt/truncated file) is only a
                // negative-cache entry and is retried after a short interval. Files written by older versions
                // that cached a transient failure as a placeholder for 7 days are healed by this too.
                var ttl = cachedIsUsable ? RefreshInterval : NegativeCacheRetryInterval;
                if (age <= ttl)
                {
                    return cachedIsUsable ? imageFromSystem : Placeholder;
                }
                // Expired: fall through to the same resolution logic used for a cache miss below.
                // A usable imageFromSystem is kept as a fallback: if the fresh attempt fails or comes back
                // too small/garbage, we keep serving the old-but-working icon rather than replacing it with junk.
            }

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
            if (IsMainnet)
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

            if (cachedIsUsable)
            {
                // Staleness refresh found nothing usable (network failure, upstream throttling or still
                // serving a placeholder, etc). Never let a failed refresh attempt destroy a working cached
                // icon - keep serving the stale-but-valid one, and push its mtime so the next attempt happens
                // after NegativeCacheRetryInterval instead of on every single request.
                byIdLoader.SetLastWriteTimeUtc(fsPath, now - RefreshInterval + NegativeCacheRetryInterval);
                return imageFromSystem;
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
