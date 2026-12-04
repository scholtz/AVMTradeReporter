using AVMTradeReporter.Middleware;
using AVMTradeReporter.Model.Configuration;
using Microsoft.AspNetCore.Http;
using System.Net;
using System.Security.Claims;

namespace AVMTradeReporterTests.Middleware
{
    public class ApiRateLimitPartitionerTests
    {
        private static DefaultHttpContext Request(string path, string ip = "203.0.113.10", string? authenticatedAddress = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            if (authenticatedAddress != null)
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, authenticatedAddress) }, "AlgorandAuthentication"));
            }
            return context;
        }

        [Test]
        public void AssetImages_HaveTheirOwnPerIpBucket_SeparateFromTheAnonymousApi()
        {
            var config = new AppConfiguration();

            var image = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/0"), config);
            var anon = ApiRateLimitPartitioner.GetPartition(Request("/api/asset"), config);

            Assert.That(image.PartitionKey, Is.EqualTo("image:203.0.113.10"));
            Assert.That(anon.PartitionKey, Is.EqualTo("anon:203.0.113.10"));
        }

        [Test]
        public void AssetImages_StayInTheImageBucket_EvenWithAnArc14Token()
        {
            var partition = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/31566704", authenticatedAddress: "ADDR"), new AppConfiguration());

            Assert.That(partition.PartitionKey, Is.EqualTo("image:203.0.113.10"));
        }

        [Test]
        public void AuthenticatedCallers_ArePartitionedByAddress()
        {
            var partition = ApiRateLimitPartitioner.GetPartition(Request("/api/pool", authenticatedAddress: "ADDR"), new AppConfiguration());

            Assert.That(partition.PartitionKey, Is.EqualTo("auth:ADDR"));
        }

        [Test]
        public void CoinGeckoAndHealth_KeepTheirBuckets()
        {
            var config = new AppConfiguration();

            Assert.That(ApiRateLimitPartitioner.GetPartition(Request("/api/coingecko/latest-block"), config).PartitionKey, Is.EqualTo("coingecko:203.0.113.10"));
            Assert.That(ApiRateLimitPartitioner.GetPartition(Request("/health"), config).PartitionKey, Is.EqualTo("health"));
        }

        [Test]
        public void DifferentClientIps_GetDifferentImageBuckets()
        {
            var config = new AppConfiguration();

            var a = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/0", "203.0.113.10"), config);
            var b = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/0", "198.51.100.20"), config);

            Assert.That(a.PartitionKey, Is.Not.EqualTo(b.PartitionKey));
        }

        [Test]
        public void ImageBucket_AdmitsAPageFullOfIcons_WhereTheOldSharedBudgetRejectedThem()
        {
            // One Assets page renders ~100 icons; the old shared 60/min anonymous budget rejected the rest with 429.
            var config = new AppConfiguration();
            var partition = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/0"), config);
            using var limiter = partition.Factory(partition.PartitionKey);

            var admitted = 0;
            for (var i = 0; i < 200; i++)
            {
                using var lease = limiter.AttemptAcquire();
                if (lease.IsAcquired) admitted++;
            }

            Assert.That(admitted, Is.EqualTo(200));
            Assert.That(config.RateLimit.AssetImagePerMinute, Is.GreaterThan(config.RateLimit.AnonymousPerMinute));
        }

        private sealed class ManualTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        [Test]
        public void RejectionLog_IsSampled_AndReportsSuppressedCount()
        {
            var time = new ManualTime();
            var log = new RateLimitRejectionLog(time);

            Assert.That(log.ShouldLog(out var first), Is.True, "the first rejection is logged");
            Assert.That(first, Is.Zero);
            for (var i = 0; i < 1000; i++)
            {
                Assert.That(log.ShouldLog(out _), Is.False, "a flood within the interval is not logged line by line");
            }

            time.Now += RateLimitRejectionLog.Interval;
            Assert.That(log.ShouldLog(out var suppressed), Is.True);
            Assert.That(suppressed, Is.EqualTo(1000));
        }

        [Test]
        public void SendingAToken_NeverShrinksTheBudget()
        {
            var limits = new RateLimitConfiguration();

            Assert.That(limits.AuthenticatedPerMinute, Is.GreaterThanOrEqualTo(limits.AnonymousPerMinute));

            // enforced in code too, not only by the defaults
            var config = new AppConfiguration { RateLimit = new RateLimitConfiguration { AnonymousPerMinute = 5, AuthenticatedPerMinute = 2 } };
            var partition = ApiRateLimitPartitioner.GetPartition(Request("/api/pool", authenticatedAddress: "ADDR"), config);
            using var limiter = partition.Factory(partition.PartitionKey);
            var admitted = 0;
            for (var i = 0; i < 10; i++)
            {
                using var lease = limiter.AttemptAcquire();
                if (lease.IsAcquired) admitted++;
            }
            Assert.That(admitted, Is.EqualTo(5));
        }

        [Test]
        public void Budgets_AreConfigurable()
        {
            var config = new AppConfiguration { RateLimit = new RateLimitConfiguration { AssetImagePerMinute = 2 } };
            var partition = ApiRateLimitPartitioner.GetPartition(Request("/api/asset/image/0"), config);
            using var limiter = partition.Factory(partition.PartitionKey);

            using var first = limiter.AttemptAcquire();
            using var second = limiter.AttemptAcquire();
            using var third = limiter.AttemptAcquire();

            Assert.That(first.IsAcquired && second.IsAcquired, Is.True);
            Assert.That(third.IsAcquired, Is.False);
        }
    }
}
