using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Paymos.Nop.Core;

/// <summary>
/// Canonical Paymos Merchant API v1 request signing, RFC 3986 query canonicalization,
/// and strict path/credential validation.
/// </summary>
public static class PaymosCrypto
{
    public static void ValidateApiKey(string? apiKey)
    {
        if (string.IsNullOrEmpty(apiKey))
            throw new ArgumentException("API key is required.", nameof(apiKey));

        foreach (var ch in apiKey)
        {
            // Strictly printable ASCII without whitespace (0x20) or ':'.
            if (ch < 0x21 || ch > 0x7E || ch == ':')
                throw new ArgumentException("API key must contain only printable ASCII characters without whitespace or ':'.", nameof(apiKey));
        }
    }

    public static void ValidateApiSecret(string? apiSecret)
    {
        if (string.IsNullOrWhiteSpace(apiSecret) || PaymosValidation.ContainsNullOrControl(apiSecret))
            throw new ArgumentException("API secret is required and cannot contain control or NUL characters.", nameof(apiSecret));
    }

    /// <summary>
    /// Validates a request path, rejecting missing leading slash, query/fragment injection,
    /// control characters, whitespace, backslashes, double slashes, path traversal segments,
    /// and percent-encoded dots (%2e / %2E).
    /// </summary>
    public static void ValidatePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
            throw new ArgumentException("Request path must start with '/'.", nameof(path));

        foreach (var ch in path)
        {
            if (ch <= 0x20 || ch >= 0x7F || ch == '?' || ch == '#' || ch == '\\')
                throw new ArgumentException("Request path contains disallowed or non-ASCII characters.", nameof(path));
        }

        if (path.Contains("//", StringComparison.Ordinal))
            throw new ArgumentException("Request path cannot contain empty segments ('//').", nameof(path));

