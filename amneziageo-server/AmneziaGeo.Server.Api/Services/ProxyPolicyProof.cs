using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Dal;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;

namespace AmneziaGeo.Server.Api.Services;

internal static class ProxyPolicyProof
{
    internal static string Sign(
        ProxySourceEntity identity,
        ProxySourceProof proof,
        IReadOnlyList<ProxyItemV2> items,
        bool automatic,
        bool useProxyByDefault,
        JsonSerializerOptions json)
    {
        var document = JsonSerializer.SerializeToElement(items, json);
        var body = Body(identity.Source, proof.Issuer, automatic, useProxyByDefault, document);
        var digest = SHA256.HashData(body);
        var bytes = Convert.FromBase64String(identity.IdentityKey);
        try
        {
            var key = PrivateKeyFactory.CreateKey(bytes);
            var algorithm = new Sha256Digest();
            var nonce = new HMacDsaKCalculator(algorithm);
            var signer = new ECDsaSigner(nonce);
            signer.Init(true, key);
            var parts = signer.GenerateSignature(digest);
            var first = BigIntegers.AsUnsignedByteArray(32, parts[0]);
            var second = BigIntegers.AsUnsignedByteArray(32, parts[1]);
            var signature = new byte[64];
            first.CopyTo(signature, 0);
            second.CopyTo(signature, first.Length);
            return Convert.ToBase64String(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static byte[] Body(
        string source,
        string issuer,
        bool automatic,
        bool useProxyByDefault,
        JsonElement items)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Canonical(writer, items);
        }

        var hash = SHA256.HashData(buffer.WrittenSpan);
        var digest = Convert.ToBase64String(hash);
        var normalized = Guid.Parse(source).ToString("D");
        var mode = automatic ? "1" : "0";
        var enabled = useProxyByDefault ? "1" : "0";
        return Encoding.UTF8.GetBytes($"amneziageo.proxy-policy.v1\n{normalized}\n{issuer}\n{mode}\n{enabled}\n{digest}");
    }

    private static void Canonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Canonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Canonical(writer, item);
                }
                writer.WriteEndArray();
                break;

            default:
                value.WriteTo(writer);
                break;
        }
    }
}
