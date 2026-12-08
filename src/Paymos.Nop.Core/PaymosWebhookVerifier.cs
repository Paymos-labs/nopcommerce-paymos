using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Paymos.Nop.Core;

/// <summary>
/// Strict verifier for Paymos webhook deliveries signed with <c>X-Webhook-Signature: t={unix},v1={hex}</c>.
/// Verifies cryptographic signatures over exact raw request bytes BEFORE any UTF-8 or JSON decoding.
/// </summary>
public sealed class PaymosWebhookVerifier
{
    private const int MaxSignatureEntries = 16;
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly byte[] _secret;
    private readonly long _toleranceSeconds;

    public PaymosWebhookVerifier(string secret, int toleranceSeconds = PaymosConstants.DefaultWebhookToleranceSeconds)
    {
        if (string.IsNullOrWhiteSpace(secret) || PaymosValidation.ContainsNullOrControl(secret))
            throw new ArgumentException("Webhook secret is required and cannot contain control or NUL characters.", nameof(secret));

        if (toleranceSeconds < 0 || toleranceSeconds > PaymosConstants.MaxWebhookToleranceSeconds)
            throw new ArgumentOutOfRangeException(
                nameof(toleranceSeconds),
                $"Webhook tolerance must be between 0 and {PaymosConstants.MaxWebhookToleranceSeconds} seconds.");

        _secret = Encoding.UTF8.GetBytes(secret);
        _toleranceSeconds = toleranceSeconds;
    }

    public bool Verify(string? signatureHeader, ReadOnlySpan<byte> rawBody, DateTimeOffset? now = null)
    {
        try
        {
            AssertValid(signatureHeader, rawBody, now);
            return true;
        }
        catch (PaymosException)
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies header format, timestamp tolerance, and HMAC-SHA256 signature over exact raw body bytes.
    /// </summary>
    public void AssertValid(string? signatureHeader, ReadOnlySpan<byte> rawBody, DateTimeOffset? now = null)
    {
        var (timestampString, timestamp, signatures) = ParseSignatureHeader(signatureHeader);

        if (timestamp < MinUnixSeconds || timestamp > MaxUnixSeconds)
            throw new PaymosWebhookTimestampException("Webhook timestamp is outside the representable range.");

        var currentSeconds = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var skew = currentSeconds >= timestamp
            ? currentSeconds - timestamp
            : timestamp - currentSeconds;

        if (skew > _toleranceSeconds)
            throw new PaymosWebhookTimestampException("Webhook timestamp is outside the allowed tolerance.");

        var prefix = Encoding.ASCII.GetBytes(timestampString + ".");
        var signedPayload = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload.AsSpan(prefix.Length));

        using var hmac = new HMACSHA256(_secret);
        var expectedDigest = hmac.ComputeHash(signedPayload);

        var matched = false;
        Span<byte> candidateDigest = stackalloc byte[32];
        foreach (var hexSignature in signatures)
        {
            DecodeLowercaseHex32(hexSignature, candidateDigest);
            if (CryptographicOperations.FixedTimeEquals(expectedDigest, candidateDigest))
                matched = true;
        }

        if (!matched)
            throw new PaymosWebhookSignatureException("Webhook signature does not match raw payload.");
    }

