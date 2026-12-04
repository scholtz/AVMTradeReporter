using System.Collections.Concurrent;

namespace AVMTradeReporter.Processors.Image
{
    /// <summary>
    /// Bounded in-memory "don't retry before" markers per asset id. Expired entries are pruned when the cap is
    /// reached; only if the set is still full of live entries is it reset. The size is tracked with an atomic counter
    /// (no <see cref="ConcurrentDictionary{TKey,TValue}.Count"/>, which takes every internal lock).
    /// </summary>
    internal sealed class ExpiringMarkers
    {
        private readonly ConcurrentDictionary<ulong, DateTime> _until = new();
        private readonly int _capacity;
        private int _count;

        public ExpiringMarkers(int capacity)
        {
            _capacity = capacity;
        }

        public bool IsActive(ulong key, DateTime nowUtc) =>
            _until.TryGetValue(key, out var until) && until > nowUtc;

        public void Set(ulong key, DateTime untilUtc, DateTime nowUtc)
        {
            if (_until.TryAdd(key, untilUtc))
            {
                // counted only on a confirmed insert
                if (Interlocked.Increment(ref _count) > _capacity)
                {
                    Prune(nowUtc);
                }
                return;
            }
            _until[key] = untilUtc;
        }

        public void Remove(ulong key)
        {
            if (_until.TryRemove(key, out _))
            {
                Interlocked.Decrement(ref _count);
            }
        }

        private void Prune(DateTime nowUtc)
        {
            foreach (var entry in _until)
            {
                if (entry.Value <= nowUtc && _until.TryRemove(new KeyValuePair<ulong, DateTime>(entry.Key, entry.Value)))
                {
                    Interlocked.Decrement(ref _count);
                }
            }
            if (Volatile.Read(ref _count) > _capacity)
            {
                _until.Clear();
                // recount instead of zeroing, so inserts racing with Clear stay accounted for (rare path)
                Interlocked.Exchange(ref _count, _until.Count);
            }
        }
    }
}
