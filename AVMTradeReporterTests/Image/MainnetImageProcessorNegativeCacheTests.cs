using AVMTradeReporter.Model.Configuration;
using AVMTradeReporter.Processors.Image;
using AVMTradeReporter.Repository;
using Microsoft.Extensions.Options;
using Moq;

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
            private readonly Func<ulong, CancellationToken, AssetImageLookup> _load;
            private readonly Func<ulong, TimeSpan> _delay;
            private int _calls;
            public int Calls => _calls;
            public FakeSource(Func<ulong, CancellationToken, AssetImageLookup> load, Func<ulong, TimeSpan>? delay = null)
            {
                _load = load;
                _delay = delay ?? (_ => TimeSpan.Zero);
            }
            public FakeSource(AssetImageLookup result, TimeSpan delay = default) : this((_, _) => result, _ => delay) { }
            public string Name => "fake";
            public async Task<AssetImageLookup> LoadImageAsync(ulong assetId, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);
                var delay = _delay(assetId);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
                return _load(assetId, cancellationToken);
            }
        }

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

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

        private static byte[] RealIcon(int seed, int length = 4000)
        {
            var bytes = new byte[length];
            new Random(seed).NextBytes(bytes);
            PngSignature.CopyTo(bytes, 0);
            IendTrailer.CopyTo(bytes, bytes.Length - IendTrailer.Length);
            return bytes;
        }

        /// <summary>IEND chunk type + CRC, the last 8 bytes of every complete PNG.</summary>
        private static readonly byte[] IendTrailer = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

        private MainnetImageProcessor Processor(params IAssetImageSource[] sources) =>
            Processor(new MockAssetRepository(), new AppConfiguration(), sources);

        private MainnetImageProcessor Processor(IAssetRepository repository, AppConfiguration config, params IAssetImageSource[] sources) =>
            new MainnetImageProcessor(repository, Options.Create(config), logger: null, mainnetSources: sources, imagesRoot: _root);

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
            var source = new FakeSource(AssetImageLookup.Found(icon));

            var image = await Processor(source).LoadImageAsync(0, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon), "the real icon must replace the cached placeholder");
            Assert.That(File.ReadAllBytes(CacheFile(0)), Is.EqualTo(icon), "the real icon must be persisted over the placeholder");
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task FreshTransientPlaceholder_IsServedWithoutHittingProviders()
        {
            SeedCache(123, MainnetImageProcessor.Placeholder, TimeSpan.FromMinutes(10));
            var source = new FakeSource(AssetImageLookup.Found(RealIcon(2)));

            var image = await Processor(source).LoadImageAsync(123, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(source.Calls, Is.Zero, "a recent negative result must not be re-queried on every request");
        }

        [Test]
        public async Task NonPngCachedFile_IsTreatedAsNegativeEntryNotAsIcon()
        {
            SeedCache(31566704, new byte[] { 1, 2, 3 }, TimeSpan.FromHours(2));
            var icon = RealIcon(3);
            var source = new FakeSource(AssetImageLookup.Found(icon));

            var image = await Processor(source).LoadImageAsync(31566704, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
        }

        [Test]
        public async Task ClientAbortDuringLookup_StopsWaiting_ButTheGenuineResultIsStillCached()
        {
            var icon = RealIcon(4);
            var source = new FakeSource(AssetImageLookup.Found(icon), delay: TimeSpan.FromMilliseconds(300));
            var processor = Processor(source);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)); // browser navigates away

            Assert.That(async () => await processor.LoadImageAsync(0, cts.Token), Throws.InstanceOf<OperationCanceledException>());
            await processor.WhenResolvedAsync(0);

            Assert.That(File.ReadAllBytes(CacheFile(0)), Is.EqualTo(icon), "the abandoned lookup completes and caches the real icon");
            Assert.That(await processor.LoadImageAsync(0, CancellationToken.None), Is.EqualTo(icon));
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task SourceThrowing_PersistsNothing()
        {
            var source = new FakeSource((_, _) => throw new InvalidOperationException("boom"));

            var image = await Processor(source).LoadImageAsync(0, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(File.Exists(CacheFile(0)), Is.False, "an unexpected failure must never cache a placeholder");
        }

        [Test]
        public async Task TransientProviderFailure_CachesShortLivedPlaceholder()
        {
            var first = new FakeSource(AssetImageLookup.Failed);
            var second = new FakeSource(AssetImageLookup.NoIcon);

            var image = await Processor(first, second).LoadImageAsync(5, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(first.Calls + second.Calls, Is.EqualTo(2));
            Assert.That(File.ReadAllBytes(CacheFile(5)), Is.EqualTo(MainnetImageProcessor.Placeholder), "any failed provider makes it a transient (1 h) miss");
        }

        [Test]
        public async Task ConfirmedMiss_IsCachedForADay_NotRetriedHourly()
        {
            var source = new FakeSource(AssetImageLookup.NoIcon);
            var processor = Processor(new FakeSource(AssetImageLookup.NotFound), source);

            await processor.LoadImageAsync(6, CancellationToken.None);
            Assert.That(File.ReadAllBytes(CacheFile(6)), Is.EqualTo(MainnetImageProcessor.MissingIconPlaceholder));

            File.SetLastWriteTimeUtc(CacheFile(6), DateTime.UtcNow - TimeSpan.FromHours(5));
            var image = await processor.LoadImageAsync(6, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(source.Calls, Is.EqualTo(1), "an asset that has no icon must not cost provider requests every hour");
        }

        [Test]
        public async Task IdNoProviderKnows_PersistsNothing_AndNeverTouchesTheAssetRepository()
        {
            var repository = new Mock<IAssetRepository>(MockBehavior.Strict); // any call fails the test
            var source = new FakeSource(AssetImageLookup.NotFound);

            var image = await Processor(repository.Object, new AppConfiguration(), source, source).LoadImageAsync(18446744073709551000UL, CancellationToken.None);

            Assert.That(image, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(File.Exists(CacheFile(18446744073709551000UL)), Is.False, "random ids must not fill the images volume");
        }

        [Test]
        public async Task ResolveBudget_BoundsUpstreamWork_AndPersistsNothingOverBudget()
        {
            var config = new AppConfiguration { RateLimit = new RateLimitConfiguration { AssetImageResolvesPerMinute = 1 } };
            var source = new FakeSource(AssetImageLookup.Found(RealIcon(7)));
            var processor = Processor(new MockAssetRepository(), config, source);

            await processor.LoadImageAsync(70, CancellationToken.None);
            var overBudget = await processor.LoadImageAsync(71, CancellationToken.None);

            Assert.That(source.Calls, Is.EqualTo(1));
            Assert.That(overBudget, Is.EqualTo(MainnetImageProcessor.Placeholder));
            Assert.That(File.Exists(CacheFile(71)), Is.False);
        }

        [Test]
        public async Task UnknownId_IsNotReResolvedOnEveryRequest()
        {
            var source = new FakeSource(AssetImageLookup.NotFound);
            var processor = Processor(source);

            await processor.LoadImageAsync(900, CancellationToken.None);
            await processor.LoadImageAsync(900, CancellationToken.None);
            await processor.LoadImageAsync(900, CancellationToken.None);

            Assert.That(source.Calls, Is.EqualTo(1), "an id no provider knows is remembered in memory, not re-resolved");
        }

        [Test]
        public async Task StaleMissFileOfAnUnknownId_IsDeleted_AndNotReResolvedEveryRequest()
        {
            // older versions wrote a placeholder for every id ever requested
            SeedCache(901, MainnetImageProcessor.Placeholder, TimeSpan.FromDays(3));
            var source = new FakeSource(AssetImageLookup.NotFound);
            var processor = Processor(source);

            await processor.LoadImageAsync(901, CancellationToken.None);
            await processor.LoadImageAsync(901, CancellationToken.None);

            Assert.That(File.Exists(CacheFile(901)), Is.False);
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task NewIdBudgetExhausted_DoesNotStarveRefreshOfCachedIds()
        {
            // random never-seen ids use up their budget; the ALGO placeholder heal must still happen
            var config = new AppConfiguration { RateLimit = new RateLimitConfiguration { AssetImageResolvesPerMinute = 1, AssetImageRefreshesPerMinute = 1 } };
            var icon = RealIcon(20);
            var source = new FakeSource((id, _) => id == 0 ? AssetImageLookup.Found(icon) : AssetImageLookup.NotFound);
            var processor = Processor(new MockAssetRepository(), config, source);
            SeedCache(0, MainnetImageProcessor.Placeholder, TimeSpan.FromDays(2));

            await processor.LoadImageAsync(902, CancellationToken.None);
            await processor.LoadImageAsync(903, CancellationToken.None); // over the new-id budget
            var algo = await processor.LoadImageAsync(0, CancellationToken.None);

            Assert.That(algo, Is.EqualTo(icon));
        }

        [Test]
        public async Task FoundButNotPng_IsAConfirmedMiss()
        {
            var processor = Processor(new FakeSource(AssetImageLookup.Found(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 })));

            await processor.LoadImageAsync(904, CancellationToken.None);

            Assert.That(File.ReadAllBytes(CacheFile(904)), Is.EqualTo(MainnetImageProcessor.MissingIconPlaceholder),
                "a provider that keeps sending a non-PNG body must not be re-queried every hour");
        }

        [Test]
        public async Task StaleIcon_IsFlaggedStale_SoTheHttpLayerDoesNotCacheItForAWeek()
        {
            var oldIcon = RealIcon(21);
            SeedCache(905, oldIcon, TimeSpan.FromDays(8));
            var processor = Processor(new FakeSource(AssetImageLookup.Found(RealIcon(22))));

            var stale = await processor.GetImageAsync(905, CancellationToken.None);
            await processor.WhenResolvedAsync(905);
            var fresh = await processor.GetImageAsync(905, CancellationToken.None);

            Assert.That(stale.IsIcon && stale.IsStale, Is.True);
            Assert.That(fresh.IsIcon && !fresh.IsStale, Is.True);
        }

        [Test]
        public async Task UnitNameSharingFailure_StillReturnsTheFoundIcon()
        {
            var icon = RealIcon(23);
            var repository = new Mock<IAssetRepository>();
            repository.Setup(r => r.GetAssetAsync(It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("elasticsearch down"));

            var image = await Processor(repository.Object, new AppConfiguration(), new FakeSource(AssetImageLookup.Found(icon)))
                .LoadImageAsync(906, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
            Assert.That(File.ReadAllBytes(CacheFile(906)), Is.EqualTo(icon));
        }

        [Test]
        public async Task TinyProviderPng_NeverOverwritesAWorkingCachedIcon()
        {
            var goodIcon = RealIcon(44);
            SeedCache(915, goodIcon, TimeSpan.FromDays(8));
            var tiny = RealIcon(45, length: 90); // e.g. a provider's generic 1x1 "no logo" PNG, or a cut-off body
            var processor = Processor(new FakeSource(AssetImageLookup.Found(tiny)));

            await processor.GetImageAsync(915, CancellationToken.None);
            await processor.WhenResolvedAsync(915);

            Assert.That(File.ReadAllBytes(CacheFile(915)), Is.EqualTo(goodIcon));
        }

        [Test]
        public async Task SmallCachedIcon_CanBeRefreshed()
        {
            var small = RealIcon(46, length: 150);
            SeedCache(916, small, TimeSpan.FromDays(8));
            var source = new FakeSource(AssetImageLookup.Found(small));
            var processor = Processor(source);

            await processor.GetImageAsync(916, CancellationToken.None);
            await processor.WhenResolvedAsync(916);
            var refreshed = await processor.GetImageAsync(916, CancellationToken.None);

            Assert.That(refreshed.IsIcon && !refreshed.IsStale, Is.True, "a small flat-logo icon must not stay stale forever");
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task FoundIconThatCannotBeCached_IsNotReDownloadedOnEveryView()
        {
            // the cache target is a directory, so every save fails (stands in for a full/read-only volume)
            Directory.CreateDirectory(CacheFile(913));
            var source = new FakeSource(AssetImageLookup.Found(RealIcon(43)));
            var processor = Processor(source);

            await processor.LoadImageAsync(913, CancellationToken.None);
            await processor.LoadImageAsync(913, CancellationToken.None);
            await processor.LoadImageAsync(913, CancellationToken.None);

            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task UnexpectedResolutionFailure_BacksOff()
        {
            var source = new FakeSource((_, _) => throw new InvalidOperationException("dependency down"));
            var processor = Processor(source);

            await processor.LoadImageAsync(914, CancellationToken.None);
            await processor.LoadImageAsync(914, CancellationToken.None);

            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task LegacyNonPngCachedIcon_IsStillServedAsAnIcon()
        {
            // older versions cached Tinyman bodies served as image/png without checking the bytes (JPEG/WebP)
            var jpeg = new byte[3000];
            new Random(30).NextBytes(jpeg);
            jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF;
            SeedCache(907, jpeg, TimeSpan.FromDays(1));
            var source = new FakeSource(AssetImageLookup.NoIcon);

            var image = await Processor(source).GetImageAsync(907, CancellationToken.None);

            Assert.That(image.Data, Is.EqualTo(jpeg));
            Assert.That(image.IsIcon && !image.IsStale, Is.True);
            Assert.That(source.Calls, Is.Zero);
        }

        [Test]
        public async Task SlowUpstream_RequestIsAnsweredWithinTheWaitBound_AndTheIconLandsLater()
        {
            var icon = RealIcon(31);
            var source = new FakeSource(AssetImageLookup.Found(icon), delay: MainnetImageProcessor.MaxResolutionWait + TimeSpan.FromSeconds(1));
            var processor = Processor(source);

            var first = await processor.GetImageAsync(908, CancellationToken.None);
            Assert.That(first.Data, Is.EqualTo(MainnetImageProcessor.Placeholder), "a slow upstream must not hold the <img> for the whole resolution");
            Assert.That(first.IsIcon, Is.False);

            await processor.WhenResolvedAsync(908);
            Assert.That(await processor.LoadImageAsync(908, CancellationToken.None), Is.EqualTo(icon));
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task ThrottledProviderAndUnconfirmedNewId_PersistsNothing_AndBacksOffInMemory()
        {
            // Tinyman throttles us (Failed) and Pera doesn't know the id (NotFound): could be a random id
            var tinyman = new FakeSource(AssetImageLookup.Failed);
            var pera = new FakeSource(AssetImageLookup.NotFound);
            var processor = Processor(tinyman, pera);

            await processor.LoadImageAsync(909, CancellationToken.None);
            await processor.LoadImageAsync(909, CancellationToken.None);

            Assert.That(File.Exists(CacheFile(909)), Is.False, "random ids must not create files while a provider throttles us");
            Assert.That(tinyman.Calls, Is.EqualTo(1), "the failed lookup is remembered in memory for the retry interval");
        }

        [Test]
        public async Task ThrottledProviderForAPreviouslyCachedId_StillPersistsTheTransientMiss()
        {
            SeedCache(910, MainnetImageProcessor.Placeholder, TimeSpan.FromHours(2));
            var processor = Processor(new FakeSource(AssetImageLookup.Failed), new FakeSource(AssetImageLookup.NotFound));

            await processor.LoadImageAsync(910, CancellationToken.None);

            Assert.That(File.GetLastWriteTimeUtc(CacheFile(910)), Is.GreaterThan(DateTime.UtcNow.AddMinutes(-1)), "the 1 h retry clock restarts on disk");
        }

        [Test]
        public async Task FirstProviderFails_SecondProviderIconIsUsed()
        {
            var icon = RealIcon(8);

            var image = await Processor(new FakeSource(AssetImageLookup.Failed), new FakeSource(AssetImageLookup.Found(icon)))
                .LoadImageAsync(8, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
        }

        [Test]
        public async Task StaleRealIcon_IsServedImmediately_FailedRefreshKeepsItAndBacksOff()
        {
            var oldIcon = RealIcon(9);
            SeedCache(9, oldIcon, TimeSpan.FromDays(8));
            var source = new FakeSource(AssetImageLookup.Failed, delay: TimeSpan.FromMilliseconds(200));
            var processor = Processor(source);

            var first = await processor.LoadImageAsync(9, CancellationToken.None);
            Assert.That(first, Is.EqualTo(oldIcon), "a stale icon is served right away, not after the refresh");
            await processor.WhenResolvedAsync(9);
            var second = await processor.LoadImageAsync(9, CancellationToken.None);

            Assert.That(second, Is.EqualTo(oldIcon), "a failed refresh must never destroy a working icon");
            Assert.That(source.Calls, Is.EqualTo(1), "after a failed refresh the next attempt waits for the retry interval");
            Assert.That(File.ReadAllBytes(CacheFile(9)), Is.EqualTo(oldIcon));
        }

        [Test]
        public async Task BackedOffStaleIcon_IsStillReportedStale_SoItIsNotCachedForAWeek()
        {
            SeedCache(911, RealIcon(40), TimeSpan.FromDays(8));
            var processor = Processor(new FakeSource(AssetImageLookup.Failed));

            await processor.GetImageAsync(911, CancellationToken.None);
            await processor.WhenResolvedAsync(911);
            var backedOff = await processor.GetImageAsync(911, CancellationToken.None);

            Assert.That(backedOff.IsIcon, Is.True);
            Assert.That(backedOff.IsStale, Is.True, "a failed refresh must not make the stale icon look fresh (week-long Cache-Control)");
        }

        [Test]
        public void ExpiringMarkers_PruneExpiredEntriesBeforeResettingLiveOnes()
        {
            var markers = new ExpiringMarkers(capacity: 3);
            var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
            markers.Set(1, now.AddHours(1), now);    // live
            markers.Set(2, now.AddSeconds(-1), now); // expired
            markers.Set(3, now.AddSeconds(-1), now); // expired

            markers.Set(4, now.AddHours(1), now);    // over capacity: prunes 2 and 3, keeps 1

            Assert.That(markers.IsActive(1, now), Is.True, "live markers survive while expired ones can be pruned");
            Assert.That(markers.IsActive(4, now), Is.True);
            Assert.That(markers.IsActive(2, now), Is.False);
        }

        [Test]
        public async Task StaleRealIcon_SuccessfulBackgroundRefreshReplacesIt()
        {
            var oldIcon = RealIcon(10);
            var newIcon = RealIcon(11);
            SeedCache(10, oldIcon, MainnetImageProcessor.RefreshInterval + TimeSpan.FromMinutes(5));
            var processor = Processor(new FakeSource(AssetImageLookup.Found(newIcon)));

            Assert.That(await processor.LoadImageAsync(10, CancellationToken.None), Is.EqualTo(oldIcon));
            await processor.WhenResolvedAsync(10);

            Assert.That(await processor.LoadImageAsync(10, CancellationToken.None), Is.EqualTo(newIcon));
        }

        [Test]
        public async Task SmallButValidPngIcon_IsAcceptedAndKept()
        {
            // a flat logo can be a ~150-byte PNG; it must never be mistaken for "no icon" and replaced by a placeholder
            var small = RealIcon(12, length: 150);
            var processor = Processor(new FakeSource(AssetImageLookup.Found(small)));

            Assert.That(await processor.LoadImageAsync(12, CancellationToken.None), Is.EqualTo(small));
            Assert.That(File.ReadAllBytes(CacheFile(12)), Is.EqualTo(small));
        }

        [Test]
        public async Task FreshRealIcon_IsServedFromCache()
        {
            var icon = RealIcon(13);
            SeedCache(13, icon, TimeSpan.FromDays(1));
            var source = new FakeSource(AssetImageLookup.Found(RealIcon(14)));

            var image = await Processor(source).LoadImageAsync(13, CancellationToken.None);

            Assert.That(image, Is.EqualTo(icon));
            Assert.That(source.Calls, Is.Zero);
        }

        [Test]
        public async Task IconWrittenByAnotherPodDuringLookup_IsNotOverwrittenByPlaceholder()
        {
            var otherPodsIcon = RealIcon(15);
            SeedCache(15, MainnetImageProcessor.Placeholder, TimeSpan.FromHours(2));
            var source = new FakeSource((_, _) =>
            {
                // another API pod sharing the volume resolves the icon while our provider call fails
                File.WriteAllBytes(CacheFile(15), otherPodsIcon);
                File.SetLastWriteTimeUtc(CacheFile(15), DateTime.UtcNow);
                return AssetImageLookup.Failed;
            });

            var image = await Processor(source).LoadImageAsync(15, CancellationToken.None);

            Assert.That(image, Is.EqualTo(otherPodsIcon));
            Assert.That(File.ReadAllBytes(CacheFile(15)), Is.EqualTo(otherPodsIcon));
        }

        [Test]
        public async Task ConcurrentRequestsForAnExpiredEntry_ResolveUpstreamOnce()
        {
            var icon = RealIcon(16);
            SeedCache(16, MainnetImageProcessor.Placeholder, TimeSpan.FromDays(2));
            var source = new FakeSource(AssetImageLookup.Found(icon), delay: TimeSpan.FromMilliseconds(200));
            var processor = Processor(source);

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => processor.LoadImageAsync(16, CancellationToken.None)));

            Assert.That(results, Has.All.EqualTo(icon));
            Assert.That(source.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task SlowResolutionOfOneAsset_DoesNotBlockAnother()
        {
            // 17 and 17 + 256 would have shared a lock stripe in the earlier design
            var source = new FakeSource((id, _) => AssetImageLookup.Found(RealIcon((int)(id % 1000))),
                id => id == 17 ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
            var processor = Processor(source);

            var slow = processor.LoadImageAsync(17, CancellationToken.None);
            var fast = processor.LoadImageAsync(17 + 256, CancellationToken.None);
            var first = await Task.WhenAny(slow, fast);

            Assert.That(first, Is.SameAs(fast));
            await slow;
        }

        [Test]
        public void SaveFailure_DoesNotThrow()
        {
            // the target path is an existing directory, so the rename fails
            var loader = new FilesystemImageLoader(_root);
            Directory.CreateDirectory(Path.Combine(_root, "blocked.png"));

            Assert.That(async () => await loader.SaveImageAsync("blocked.png", RealIcon(18)), Throws.Nothing);
            Assert.That(Directory.EnumerateFiles(Path.Combine(_root, FilesystemImageLoader.TempFolderName)), Is.Empty, "no temp file is left behind");
        }

        [Test]
        public void OrphanedTempFiles_AreSwept()
        {
            var tempDir = Path.Combine(_root, FilesystemImageLoader.TempFolderName);
            Directory.CreateDirectory(tempDir);
            var orphan = Path.Combine(tempDir, "0.png.abc.tmp");
            var inProgress = Path.Combine(tempDir, "1.png.def.tmp");
            File.WriteAllBytes(orphan, new byte[] { 1 });
            File.WriteAllBytes(inProgress, new byte[] { 1 });
            File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-2));

            new FilesystemImageLoader(_root).SweepTempFiles(TimeSpan.FromHours(1));

            Assert.That(File.Exists(orphan), Is.False);
            Assert.That(File.Exists(inProgress), Is.True);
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
