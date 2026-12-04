using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AVMTradeReporter.Processors.Image
{
    public class TinymanAsaListImageLoader : IAssetImageSource
    {
        private readonly ILogger _logger;

        public TinymanAsaListImageLoader(ILogger? logger = null)
        {
            _logger = logger ?? NullLogger.Instance;
        }

        public string Name => "tinyman";

        public async Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            try
            {
                var remoteUrl = $"https://asa-list.tinyman.org/assets/{assetId}/icon.png";
                using var response = await ImageHttpClient.Instance.GetAsync(remoteUrl, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
                    {
                        _logger.LogWarning("Tinyman icon lookup for asset {AssetId} failed with HTTP {StatusCode}", assetId, (int)response.StatusCode);
                    }
                    return Array.Empty<byte>();
                }
                if (response.Content.Headers.ContentType?.MediaType != "image/png")
                {
                    return Array.Empty<byte>();
                }

                return await response.Content.ReadAsByteArrayAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // includes HttpClient timeouts (TaskCanceledException without our token being cancelled)
                _logger.LogWarning(ex, "Tinyman icon lookup for asset {AssetId} failed", assetId);
                return Array.Empty<byte>();
            }
        }
    }
}
