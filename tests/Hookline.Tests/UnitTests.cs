using System.Net;
using System.Text;
using Hookline.Core;
using Hookline.Core.Delivery;
using Hookline.Core.Security;
using Microsoft.Extensions.Options;

namespace Hookline.Tests;

public class SignatureTests
{
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string Body = "{\"test\":\"é ok\"}";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1614265330);

    [Fact]
    public void Matches_the_official_library() =>
        // The value comes from the npm package "standardwebhooks".
        Assert.Equal("v1,53xjc36kQcxPnprM8zpeSiuqp/HehjJtKZCpC3f2ufc=", WebhookSignature.Sign([Secret], "msg_1", 1614265330, Body));

    [Fact]
    public void Accepts_a_valid_message_and_either_secret_of_a_rotation()
    {
        var other = WebhookSignature.NewSecret();
        var signatures = WebhookSignature.Sign([other, Secret], "msg_1", 1614265330, Body);
        Assert.True(WebhookSignature.Verify(Secret, "msg_1", "1614265330", signatures, Body, Now));
        Assert.True(WebhookSignature.Verify(other, "msg_1", "1614265330", signatures, Body, Now));
        Assert.False(WebhookSignature.Verify(WebhookSignature.NewSecret(), "msg_1", "1614265330", signatures, Body, Now));
    }

    [Theory]
    [InlineData("msg_2", "1614265330", Body, 0)]
    [InlineData("msg_1", "1614265331", Body, 0)]
    [InlineData("msg_1", "1614265330", Body + " ", 0)]
    [InlineData("msg_1", "1614265330", Body, 301)]
    [InlineData("msg_1", "1614265330", Body, -301)]
    [InlineData("msg_1", "x", Body, 0)]
    [InlineData("msg_1", "9223372036854775807", Body, 0)]
    [InlineData(null, null, Body, 0)]
    public void Rejects_a_changed_or_old_message(string? id, string? timestamp, string body, int secondsLater)
    {
        var signature = WebhookSignature.Sign([Secret], "msg_1", 1614265330, Body);
        Assert.False(WebhookSignature.Verify(Secret, id, timestamp, signature, body, Now.AddSeconds(secondsLater)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1,")]
    [InlineData("v1,AAAA")]
    [InlineData("v1,not base64")]
    [InlineData("v2,AAAA")]
    public void Rejects_a_bad_signature_header(string header) =>
        Assert.False(WebhookSignature.Verify(Secret, "msg_1", "1614265330", header, Body, Now));
}

public class AddressGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("100.100.100.200")] // cloud metadata (Alibaba)
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("2002:7f00:1::")]
    public void Blocks_internal_addresses(string address) => Assert.False(AddressGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:1.1.1.1")]
    public void Permits_public_addresses(string address) => Assert.True(AddressGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://example.com/", false)]
    [InlineData("ftp://example.com/", false)]
    [InlineData("/hook", false)]
    [InlineData("https://user:pass@example.com/", false)]
    [InlineData("https://10.0.0.1/", false)]
    [InlineData("https://2130706433/", false)] // 127.0.0.1 as one number
    [InlineData("https://0x7f.1/", false)]
    [InlineData("https://[::1]/", false)]
    [InlineData("https://example.com/hook", true)]
    public void Checks_the_url(string url, bool valid)
    {
        var guard = new AddressGuard(new DnsHostResolver(), Options.Create(new HooklineOptions()));
        Assert.Equal(valid, guard.CheckUrl(url) is null);
    }
}

public class OtherUnitTests
{
    [Fact]
    public void Backoff_doubles_to_the_maximum_and_jitter_takes_up_to_half()
    {
        TimeSpan first = TimeSpan.FromSeconds(5), max = TimeSpan.FromSeconds(60);
        Assert.Equal([5, 10, 20, 40, 60, 60], Enumerable.Range(1, 6).Select(n => Backoff.Delay(n, first, max, 0).TotalSeconds));
        Assert.Equal(2.5, Backoff.Delay(1, first, max, 1).TotalSeconds);
        Assert.Equal(max, Backoff.Delay(5000, first, max, 0));
    }

    [Fact]
    public void A_secret_is_encrypted_and_belongs_to_one_endpoint()
    {
        var protector = new SecretProtector(Options.Create(new HooklineOptions { MasterKey = Convert.ToBase64String(new byte[32]) }));
        var id = Guid.NewGuid();
        var data = protector.Protect(id, "whsec_abc");
        Assert.DoesNotContain("whsec_abc", Encoding.UTF8.GetString(data));
        Assert.Equal("whsec_abc", protector.Unprotect(id, data));
        Assert.ThrowsAny<Exception>(() => protector.Unprotect(Guid.NewGuid(), data));
    }

    [Fact]
    public void Settings_with_a_lease_that_is_too_short_are_refused()
    {
        var options = new HooklineOptions { ConnectionString = "x", MasterKey = Convert.ToBase64String(new byte[32]) };
        Assert.Null(options.Validate());
        options.Lease = options.RequestTimeout;
        Assert.Contains("Lease", options.Validate());
    }

    [Fact]
    public void Settings_with_a_time_that_is_not_positive_are_refused()
    {
        HooklineOptions Options() => new() { ConnectionString = "x", MasterKey = Convert.ToBase64String(new byte[32]) };
        var (timeout, cooldown, retention) = (Options(), Options(), Options());
        timeout.RequestTimeout = TimeSpan.Zero;
        cooldown.CircuitCooldown = TimeSpan.FromSeconds(-5);
        retention.Retention = TimeSpan.FromDays(-1);
        foreach (var options in new[] { timeout, cooldown, retention }) Assert.Contains("must be positive", options.Validate());
    }

    [Fact]
    public void Tenants_share_a_worker_and_leave_room_for_the_next_one()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var none = new Dictionary<Guid, int>();
        Assert.Equal(100, FairShare.Divide(200, none, [a])[a]);
        Assert.Equal((66, 66), (FairShare.Divide(200, none, [a, b])[a], FairShare.Divide(200, none, [a, b])[b]));
        // A holds its half. B gets half of the rest.
        var running = new Dictionary<Guid, int> { [a] = 100 };
        Assert.True(FairShare.IsFull(100, 100));
        Assert.Equal((0, 50), (FairShare.Divide(100, running, [a, b])[a], FairShare.Divide(100, running, [a, b])[b]));
        // The last place goes to a tenant that has none, also in a worker with one place.
        Assert.Equal((0, 1), (FairShare.Divide(1, running, [a, b])[a], FairShare.Divide(1, running, [a, b])[b]));
        Assert.Equal(1, FairShare.Divide(1, none, [a])[a]);
        Assert.False(FairShare.IsFull(1, 0));
    }
}
