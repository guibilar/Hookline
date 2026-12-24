using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Hookline.Core.Security;

/// <summary>Encrypts the endpoint secrets. Layout: nonce (12 bytes), tag (16 bytes), ciphertext.</summary>
/// <remarks>The endpoint id is authenticated too, so a ciphertext does not work on another endpoint.</remarks>
public sealed class SecretProtector(IOptions<HooklineOptions> options)
{
    private readonly byte[] _key = Convert.FromBase64String(options.Value.MasterKey);

    public byte[] Protect(Guid endpointId, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var result = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16), endpointId.ToByteArray());
        return result;
    }

    public string Unprotect(Guid endpointId, byte[] data)
    {
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain, endpointId.ToByteArray());
        return Encoding.UTF8.GetString(plain);
    }
}
