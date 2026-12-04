namespace AVMTradeReporter.Processors.Image
{
    /// <summary>
    /// One shared <see cref="HttpClient"/> for all icon providers. The loaders used to create a new HttpClient per
    /// request (socket exhaustion under load) with the default 100 s timeout and no User-Agent, which some CDNs
    /// throttle or reject.
    /// </summary>
    internal static class ImageHttpClient
    {
        public static readonly HttpClient Instance = Create();

        private static HttpClient Create()
        {
            // No AutomaticDecompression: icons are already compressed, and Pera's logo URL can point at any host - a
            // gzip/brotli bomb must not expand in our memory. The buffer cap bounds any single body (GetAsync/SendAsync
            // buffer the content and throw above it; the loaders turn that into a failed lookup).
            var client = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            })
            {
                Timeout = TimeSpan.FromSeconds(20),
                MaxResponseContentBufferSize = 10 * 1024 * 1024,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AVMTradeReporter/1.0 (+https://github.com/scholtz/AVMTradeReporter)");
            return client;
        }
    }
}