    /// <summary>
    /// Verifies the raw webhook payload first, then parses and validates the JSON object envelope.
    /// </summary>
    public PaymosWebhookEvent VerifyAndParseEvent(
        string? signatureHeader,
        ReadOnlySpan<byte> rawBody,
        DateTimeOffset? now = null)
    {
        // Step 1: Verify cryptographic signature over exact raw bytes BEFORE any UTF-8 or JSON decode.
        AssertValid(signatureHeader, rawBody, now);

        // Step 2: Parse JSON and require a JSON object root with canonical Paymos envelope fields.
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawBody.ToArray());
        }
        catch (JsonException error)
        {
            throw new PaymosWebhookPayloadException("Paymos webhook body is not valid JSON.", error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new PaymosWebhookPayloadException("Paymos webhook payload root must be a JSON object.");

            if (!root.TryGetProperty("event_id", out var eventIdProp)
                || eventIdProp.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(eventIdProp.GetString()))
            {
                throw new PaymosWebhookPayloadException("Paymos webhook envelope is missing a valid 'event_id'.");
            }

            if (!root.TryGetProperty("event_type", out var eventTypeProp)
                || eventTypeProp.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(eventTypeProp.GetString()))
            {
                throw new PaymosWebhookPayloadException("Paymos webhook envelope is missing a valid 'event_type'.");
            }

            if (!root.TryGetProperty("version", out var versionProp)
                || versionProp.ValueKind != JsonValueKind.Number
                || !versionProp.TryGetInt32(out var version)
                || version < 1)
            {
                throw new PaymosWebhookPayloadException("Paymos webhook envelope is missing a valid positive integer 'version'.");
            }

            if (!root.TryGetProperty("occurred_at", out var occurredAtProp)
                || occurredAtProp.ValueKind != JsonValueKind.Number
                || !occurredAtProp.TryGetInt64(out var occurredAt)
                || occurredAt < 0)
            {
                throw new PaymosWebhookPayloadException("Paymos webhook envelope is missing a valid non-negative 'occurred_at'.");
            }

            if (!root.TryGetProperty("data", out var dataProp)
                || dataProp.ValueKind != JsonValueKind.Object)
            {
                throw new PaymosWebhookPayloadException("Paymos webhook envelope is missing a JSON object 'data' field.");
            }

            return new PaymosWebhookEvent
            {
                EventId = eventIdProp.GetString()!,
                EventType = eventTypeProp.GetString()!,
                Version = version,
                OccurredAt = occurredAt,
                Data = dataProp.Clone(),
            };
        }
    }

    /// <summary>
    /// Verifies the raw webhook payload first, then parses and returns the cloned JSON object root.
    /// </summary>
    public JsonElement VerifyAndParseJsonObject(
        string? signatureHeader,
        ReadOnlySpan<byte> rawBody,
        DateTimeOffset? now = null)
    {
        AssertValid(signatureHeader, rawBody, now);

        try
        {
            using var document = JsonDocument.Parse(rawBody.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new PaymosWebhookPayloadException("Paymos webhook payload root must be a JSON object.");
            return document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            throw new PaymosWebhookPayloadException("Paymos webhook body is not valid JSON.", error);
        }
    }

    /// <summary>
    /// Computes a canonical lowercase hex v1 signature for a timestamp and raw body (helper for testing).
    /// </summary>
    public static string ComputeV1Signature(string secret, long timestamp, ReadOnlySpan<byte> rawBody)
    {
        if (string.IsNullOrWhiteSpace(secret))
            throw new ArgumentException("Secret is required.", nameof(secret));
        if (timestamp <= 0)
            throw new ArgumentOutOfRangeException(nameof(timestamp), "Timestamp must be strictly positive.");

        var prefix = Encoding.ASCII.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + ".");
        var payload = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(payload, 0);
        rawBody.CopyTo(payload.AsSpan(prefix.Length));

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static (string TimestampString, long Timestamp, List<string> Signatures) ParseSignatureHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || PaymosValidation.ContainsNullOrControl(header))
            throw new PaymosWebhookSignatureException("Webhook signature header is missing or malformed.");

        string? timestampString = null;
        long? timestamp = null;
        var signatures = new List<string>();

        var parts = header.Split(',');
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim(' ', '\t');
            if (part.Length == 0)
                throw new PaymosWebhookSignatureException("Webhook signature header contains an empty segment.");

            var equalsIndex = part.IndexOf('=');
            if (equalsIndex <= 0 || equalsIndex == part.Length - 1)
                throw new PaymosWebhookSignatureException("Webhook signature header contains a malformed pair.");

            var key = part[..equalsIndex].Trim(' ', '\t');
            var value = part[(equalsIndex + 1)..].Trim(' ', '\t');

            if (key == "t")
            {
                if (timestamp is not null)
                    throw new PaymosWebhookSignatureException("Webhook signature header contains duplicate 't=' timestamps.");

                if (!IsStrictPositiveTimestamp(value)
                    || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedTs)
                    || parsedTs <= 0)
                {
                    throw new PaymosWebhookSignatureException("Webhook signature timestamp must be a strictly positive 1..12 digit integer without leading zeros.");
                }

                timestampString = value;
                timestamp = parsedTs;
            }
            else if (key == "v1")
            {
                if (!IsStrictLowercaseHex64(value))
                    throw new PaymosWebhookSignatureException("Webhook v1 signature must be exactly 64 lowercase hexadecimal characters.");

                if (signatures.Count >= MaxSignatureEntries)
                    throw new PaymosWebhookSignatureException("Webhook signature header contains too many v1 entries.");

                signatures.Add(value);
            }
        }

        if (timestampString is null || timestamp is null || signatures.Count == 0)
            throw new PaymosWebhookSignatureException("Webhook signature header must contain 't=' and at least one 'v1=' signature.");

        return (timestampString, timestamp.Value, signatures);
    }

    private static bool IsStrictPositiveTimestamp(string value)
    {
        if (value.Length is < 1 or > 12)
            return false;

        // First digit must be 1..9 (rejects "0" and any leading zeros like "01700000000").
        if (value[0] is < '1' or > '9')
            return false;

        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
                return false;
        }

        return true;
    }

    private static bool IsStrictLowercaseHex64(string value)
    {
        if (value.Length != 64)
            return false;

        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }

        return true;
    }

    private static void DecodeLowercaseHex32(string hex, Span<byte> destination)
    {
        for (var i = 0; i < 32; i++)
        {
            var hi = HexNibble(hex[i * 2]);
            var lo = HexNibble(hex[i * 2 + 1]);
            destination[i] = (byte)((hi << 4) | lo);
        }
    }

    private static int HexNibble(char ch) =>
        ch <= '9' ? ch - '0' : ch - 'a' + 10;
}
