using System.Text;
using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class WebhookVerifierTests
{
    private const string Secret = "whsec_unit_test_secret";
    private const long Ts = 1700000000L;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(Ts);

    [Fact]
    public void CanonicalWebhookHeader_IsXWebhookSignatureOnly()
    {
        Assert.Equal("X-Webhook-Signature", PaymosConstants.WebhookSignatureHeaderName);
        Assert.NotEqual("X-Paymos-Signature", PaymosConstants.WebhookSignatureHeaderName); // never accept legacy header
    }

    [Fact]
    public void ProblemDetailsConstants_MatchPaymosCoreRfc9457Contract()
    {
        Assert.Equal("https://paymos.io/docs/errors/codes", PaymosConstants.ErrorDocsBaseUrl);
        Assert.Equal("application/problem+json", PaymosConstants.ProblemJsonMediaType);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(86401)]
    public void Constructor_RejectsOutOfRangeTolerance(int toleranceSeconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymosWebhookVerifier(Secret, toleranceSeconds));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    [InlineData(86400)]
    public void Constructor_AcceptsBoundaryTolerances(int toleranceSeconds)
    {
        var verifier = new PaymosWebhookVerifier(Secret, toleranceSeconds);
        var raw = Encoding.UTF8.GetBytes("""{"event_id":"evt_1","event_type":"invoice.paid","version":1,"occurred_at":1700000000,"data":{}}""");
        var sig = PaymosWebhookVerifier.ComputeV1Signature(Secret, Ts, raw);
        Assert.True(verifier.Verify($"t={Ts},v1={sig}", raw, Now));
    }

    [Fact]
    public void Verify_RejectsTimestampSkewBeyondTolerance()
    {
        var verifier = new PaymosWebhookVerifier(Secret, 300);
        var raw = Encoding.UTF8.GetBytes("""{"event_id":"evt_1","event_type":"invoice.paid","version":1,"occurred_at":1700000000,"data":{}}""");
        var sig = PaymosWebhookVerifier.ComputeV1Signature(Secret, Ts, raw);

        Assert.True(verifier.Verify($"t={Ts},v1={sig}", raw, DateTimeOffset.FromUnixTimeSeconds(Ts + 300)));
        Assert.Throws<PaymosWebhookTimestampException>(() =>
            verifier.AssertValid($"t={Ts},v1={sig}", raw, DateTimeOffset.FromUnixTimeSeconds(Ts + 301)));
        Assert.Throws<PaymosWebhookTimestampException>(() =>
            verifier.AssertValid($"t={Ts},v1={sig}", raw, DateTimeOffset.FromUnixTimeSeconds(Ts - 301)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("t=0,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=01700000000,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=-1700000000,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=1234567890123,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=abc,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=1700000000,t=1700000000,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=1700000000")]
    [InlineData("v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("t=1700000000,v1=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("t=1700000000,v1=short")]
    [InlineData("t=1700000000,v1=zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("t=1700000000,v1=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n")]
    public void AssertValid_RejectsMalformedHeadersTimestampsAndUppercaseHex(string header)
    {
        var verifier = new PaymosWebhookVerifier(Secret, 300);
        var raw = Encoding.UTF8.GetBytes("{}");
        Assert.Throws<PaymosWebhookSignatureException>(() => verifier.AssertValid(header, raw, Now));
    }

    [Fact]
    public void VerifyAndParseEvent_VerifiesRawBytesBeforeUtf8OrJsonDecode()
    {
        var verifier = new PaymosWebhookVerifier(Secret, 300);
        // Invalid UTF-8 bytes: signature fails FIRST if wrong signature (401), never JSON error (400).
        byte[] invalidUtf8 = [0xFF, 0xFE, 0xFD];
        var badHeader = $"t={Ts},v1={new string('a', 64)}";
        Assert.Throws<PaymosWebhookSignatureException>(() => verifier.VerifyAndParseEvent(badHeader, invalidUtf8, Now));

        // When signed with the real secret over those exact raw bytes, signature succeeds and JSON parse fails.
        var validSig = PaymosWebhookVerifier.ComputeV1Signature(Secret, Ts, invalidUtf8);
        Assert.Throws<PaymosWebhookPayloadException>(() => verifier.VerifyAndParseEvent($"t={Ts},v1={validSig}", invalidUtf8, Now));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"hello\"")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("null")]
    public void VerifyAndParseEvent_RejectsNonObjectJsonRoot(string nonObjectJson)
    {
        var verifier = new PaymosWebhookVerifier(Secret, 300);
        var raw = Encoding.UTF8.GetBytes(nonObjectJson);
        var sig = PaymosWebhookVerifier.ComputeV1Signature(Secret, Ts, raw);

        Assert.Throws<PaymosWebhookPayloadException>(() => verifier.VerifyAndParseEvent($"t={Ts},v1={sig}", raw, Now));
        Assert.Throws<PaymosWebhookPayloadException>(() => verifier.VerifyAndParseJsonObject($"t={Ts},v1={sig}", raw, Now));
    }

    [Fact]
    public void DualV1Rotation_AcceptsWhenEitherV1Matches()
    {
        var verifier = new PaymosWebhookVerifier(Secret, 300);
        var raw = Encoding.UTF8.GetBytes("""{"event_id":"evt_rot","event_type":"invoice.paid","version":1,"occurred_at":1700000000,"data":{"invoice_id":"inv_1"}}""");
        var validSig = PaymosWebhookVerifier.ComputeV1Signature(Secret, Ts, raw);
        var staleSig = new string('0', 64);

        Assert.True(verifier.Verify($"t={Ts},v1={staleSig},v1={validSig}", raw, Now));
        Assert.True(verifier.Verify($"t={Ts},v1={validSig},v1={staleSig}", raw, Now));
    }
}
