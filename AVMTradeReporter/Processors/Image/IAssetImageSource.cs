namespace AVMTradeReporter.Processors.Image
{
    /// <summary>
    /// An upstream provider of ASA icons (Tinyman ASA list, Pera asset API, ...).
    /// </summary>
    public interface IAssetImageSource
    {
        /// <summary>Short provider name, used in logs.</summary>
        string Name { get; }

        /// <summary>
        /// Returns the icon bytes, or an empty array when the provider has no usable icon or the lookup failed
        /// (404, 429, 5xx, timeout, non-PNG body). Must throw <see cref="OperationCanceledException"/> when
        /// <paramref name="cancellationToken"/> is cancelled, so a client that disconnects mid-lookup is never
        /// mistaken for "the provider has no icon" (which would get a placeholder persisted for this asset).
        /// </summary>
        Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken);
    }
}
