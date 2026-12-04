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
            var client = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            })
            {
                Timeout = TimeSpan.FromSeconds(20),
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AVMTradeReporter/1.0 (+https://github.com/scholtz/AVMTradeReporter)");
            return client;
        }
    }
}
