namespace AVMTradeReporter.Processors.Image
{
    /// <summary>
    /// Outcome of one provider lookup. The distinction matters for how long a miss is cached
    /// (see <see cref="MainnetImageProcessor"/>): a transient <see cref="Failed"/> is retried soon, a confirmed
    /// <see cref="NoIcon"/> much later, and an id nobody knows (<see cref="NotFound"/> everywhere) is not persisted.
    /// </summary>
    public enum AssetImageLookupStatus
    {
        /// <summary>The provider returned an icon.</summary>
        Found,
        /// <summary>The provider knows the asset and definitively has no (PNG) icon for it.</summary>
        NoIcon,
        /// <summary>The provider doesn't know the asset id (404).</summary>
        NotFound,
        /// <summary>Transient failure: 429, 5xx, timeout, network error. Says nothing about the asset.</summary>
        Failed,
    }

    public readonly record struct AssetImageLookup(AssetImageLookupStatus Status, byte[] Image)
    {
        public static AssetImageLookup Found(byte[] image) => new(AssetImageLookupStatus.Found, image);
        public static readonly AssetImageLookup NoIcon = new(AssetImageLookupStatus.NoIcon, Array.Empty<byte>());
        public static readonly AssetImageLookup NotFound = new(AssetImageLookupStatus.NotFound, Array.Empty<byte>());
        public static readonly AssetImageLookup Failed = new(AssetImageLookupStatus.Failed, Array.Empty<byte>());
    }

    /// <summary>
    /// An upstream provider of ASA icons (Tinyman ASA list, Pera asset API, ...).
    /// </summary>
    public interface IAssetImageSource
    {
        /// <summary>Short provider name, used in logs.</summary>
        string Name { get; }

        /// <summary>
        /// Looks the icon up. Never throws for provider-side problems (returns <see cref="AssetImageLookup.Failed"/>),
        /// but must throw <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is
        /// cancelled, so an abandoned lookup is never mistaken for "the provider has no icon".
        /// </summary>
        Task<AssetImageLookup> LoadImageAsync(ulong assetId, CancellationToken cancellationToken);
    }
}
