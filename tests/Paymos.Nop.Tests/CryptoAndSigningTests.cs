using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class CryptoAndSigningTests
{
    [Theory]
    [InlineData("pk_live_abc123")]
    [InlineData("pk_test_key-1.2_3~")]
    [InlineData("rk_live_xyz")]
    public void ValidateApiKey_AcceptsPrintableAsciiWithoutWhitespaceOrColon(string apiKey)
    {
        PaymosCrypto.ValidateApiKey(apiKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("pk_test key")]
    [InlineData("pk_test\tkey")]
    [InlineData("pk_test\r\nkey")]
    [InlineData("pk_test:key")]
    [InlineData("pk_test\0key")]
    [InlineData("pk_test_é")]
    public void ValidateApiKey_RejectsInvalidKeys(string apiKey)
    {
        Assert.Throws<ArgumentException>(() => PaymosCrypto.ValidateApiKey(apiKey));
    }

    [Fact]
    public void EncodeRfc3986_PreservesPlusAsPercent2BAndSpacesAsPercent20()
    {
        Assert.Equal("a%2Bb%20c%2Fd~e-f_g.h", PaymosCrypto.EncodeRfc3986("a+b c/d~e-f_g.h"));
    }

    [Fact]
    public void BuildCanonicalQuery_SortsKeysAndValuesAndEncodesPlus()
    {
        var query = PaymosCrypto.BuildCanonicalQuery(
        [
            new KeyValuePair<string, string>("z", "a+b"),
            new KeyValuePair<string, string>("a", "2"),
            new KeyValuePair<string, string>("a", "1"),
            new KeyValuePair<string, string>("space key", "hello world"),
        ]);

        Assert.Equal("?a=1&a=2&space%20key=hello%20world&z=a%2Bb", query);
    }

    [Theory]
    [InlineData("/v1/invoices")]
    [InlineData("/v1/invoices/inv_123")]
    [InlineData("/v1/invoices/inv%2F1")]
    [InlineData("/v1/refunds")]
    public void ValidatePath_AcceptsSafeCanonicalPaths(string path)
    {
        PaymosCrypto.ValidatePath(path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1/invoices")]
    [InlineData("/v1/../admin")]
    [InlineData("/v1/./invoices")]
    [InlineData("/v1/%2e%2e/admin")]
    [InlineData("/v1/%2E/invoices")]
    [InlineData("/v1/invoices//list")]
    [InlineData("/v1/invoices?limit=1")]
    [InlineData("/v1/invoices#frag")]
    [InlineData("/v1/invoices\\admin")]
    [InlineData("/v1/invoices%5cadmin")]
    [InlineData("/v1/invoices\r\nX-Injected: 1")]
    [InlineData("/v1/invoices\0")]
    [InlineData("/v1/invoices%00")]
    [InlineData("/v1/invoices/café")]
    [InlineData("/v1/invoices/\u0080")]
    [InlineData("/v1/invoices/\u0085")]
    [InlineData("/v1/invoices/\u009F")]
    [InlineData("/v1/invoices/🚀")]
    public void ValidatePath_RejectsTraversalEncodedDotsNonAsciiAndC1Controls(string path)
    {
        Assert.Throws<ArgumentException>(() => PaymosCrypto.ValidatePath(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("01700000000")]
    [InlineData("-1700000000")]
    [InlineData("1234567890123")]
    [InlineData("1700000000a")]
    public void BuildStringToSign_RejectsInvalidTimestamps(string timestamp)
    {
        Assert.Throws<ArgumentException>(() =>
            PaymosCrypto.BuildStringToSign(timestamp, "GET", "/v1/time", "", ""));
    }
}
