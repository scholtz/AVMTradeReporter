using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;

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
        /// All hits of <paramref name="index"/>. Errors are thrown as the client throws them (Program.cs builds it with
        /// ThrowExceptions()), an index that does not exist included, so callers keep their own handling of those. When the
        /// cluster cannot open a point in time at all (anything but a missing index), the read falls back to one plain
        /// search - never less than the single search every caller made before - and says so through
        /// <paramref name="onFallback"/>.
        /// </summary>
        /// <param name="configure">Extra request settings (source filtering, a query); must not set size, sort or indices.</param>
        public static async Task<List<Hit<T>>> ReadAllAsync<T>(
            ElasticsearchClient client,
            string index,
            Action<SearchRequestDescriptor<T>>? configure,
            CancellationToken cancellationToken,
            int pageSize = DefaultPageSize,
            Action<Exception>? onFallback = null)
        {
            if (pageSize <= 0 || pageSize > SingleSearchWindow) throw new ArgumentOutOfRangeException(nameof(pageSize));

            string? pitId;
            try
            {
                var opened = await client.OpenPointInTimeAsync(index, d => d.KeepAlive(KeepAlive), cancellationToken);
                pitId = opened.IsValidResponse ? opened.Id : null;
                if (pitId == null) throw new InvalidOperationException($"Elasticsearch did not open a point in time on '{index}': {opened.DebugInformation}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (!ElasticErrors.IsIndexNotFound(ex, index))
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
                         .Sort(so => so.Field(new Field("_shard_doc"), f => f.Order(SortOrder.Asc)));
                        if (currentAfter != null) s.SearchAfter(currentAfter);
                        configure?.Invoke(s);
                    }, cancellationToken);
                    if (!page.IsValidResponse) throw new InvalidOperationException($"Elasticsearch page of '{index}' failed: {page.DebugInformation}");
                    if (!string.IsNullOrEmpty(page.PitId)) pitId = page.PitId; // the id may change between pages
                    all.AddRange(page.Hits);
                    if (page.Hits.Count < pageSize) return all;
                    after = page.Hits.Last().Sort?.ToList();
                    if (after == null || after.Count == 0) throw new InvalidOperationException($"Elasticsearch returned no sort values for '{index}': cannot continue paging");
                }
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
    }
}
