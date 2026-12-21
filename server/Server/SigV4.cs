// AWS Signature Version 4 (the Authorization header) for the S3 API, as R2 takes it. The algorithm is AWS's, "Authenticating Requests: Using the Authorization Header
// (AWS Signature Version 4)"; SigV4Tests reproduces AWS's published examples.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Resurgence.Server;

public static class SigV4
{
    public const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>RFC 3986 percent-encoding of the UTF-8 bytes: only A-Z a-z 0-9 - _ . ~ stay; `keepSlash` leaves `/` (an object key as a path).</summary>
    public static string Encode(string text, bool keepSlash = false)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var b in Encoding.UTF8.GetBytes(text))
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' || keepSlash && b == (byte)'/')
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>`name=value` pairs, each side encoded, sorted by encoded name then value, joined by `&amp;`: the canonical query, and the query the request is sent with.</summary>
    public static string Query(IEnumerable<(string Name, string Value)> query) =>
        string.Join('&', query.Select(q => (Name: Encode(q.Name), Value: Encode(q.Value)))
            .OrderBy(q => q.Name, StringComparer.Ordinal).ThenBy(q => q.Value, StringComparer.Ordinal).Select(q => $"{q.Name}={q.Value}"));

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>The `x-amz-date` value: `20130524T000000Z`.</summary>
    public static string Stamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The value of the `Authorization` header. <paramref name="path"/> is the raw (not encoded) absolute path; <paramref name="headers"/> are the headers to sign, all of them
    /// (`host`, `x-amz-date`, and `x-amz-content-sha256` for S3 among them; names in any case) and as they are sent; <paramref name="payloadSha256"/> the hex SHA-256 of the body, the value of `x-amz-content-sha256`.</summary>
    public static string Authorization(string accessKeyId, string secretAccessKey, string region, string service, string method, string path,
        IEnumerable<(string Name, string Value)> query, IEnumerable<(string Name, string Value)> headers, string payloadSha256, DateTime utc)
    {
        var signed = headers.Select(h => (Name: h.Name.ToLowerInvariant(), Value: string.Join(' ', h.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))))
            .OrderBy(h => h.Name, StringComparer.Ordinal).ToList();
        var names = string.Join(';', signed.Select(h => h.Name));
        var canonical = $"{method}\n{Encode(path, keepSlash: true)}\n{Query(query)}\n{string.Concat(signed.Select(h => $"{h.Name}:{h.Value}\n"))}\n{names}\n{payloadSha256}";
        var stamp = Stamp(utc);
        var scope = $"{stamp[..8]}/{region}/{service}/aws4_request";
        var toSign = $"{Algorithm}\n{stamp}\n{scope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonical))}";
        var key = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), stamp[..8]), region), service), "aws4_request");
        return $"{Algorithm} Credential={accessKeyId}/{scope}, SignedHeaders={names}, Signature={Convert.ToHexStringLower(Hmac(key, toSign))}";
    }

    static byte[] Hmac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
}
