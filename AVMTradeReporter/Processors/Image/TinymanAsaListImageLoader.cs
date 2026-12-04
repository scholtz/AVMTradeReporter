using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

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

        public async Task<AssetImageLookup> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            try
            {
                var remoteUrl = $"https://asa-list.tinyman.org/assets/{assetId}/icon.png";
                using var response = await ImageHttpClient.Instance.GetAsync(remoteUrl, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // not in Tinyman's list - says nothing about whether the asset exists
                    return AssetImageLookup.NotFound;
                }
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Tinyman icon lookup for asset {AssetId} failed with HTTP {StatusCode}", assetId, (int)response.StatusCode);
                    return AssetImageLookup.Failed;
                }
                if (response.Content.Headers.ContentType?.MediaType != "image/png")
                {
                    // Tinyman answers an unlisted id with its SPA page (200 text/html), not a 404 - like a 404 it says
                    // nothing about whether the asset exists or has an icon elsewhere.
                    return AssetImageLookup.NotFound;
                }

                return AssetImageLookup.Found(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // includes HttpClient timeouts (TaskCanceledException without our token being cancelled)
                _logger.LogWarning(ex, "Tinyman icon lookup for asset {AssetId} failed", assetId);
                return AssetImageLookup.Failed;
            }
        }
    }
}
