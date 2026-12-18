using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using Elastic.Transport;

namespace AVMTradeReporter.Repository
{
    /// <summary>
    /// Reads EVERY document of an index - a single search returns at most <see cref="SingleSearchWindow"/> hits, and Algorand
    /// mainnet already had 12 232 pools (issue #53). Pages through a point in time sorted by <c>_shard_doc</c> with
    /// <c>search_after</c>, so documents written meanwhile neither repeat nor shift the pages.
    /// </summary>
    public static class ElasticIndexReader
    {
        /// <summary>Elasticsearch's default <c>index.max_result_window</c>: what one plain search can return at most.</summary>
        public const int SingleSearchWindow = 10_000;

        public const int DefaultPageSize = 5_000;

        private static readonly Duration KeepAlive = "2m";

        /// <summary>
        /// All hits of <paramref name="index"/>. A failure is thrown (Program.cs builds the client with ThrowExceptions()), a
        /// missing index included, so callers keep their own handling of it - and a cache whose load failed is loaded again
        /// later instead of passing a partial set off as complete:
        /// <list type="bullet">
        /// <item>only a cluster that cannot open a point in time at all (HTTP 400 / 405 / 501) falls back to one plain search -
        /// never less than the single search every caller made before - and says so through <paramref name="onFallback"/>;
        /// a 5xx, 429, timeout or network error opening it is thrown;</item>
        /// <item>a page with failed shards is a failure, never a short page that ends the read;</item>
        /// <item>a page that fails is thrown, or with <paramref name="bestEffort"/> the documents read so far are returned
        /// and the failure is reported through <paramref name="onFallback"/> (for a cache that refetches what is missing).</item>
        /// </list>
        /// </summary>
        /// <param name="configure">Extra request settings (source filtering, a query); must not set size, sort or indices.</param>
        public static async Task<List<Hit<T>>> ReadAllAsync<T>(
            ElasticsearchClient client,
            string index,
            Action<SearchRequestDescriptor<T>>? configure,
            CancellationToken cancellationToken,
            int pageSize = DefaultPageSize,
            Action<Exception>? onFallback = null,
            bool bestEffort = false)
        {
            if (pageSize <= 0 || pageSize > SingleSearchWindow) throw new ArgumentOutOfRangeException(nameof(pageSize));

            string pitId;
            try
            {
                var opened = await client.OpenPointInTimeAsync(index, d => d.KeepAlive(KeepAlive), cancellationToken);
                pitId = opened.IsValidResponse && !string.IsNullOrEmpty(opened.Id)
                    ? opened.Id
                    : throw new InvalidOperationException($"Elasticsearch did not open a point in time on '{index}': {opened.DebugInformation}");
            }
            catch (Exception ex) when (PointInTimeIsUnsupported(ex))
            {
                onFallback?.Invoke(ex);
                var single = await client.SearchAsync<T>(s =>
                {
                    s.Indices(index).Size(SingleSearchWindow);
                    configure?.Invoke(s);
                }, cancellationToken);
                if (!single.IsValidResponse) throw new InvalidOperationException($"Elasticsearch search of '{index}' failed: {single.DebugInformation}");
                return single.Hits.ToList();
            }

            var all = new List<Hit<T>>();
            try
            {
                ICollection<FieldValue>? after = null;
                while (true)
                {
                    var currentPit = pitId;
                    var currentAfter = after;
                    var page = await client.SearchAsync<T>(s =>
                    {
                        // a point-in-time search names no index: the point in time carries it
                        s.Size(pageSize)
                         .Pit(p => p.Id(currentPit).KeepAlive(KeepAlive))
                         .Sort(so => so.Field(new Field("_shard_doc"), f => f.Order(SortOrder.Asc)))
                         // a shard that fails must fail the page, not shorten it (a short page ends the read)
                         .AllowPartialSearchResults(false);
                        if (currentAfter != null) s.SearchAfter(currentAfter);
                        configure?.Invoke(s);
                    }, cancellationToken);
                    if (!page.IsValidResponse) throw new InvalidOperationException($"Elasticsearch page of '{index}' failed: {page.DebugInformation}");
                    if (page.Shards?.Failed > 0) throw new InvalidOperationException($"Elasticsearch page of '{index}' failed on {page.Shards.Failed} shard(s)");
                    if (!string.IsNullOrEmpty(page.PitId)) pitId = page.PitId; // the id may change between pages
                    all.AddRange(page.Hits);
                    if (page.Hits.Count < pageSize) return all;
                    after = page.Hits.Last().Sort?.ToList();
                    if (after == null || after.Count == 0) throw new InvalidOperationException($"Elasticsearch returned no sort values for '{index}': cannot continue paging");
                }
            }
            catch (Exception ex) when (bestEffort && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                onFallback?.Invoke(ex);
                return all;
            }
            finally
            {
                try
                {
                    // best effort: an unclosed point in time expires after KeepAlive anyway
                    var toClose = pitId;
                    await client.ClosePointInTimeAsync(c => c.Id(toClose), CancellationToken.None);
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// The cluster cannot open a point in time at all (a version / distribution without the API): 400, 405 or 501. A
        /// missing index (404) and every transient failure are not - they are thrown.
        /// </summary>
        internal static bool PointInTimeIsUnsupported(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is TransportException { ApiCallDetails.HttpStatusCode: int status })
                    return status is 400 or 405 or 501;
            }
            return false;
        }
    }
}
