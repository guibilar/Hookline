using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hookline.Core.Security;

/// <summary>Signs and verifies messages in the Standard Webhooks format (https://www.standardwebhooks.com).</summary>
public static class WebhookSignature
{
    public const string IdHeader = "webhook-id";
    public const string TimestampHeader = "webhook-timestamp";
    public const string SignatureHeader = "webhook-signature";
    private const string SecretPrefix = "whsec_";

    public static string NewSecret() => SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>One signature per secret, with a space between them. A receiver accepts the message if one matches.</summary>
    public static string Sign(IEnumerable<string> secrets, string id, long timestamp, string body) =>
        string.Join(' ', secrets.Select(s => "v1," + Convert.ToBase64String(Compute(s, id, timestamp, body))));

    /// <param name="tolerance">The largest permitted age of the message. It stops a replay by an attacker.</param>
    public static bool Verify(string secret, string? id, string? timestamp, string? signatures, string body,
        DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures) ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        if (Math.Abs((decimal)now.ToUnixTimeSeconds() - seconds) > (decimal)(tolerance ?? TimeSpan.FromMinutes(5)).TotalSeconds)
            return false;

        var expected = Compute(secret, id, seconds, body);
        Span<byte> actual = stackalloc byte[32];
        foreach (var part in signatures.Split(' '))
        {
            if (part.StartsWith("v1,", StringComparison.Ordinal) &&
                Convert.TryFromBase64String(part[3..], actual, out var length) && length == 32 &&
                CryptographicOperations.FixedTimeEquals(actual, expected))
                return true;
        }
        return false;
    }

    private static byte[] Compute(string secret, string id, long timestamp, string body)
    {
        var key = Convert.FromBase64String(secret.StartsWith(SecretPrefix, StringComparison.Ordinal)
            ? secret[SecretPrefix.Length..] : secret);
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{id}.{timestamp}.{body}")));
    }
}