        if (path.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%00", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Request path cannot contain percent-encoded dots, backslashes, or NUL bytes.", nameof(path));
        }

        var segments = path.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment is "." or "..")
                throw new ArgumentException("Request path cannot contain traversal segments ('.' or '..').", nameof(path));
        }
    }

    /// <summary>
    /// Encodes a string according to RFC 3986 unreserved characters (A-Z, a-z, 0-9, '-', '.', '_', '~').
    /// Preserves '+' as '%2B', space as '%20', and '/' as '%2F'.
    /// </summary>
    public static string EncodeRfc3986(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (PaymosValidation.ContainsNullByte(value))
            throw new ArgumentException("Value cannot contain NUL bytes.", nameof(value));

        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (IsRfc3986Unreserved(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%');
                builder.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    public static string EncodePathSegment(string value)
    {
        PaymosValidation.ValidateResourceId(value, nameof(value));
        var encoded = EncodeRfc3986(value);
        if (encoded is "." or "..")
            throw new ArgumentException("Path segment cannot be a traversal segment.", nameof(value));
        return encoded;
    }

    /// <summary>
    /// Builds a canonical RFC 3986 query string sorted by key (Ordinal) and sorted by value (Ordinal)
    /// for repeated keys. Returns empty string if no parameters; otherwise includes leading '?'.
    /// </summary>
    public static string BuildCanonicalQuery(IEnumerable<KeyValuePair<string, string>>? parameters)
    {
        if (parameters is null)
            return "";

        var grouped = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in parameters)
        {
            if (string.IsNullOrEmpty(pair.Key) || PaymosValidation.ContainsNullByte(pair.Key))
                throw new ArgumentException("Query parameter key cannot be empty or contain NUL bytes.", nameof(parameters));
            if (pair.Value is null || PaymosValidation.ContainsNullByte(pair.Value))
                throw new ArgumentException($"Query parameter '{pair.Key}' cannot be null or contain NUL bytes.", nameof(parameters));

            if (!grouped.TryGetValue(pair.Key, out var values))
            {
                values = [];
                grouped[pair.Key] = values;
            }
            values.Add(pair.Value);
        }

        if (grouped.Count == 0)
            return "";

        var parts = new List<string>();
        foreach (var (key, values) in grouped)
        {
            values.Sort(StringComparer.Ordinal);
            var encodedKey = EncodeRfc3986(key);
            foreach (var value in values)
            {
                parts.Add($"{encodedKey}={EncodeRfc3986(value)}");
            }
        }

        return "?" + string.Join("&", parts);
    }

    public static string BuildCanonicalQuery(IReadOnlyDictionary<string, object?>? filters)
    {
        if (filters is null || filters.Count == 0)
            return "";

        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var (key, rawValue) in filters)
        {
            if (rawValue is null)
                continue;

            switch (rawValue)
            {
                case string scalar:
                    if (scalar.Length == 0)
                        throw new ArgumentException($"Query parameter '{key}' cannot be empty.", nameof(filters));
                    pairs.Add(new KeyValuePair<string, string>(key, scalar));
                    break;
                case int intScalar:
                    pairs.Add(new KeyValuePair<string, string>(key, intScalar.ToString(CultureInfo.InvariantCulture)));
                    break;
                case long longScalar:
                    pairs.Add(new KeyValuePair<string, string>(key, longScalar.ToString(CultureInfo.InvariantCulture)));
                    break;
                case IEnumerable<string> repeated:
                    var count = 0;
                    foreach (var item in repeated)
                    {
                        if (string.IsNullOrEmpty(item))
                            throw new ArgumentException($"Query parameter '{key}' cannot contain empty values.", nameof(filters));
                        pairs.Add(new KeyValuePair<string, string>(key, item));
                        count++;
                    }
                    if (count == 0)
                        throw new ArgumentException($"Query parameter '{key}' cannot be empty.", nameof(filters));
                    break;
                default:
                    throw new ArgumentException($"Unsupported query parameter type for '{key}'.", nameof(filters));
            }
        }

        return BuildCanonicalQuery(pairs);
    }

    /// <summary>
    /// Computes lowercase hex SHA-256 of body bytes, or EMPTY STRING ("") when the request has no body.
    /// </summary>
    public static string ComputeBodyHash(ReadOnlySpan<byte> bodyBytes)
    {
        if (bodyBytes.IsEmpty)
            return "";

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bodyBytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string BuildStringToSign(
        string timestamp,
        string method,
        string path,
        string query = "",
        string body = "")
    {
        var bodyBytes = string.IsNullOrEmpty(body) ? ReadOnlySpan<byte>.Empty : Encoding.UTF8.GetBytes(body);
        return BuildStringToSign(timestamp, method, path, query, bodyBytes);
    }

    public static string BuildStringToSign(
        string timestamp,
        string method,
        string path,
        string query,
        ReadOnlySpan<byte> bodyBytes)
    {
        ValidateTimestamp(timestamp);
        if (string.IsNullOrWhiteSpace(method) || PaymosValidation.ContainsNullOrControl(method))
            throw new ArgumentException("HTTP method is required.", nameof(method));
        ValidatePath(path);

        query ??= "";
        if (query.Length > 0)
        {
            if (query[0] != '?' || PaymosValidation.ContainsNullOrControl(query) || query.IndexOf('#') >= 0)
                throw new ArgumentException("Canonical query must be empty or begin with '?' without control chars or fragments.", nameof(query));
        }

        var bodyHash = ComputeBodyHash(bodyBytes);
        return $"{timestamp}\n{method.ToUpperInvariant()}\n{path}\n{query}\n{bodyHash}";
    }

    public static string Sign(string apiSecret, string stringToSign)
    {
        ValidateApiSecret(apiSecret);
        ArgumentNullException.ThrowIfNull(stringToSign);

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var signatureBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign));
        return Convert.ToBase64String(signatureBytes);
    }

    public static string BuildAuthorizationHeader(
        string apiKey,
        string apiSecret,
        string timestamp,
        string method,
        string path,
        string query = "",
        string body = "")
    {
        var bodyBytes = string.IsNullOrEmpty(body) ? ReadOnlySpan<byte>.Empty : Encoding.UTF8.GetBytes(body);
        return BuildAuthorizationHeader(apiKey, apiSecret, timestamp, method, path, query, bodyBytes);
    }

    public static string BuildAuthorizationHeader(
        string apiKey,
        string apiSecret,
        string timestamp,
        string method,
        string path,
        string query,
        ReadOnlySpan<byte> bodyBytes)
    {
        ValidateApiKey(apiKey);
        ValidateApiSecret(apiSecret);
        var stringToSign = BuildStringToSign(timestamp, method, path, query, bodyBytes);
        var signature = Sign(apiSecret, stringToSign);
        return $"{PaymosConstants.AuthorizationScheme} {apiKey}:{signature}";
    }

    private static void ValidateTimestamp(string? timestamp)
    {
        if (string.IsNullOrEmpty(timestamp) || timestamp.Length > 12 || timestamp[0] == '0')
            throw new ArgumentException("Request timestamp must be a positive Unix epoch integer string.", nameof(timestamp));

        foreach (var ch in timestamp)
        {
            if (ch is < '0' or > '9')
                throw new ArgumentException("Request timestamp must contain ASCII digits only.", nameof(timestamp));
        }
    }

    private static bool IsRfc3986Unreserved(byte b) =>
        b is (>= (byte)'A' and <= (byte)'Z')
            or (>= (byte)'a' and <= (byte)'z')
            or (>= (byte)'0' and <= (byte)'9')
            or (byte)'-'
            or (byte)'.'
            or (byte)'_'
            or (byte)'~';
}
