using System.Text;
using System.Text.Json;
using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class ConformanceVectorTests
{
    private static JsonDocument LoadContract()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "contract.json");
        return JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void PostSigningVector_MatchesCanonicalSignatureAndAuthorization()
    {
        const string expectedSignature = "AS+pbf8GlSGee9Oh5XhpasBpXB488AGEoqjDMx+dwak=";
        const string expectedAuth = "HMAC-SHA256 pk_test_key:AS+pbf8GlSGee9Oh5XhpasBpXB488AGEoqjDMx+dwak=";

        using var contract = LoadContract();
        var v = contract.RootElement.GetProperty("vectors").GetProperty("post_signing");

        var body = v.GetProperty("body").GetString()!;
        Assert.Equal(v.GetProperty("body_sha256").GetString(), PaymosCrypto.ComputeBodyHash(Encoding.UTF8.GetBytes(body)));

        var stringToSign = PaymosCrypto.BuildStringToSign(
            v.GetProperty("timestamp").GetString()!,
            v.GetProperty("method").GetString()!,
            v.GetProperty("path").GetString()!,
            v.GetProperty("query").GetString()!,
            body);

        var signature = PaymosCrypto.Sign(v.GetProperty("api_secret").GetString()!, stringToSign);
        Assert.Equal(expectedSignature, signature);
        Assert.Equal(v.GetProperty("signature").GetString(), signature);

        var auth = PaymosCrypto.BuildAuthorizationHeader(
            v.GetProperty("api_key").GetString()!,
            v.GetProperty("api_secret").GetString()!,
            v.GetProperty("timestamp").GetString()!,
            v.GetProperty("method").GetString()!,
            v.GetProperty("path").GetString()!,
            v.GetProperty("query").GetString()!,
            body);

        Assert.Equal(expectedAuth, auth);
        Assert.Equal(v.GetProperty("authorization").GetString(), auth);
    }

    [Fact]
    public void PostEmptyBodySigningVector_UsesEmptyBodyHashNeverSha256OfEmptyString()
    {
        const string expectedSignature = "3vOr/bIyVDPQWapX33E1H5tdzAseP+orHIX0q/HNuR8=";
        const string expectedAuth = "HMAC-SHA256 pk_test_key:3vOr/bIyVDPQWapX33E1H5tdzAseP+orHIX0q/HNuR8=";

        Assert.Equal("", PaymosCrypto.ComputeBodyHash(ReadOnlySpan<byte>.Empty));

        using var contract = LoadContract();
        var v = contract.RootElement.GetProperty("vectors").GetProperty("post_empty_body_signing");

        var auth = PaymosCrypto.BuildAuthorizationHeader(
            v.GetProperty("api_key").GetString()!,
            v.GetProperty("api_secret").GetString()!,
            v.GetProperty("timestamp").GetString()!,
            v.GetProperty("method").GetString()!,
            v.GetProperty("path").GetString()!,
            v.GetProperty("query").GetString()!,
            v.GetProperty("body").GetString()!);

        Assert.Equal(expectedAuth, auth);
        Assert.EndsWith(":" + expectedSignature, auth, StringComparison.Ordinal);
    }

    [Fact]
    public void GetQuerySigningVector_MatchesCanonicalRfc3986QueryAndSignature()
    {
        const string expectedSignature = "O8M5GGSzzJAgj5w1jDViIWS4njJvohvnZi7+twuG+e0=";

        var query = PaymosCrypto.BuildCanonicalQuery(new Dictionary<string, object?>
        {
            ["status"] = new[] { "paid_over", "paid" },
            ["project_id"] = "prj/a",
            ["limit"] = 50,
        });

        Assert.Equal("?limit=50&project_id=prj%2Fa&status=paid&status=paid_over", query);

        using var contract = LoadContract();
        var v = contract.RootElement.GetProperty("vectors").GetProperty("get_query_signing");
        Assert.Equal(v.GetProperty("query").GetString(), query);

        var stringToSign = PaymosCrypto.BuildStringToSign(
            v.GetProperty("timestamp").GetString()!,
            v.GetProperty("method").GetString()!,
            v.GetProperty("path").GetString()!,
            query,
            "");

        var signature = PaymosCrypto.Sign(v.GetProperty("api_secret").GetString()!, stringToSign);
        Assert.Equal(expectedSignature, signature);
        Assert.Equal(v.GetProperty("signature").GetString(), signature);
    }

    [Fact]
    public void WebhookRotationVector_VerifiesSecondV1SignatureAndParsesEnvelope()
    {
        const string expectedHexSignature = "8f62822925c2d12af1b822edcc1e9392ce064c20d003cbbc11f131485348005b";

        using var contract = LoadContract();
        var v = contract.RootElement.GetProperty("vectors").GetProperty("webhook");

        var secret = v.GetProperty("secret").GetString()!;
        var tolerance = v.GetProperty("tolerance_seconds").GetInt32();
        var rawBody = Encoding.UTF8.GetBytes(v.GetProperty("raw_body").GetString()!);
        var header = v.GetProperty("header").GetString()!;
        var now = DateTimeOffset.FromUnixTimeSeconds(v.GetProperty("now").GetInt64());

        Assert.Equal(expectedHexSignature, v.GetProperty("signature").GetString());
        Assert.Equal(expectedHexSignature, PaymosWebhookVerifier.ComputeV1Signature(secret, 1700000000, rawBody));

        var verifier = new PaymosWebhookVerifier(secret, tolerance);
        Assert.True(verifier.Verify(header, rawBody, now));

        var evt = verifier.VerifyAndParseEvent(header, rawBody, now);
        Assert.Equal("evt_123", evt.EventId);
        Assert.Equal("invoice.paid", evt.EventType);
        Assert.Equal(1, evt.Version);
        Assert.Equal(1700000000L, evt.OccurredAt);
        Assert.Equal("inv_123", evt.Data.GetProperty("invoice_id").GetString());
    }

    [Fact]
    public void TonWebhookVectors_All16FixturesVerifyAndPreserveExactFields()
    {
        using var contract = LoadContract();
        var ton = contract.RootElement.GetProperty("vectors").GetProperty("ton_webhooks");
        var vectors = ton.GetProperty("vectors");

        var expectedNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "invoice_raw", "withdrawal_raw", "refund_raw", "channel_deposit_raw",
            "invoice_friendly", "withdrawal_friendly", "refund_friendly", "channel_deposit_friendly",
            "invoice_v1", "withdrawal_v1", "refund_v1", "channel_deposit_v1",
            "invoice_v2", "withdrawal_v2", "refund_v2", "channel_deposit_v2",
        };

        Assert.Equal(16, vectors.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTimeOffset.FromUnixTimeSeconds(ton.GetProperty("now").GetInt64());
        var verifier = new PaymosWebhookVerifier(ton.GetProperty("secret").GetString()!);

        foreach (var vector in vectors.EnumerateArray())
        {
            var name = vector.GetProperty("name").GetString()!;
            Assert.True(seen.Add(name), $"Duplicate TON vector: {name}");

            var rawBodyText = vector.GetProperty("raw_body").GetString()!;
            var rawBodyBytes = Encoding.UTF8.GetBytes(rawBodyText);
            var header = vector.GetProperty("header").GetString()!;

            var evt = verifier.VerifyAndParseEvent(header, rawBodyBytes, now);
            Assert.Equal(vector.GetProperty("event_id").GetString(), evt.EventId);
            Assert.Equal(vector.GetProperty("event_type").GetString(), evt.EventType);
            Assert.Equal(vector.GetProperty("version").GetInt32(), evt.Version);
            Assert.Equal(ton.GetProperty("now").GetInt64(), evt.OccurredAt);

            foreach (var assertion in vector.GetProperty("expect").EnumerateArray())
            {
                var current = evt.Data;
                foreach (var segment in assertion.GetProperty("path").EnumerateArray())
                {
                    current = current.GetProperty(segment.GetString()!);
                }

                Assert.Equal(assertion.GetProperty("value").GetRawText(), current.GetRawText());
            }

            // A whitespace byte added to valid JSON must invalidate the HMAC over raw bytes.
            Assert.False(verifier.Verify(header, Encoding.UTF8.GetBytes(rawBodyText + " "), now));
        }

        Assert.True(seen.SetEquals(expectedNames));
    }
}
