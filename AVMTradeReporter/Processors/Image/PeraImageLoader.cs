using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;

namespace AVMTradeReporter.Processors.Image
{
    public class PeraImageLoader : IAssetImageSource
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private readonly ILogger _logger;

        class AssetData
        {
            public string Logo { get; set; } = string.Empty;
        }

        public PeraImageLoader(ILogger? logger = null)
        {
            _logger = logger ?? NullLogger.Instance;
        }

        public string Name => "pera";

        public async Task<AssetImageLookup> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
        {
            try
            {
                // asset metadata from Pera's public API carries the logo URL: {"logo":"https://..."}
                var url = $"https://mainnet.api.perawallet.app/v1/public/assets/{assetId}/";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await ImageHttpClient.Instance.SendAsync(request, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return AssetImageLookup.NotFound;
                }
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Pera asset lookup for asset {AssetId} failed with HTTP {StatusCode}", assetId, (int)response.StatusCode);
                    return AssetImageLookup.Failed;
                }
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var data = Newtonsoft.Json.JsonConvert.DeserializeObject<AssetData>(json);
                if (data == null || string.IsNullOrEmpty(data.Logo))
                {
                    // Pera knows the asset, it just has no logo
                    return AssetImageLookup.NoIcon;
                }
                if (!Uri.TryCreate(data.Logo, UriKind.Absolute, out var logoUri) || (logoUri.Scheme != Uri.UriSchemeHttps && logoUri.Scheme != Uri.UriSchemeHttp))
                {
                    return AssetImageLookup.NoIcon;
                }
                using var imageResponse = await ImageHttpClient.Instance.GetAsync(logoUri, cancellationToken);
                if (imageResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // logo object removed: it won't come back by retrying. (403 is deliberately NOT here: CDNs/WAFs
                    // also answer 403 when they throttle or block us, which is transient.)
                    return AssetImageLookup.NoIcon;
                }
                if (!imageResponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Pera logo download for asset {AssetId} failed with HTTP {StatusCode}", assetId, (int)imageResponse.StatusCode);
                    return AssetImageLookup.Failed;
                }
                var imageData = await imageResponse.Content.ReadAsByteArrayAsync(cancellationToken);
                if (imageData.Length < PngSignature.Length || !imageData.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
                {
                    // logo exists but isn't a PNG (we only serve image/png)
                    return AssetImageLookup.NoIcon;
                }
                return AssetImageLookup.Found(imageData);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // includes HttpClient timeouts (TaskCanceledException without our token being cancelled)
                _logger.LogWarning(ex, "Pera icon lookup for asset {AssetId} failed", assetId);
                return AssetImageLookup.Failed;
            }
        }
    }
}
