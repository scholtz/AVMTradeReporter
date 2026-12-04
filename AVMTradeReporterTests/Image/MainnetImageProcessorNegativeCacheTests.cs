using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Processors.Image;
using Microsoft.Extensions.Options;

namespace AVMTradeReporterTests.Image
{
    /// <summary>
    /// Regression tests for AVMTradeReporter#47: the ALGO and USDC icons were missing on production because a transient
    /// provider failure (or an aborted client request) got the 1x1 placeholder written to the icon cache, and the
    /// placeholder was then served as a valid icon for the full 7-day refresh interval. Network-free: providers are fakes
    /// and the cache lives in a per-test temp directory.
    /// </summary>
    public class MainnetImageProcessorNegativeCacheTests
    {
        private sealed class FakeSource : IAssetImageSource
        {
            private readonly Func<ulong, CancellationToken, byte[]> _load;
            public int Calls { get; private set; }
            public FakeSource(Func<ulong, CancellationToken, byte[]> load) { _load = load; }
            public string Name => "fake";
            public Task<byte[]> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(_load(assetId, cancellationToken));
            }
        }

        private string _root = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "avm-image-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        private static byte[] RealIcon(int seed)
        {
            var bytes = new byte[4000];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        private MainnetImageProcessor Processor(params IAssetImageSource[] sources) =>
            new MainnetImageProcessor(new MockAssetRepository(), Options.Create(new AppConfiguration()),
                logger: null, mainnetSources: sources, imagesRoot: _root);

        private string CacheFile(ulong assetId) => Path.Combine(_root, "mainnet-v1.0", $"{assetId}.png");

        private void SeedCache(ulong assetId, byte[] data, TimeSpan age)
        {
            var path = CacheFile(assetId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        }

        [Test]
        public async Task PoisonedPlaceholderOlderThanRetryInterval_IsReResolvedAndReplaced()
        {
            // Exactly the production state: a 68-byte placeholder for ALGO written two days ago by the old code,
            // which would have kept serving it for five more days.
            var icon = RealIcon(1);
            SeedCache(0, MainnetImageProcessor.Placeholder, TimeSpan.FromDays(2));
            var source = new FakeSource((_, _) => icon);

            var image = await Processor(source).LoadImageAsync(0, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon), "the real icon must replace the cached placeholder");
            Assert.That(File.ReadAllBytes(CacheFile(0)), Is.EqualTo(icon), "the real icon must be persisted over the placeholder");
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task FreshPlaceholder_IsServedWithoutHittingProviders()
        {
            SeedCache(123, MainnetImageProcessor.Placeholder, TimeSpan.FromMinutes(10));
            var source = new FakeSource((_, _) => RealIcon(2));

            var image = await Processor(source).LoadImageAsync(123, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(source.Calls, Is.Zero, "a recent negative result must not be re-queried on every request");
        }

        [Test]
        public async Task CorruptTinyCachedFile_IsTreatedAsNegativeEntryNotAsIcon()
        {
            SeedCache(31566704, new byte[] { 1, 2, 3 }, TimeSpan.FromHours(2));
            var icon = RealIcon(3);
            var source = new FakeSource((_, _) => icon);

            var image = await Processor(source).LoadImageAsync(31566704, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
        }

        [Test]
        public void ClientAbortDuringLookup_PropagatesAndPersistsNothing()
        {
            using var cts = new CancellationTokenSource();
            var source = new FakeSource((_, ct) =>
            {
                cts.Cancel(); // the browser navigates away while the provider is being queried
                ct.ThrowIfCancellationRequested();
                return Array.Empty<byte>();
            });

            Assert.That(async () => await Processor(source).LoadImageAsync(0, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(File.Exists(CacheFile(0)), Is.False, "an aborted request must never cache a placeholder");
        }

        [Test]
        public void SourceThatSwallowsCancellation_StillPersistsNothing()
        {
            using var cts = new CancellationTokenSource();
            var source = new FakeSource((_, _) =>
            {
                cts.Cancel();
                return Array.Empty<byte>(); // a misbehaving source returns "no icon" instead of throwing
            });

            Assert.That(async () => await Processor(source).LoadImageAsync(0, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(File.Exists(CacheFile(0)), Is.False);
        }

        [Test]
        public async Task AllProvidersFail_CachesPlaceholderAsShortLivedNegativeEntry()
        {
            var first = new FakeSource((_, _) => Array.Empty<byte>());
            var second = new FakeSource((_, _) => MainnetImageProcessor.Placeholder);

            var image = await Processor(first, second).LoadImageAsync(5, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(first.Calls, Is.EqualTo(1));
            Assert.That(second.Calls, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(CacheFile(5)), Is.EqualTo(MainnetImageProcessor.Placeholder));
        }

        [Test]
        public async Task FirstProviderFails_SecondProviderIconIsUsed()
        {
            var icon = RealIcon(4);
            var first = new FakeSource((_, _) => Array.Empty<byte>());
            var second = new FakeSource((_, _) => icon);

            var image = await Processor(first, second).LoadImageAsync(6, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
        }

        [Test]
        public async Task StaleRealIcon_FailedRefreshKeepsIconAndBacksOff()
        {
            var oldIcon = RealIcon(5);
            SeedCache(7, oldIcon, TimeSpan.FromDays(8));
            var source = new FakeSource((_, _) => Array.Empty<byte>());
            var processor = Processor(source);

            var first = await processor.LoadImageAsync(7, CancellationToken.None);
            var second = await processor.LoadImageAsync(7, CancellationToken.None);

            Assert.That(first, Is.EqualTo(oldIcon), "a failed refresh must never destroy a working icon");
            Assert.That(second, Is.EqualTo(oldIcon));
            Assert.That(source.Calls, Is.EqualTo(1), "after a failed refresh the next attempt waits for the retry interval");
            Assert.That(File.ReadAllBytes(CacheFile(7)), Is.EqualTo(oldIcon));
        }

        [Test]
        public async Task StaleRealIcon_BackOffExpires_RefreshIsRetried()
        {
            var oldIcon = RealIcon(6);
            var newIcon = RealIcon(7);
            // mtime as left by a failed refresh that happened more than NegativeCacheRetryInterval ago
            SeedCache(8, oldIcon, MainnetImageProcessor.RefreshInterval + TimeSpan.FromMinutes(5));
            var source = new FakeSource((_, _) => newIcon);

            var image = await Processor(source).LoadImageAsync(8, CancellationToken.None);

            Assert.That(image, Is.EqualTo(newIcon));
        }

        [Test]
        public async Task FreshRealIcon_IsServedFromCache()
        {
            var icon = RealIcon(8);
            SeedCache(9, icon, TimeSpan.FromDays(1));
            var source = new FakeSource((_, _) => RealIcon(9));

            var image = await Processor(source).LoadImageAsync(9, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
            Assert.That(source.Calls, Is.Zero);
        }

        [Test]
        public void RealLoaders_RethrowCancellationInsteadOfReportingNoIcon()
        {
            // Pre-cancelled token: no request leaves the process, so this stays network-free.
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.That(async () => await new TinymanAsaListImageLoader().LoadImageAsync(0, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(async () => await new PeraImageLoader().LoadImageAsync(0, cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
    }
}
