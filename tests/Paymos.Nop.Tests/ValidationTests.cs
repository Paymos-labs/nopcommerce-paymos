using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class ValidationTests
{
    [Theory]
    [InlineData("https://api.paymos.io")]
    [InlineData("https://api.paymos.io/")]
    [InlineData("https://api.paymos.io:443")]
    [InlineData("https://payments.merchant-store.com")]
    public void IsValidBaseUrl_AcceptsSafePublicRootHttpsUrls(string url)
    {
        Assert.True(PaymosValidation.IsValidBaseUrl(url));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://api.paymos.io")]
    [InlineData("ftp://api.paymos.io")]
    [InlineData("https://user:pass@api.paymos.io")]
    [InlineData("https://api.paymos.io?foo=bar")]
    [InlineData("https://api.paymos.io#frag")]
    [InlineData("https://api.paymos.io\r\nX-Injected: 1")]
    [InlineData("https://api.paymos.io\0")]
    [InlineData("https://api.paymos.io\u0085")]
    [InlineData("https://api.paymos.io\u009F")]
    [InlineData("https://api.paymos.io:8443")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://10.0.0.1")]
    [InlineData("https://172.16.0.1")]
    [InlineData("https://192.168.1.1")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://8.8.8.8")]
    [InlineData("https://[::1]")]
    [InlineData("https://[fe80::1]")]
    [InlineData("https://2130706433")]
    [InlineData("https://0x7f000001")]
    [InlineData("https://0x7f.0.0.1")]
    [InlineData("https://0177.0.0.1")]
    [InlineData("https://127.1")]
    [InlineData("https://localhost")]
    [InlineData("https://sub.localhost")]
    [InlineData("https://service.local")]
    [InlineData("https://metadata.google.internal")]
    [InlineData("https://db.internal")]
    [InlineData("https://intranet")]
    [InlineData("https://api.paymos.io/v1")]
    [InlineData("https://api.paymos.io/prefix")]
    [InlineData("https://api.paymos.io//")]
    [InlineData("https://api.paymos.io/v1/../secret")]
    [InlineData("https://example.xn--")]
    [InlineData("https://example.xn--invalid---")]
    [InlineData("https://example.123")]
    [InlineData("https://api.paymos.io.")]
    public void IsValidBaseUrl_RejectsSsrfNonRootPathsC1ControlsAndMalformedUrls(string url)
    {
        Assert.False(PaymosValidation.IsValidBaseUrl(url));
    }

    [Theory]
    [InlineData("https://checkout.paymos.io/i/inv_123")]
    [InlineData("https://checkout.paymos.io:443/i/inv_123?lang=en")]
    public void IsValidHttpsPaymentUrl_AcceptsStrictCheckoutPaymosHostWithNonRootPath(string url)
    {
        Assert.True(PaymosValidation.IsValidHttpsPaymentUrl(url));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://checkout.paymos.io")]
    [InlineData("https://checkout.paymos.io/")]
    [InlineData("https://pay.paymos.io/i/inv_123")]
    [InlineData("http://checkout.paymos.io/i/inv_123")]
    [InlineData("https://evil.com/i/inv_123")]
    [InlineData("https://checkout.paymos.io.evil.com/i/inv_123")]
    [InlineData("https://user@checkout.paymos.io/i/inv_123")]
    [InlineData("https://checkout.paymos.io:8443/i/inv_123")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://checkout.paymos.io/i/inv_123\r\nLocation: https://evil.com")]
    [InlineData("https://checkout.paymos.io/i/inv_123\0")]
    [InlineData("https://checkout.paymos.io/i/inv_\u0085")]
    [InlineData("https://checkout.paymos.io/i/inv_café")]
    public void IsValidHttpsPaymentUrl_BlocksRootPathsNonAllowlistedHostsOpenRedirectsAndNonAscii(string url)
    {
        Assert.False(PaymosValidation.IsValidHttpsPaymentUrl(url));
    }

    [Fact]
    public void IsValidHttpsPaymentUrl_SupportsExplicitAllowedHostsForFixtures()
    {
        var customHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "pay.paymos.io" };
        Assert.True(PaymosValidation.IsValidHttpsPaymentUrl("https://pay.paymos.io/i/inv_prod_1", customHosts));
        Assert.False(PaymosValidation.IsValidHttpsPaymentUrl("https://pay.paymos.io/", customHosts));
    }

    [Fact]
    public void ContainsNullOrControl_CatchesC0DelAndC1Controls()
    {
        Assert.True(PaymosValidation.ContainsNullOrControl("a\0b"));
        Assert.True(PaymosValidation.ContainsNullOrControl("a\u001Fb"));
        Assert.True(PaymosValidation.ContainsNullOrControl("a\u007Fb"));
        Assert.True(PaymosValidation.ContainsNullOrControl("a\u0080b"));
        Assert.True(PaymosValidation.ContainsNullOrControl("a\u0085b"));
        Assert.True(PaymosValidation.ContainsNullOrControl("a\u009Fb"));
        Assert.False(PaymosValidation.ContainsNullOrControl("Normal UTF-8 text 🚀"));
    }

    [Fact]
    public void CredentialValidation_EnforcesPrefixesRejectsPayoutKeysAndChecksEnvironmentParity()
    {
        PaymosValidation.ValidatePaymentApiKeyFormat("pk_live_abc123");
        PaymosValidation.ValidatePaymentApiKeyFormat("pk_test_abc123");
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidatePaymentApiKeyFormat("rk_live_payout123"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidatePaymentApiKeyFormat("rk_test_payout123"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidatePaymentApiKeyFormat("other_key"));

        PaymosValidation.ValidateApiSecretFormat("sk_live_secret123", "pk_live_abc123");
        PaymosValidation.ValidateApiSecretFormat("sk_test_secret123", "pk_test_abc123");
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateApiSecretFormat("sk_test_secret123", "pk_live_abc123"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateApiSecretFormat("sk_live_secret123", "pk_test_abc123"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateApiSecretFormat("bad_secret", "pk_live_abc123"));

        PaymosValidation.ValidateWebhookSecretFormat("whsec_abc123");
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateWebhookSecretFormat("secret_abc123"));

        PaymosValidation.ValidateProjectIdFormat("prj_123");
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateProjectIdFormat("proj_123"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateProjectIdFormat(" prj_123 "));
    }

    [Fact]
    public void WebhookSecretValidation_EnforcesExplicitEnvironmentPrefixParityAndKeepsGenericCompatible()
    {
        var liveKey = "pk_" + "live_" + "abc123";
        var testKey = "pk_test_abc123";

        // Matching explicit prefixes and generic unprefixed whsec_* are accepted.
        PaymosValidation.ValidateWebhookSecretFormat("whsec_live_secret123", liveKey);
        PaymosValidation.ValidateWebhookSecretFormat("whsec_test_secret123", testKey);
        PaymosValidation.ValidateWebhookSecretFormat("whsec_generic_secret123", liveKey);
        PaymosValidation.ValidateWebhookSecretFormat("whsec_generic_secret123", testKey);
        PaymosValidation.ValidateWebhookSecretFormat("whsec_live_secret123", null);
        PaymosValidation.ValidateWebhookSecretFormat("whsec_test_secret123", null);

        Assert.True(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_live_secret123", liveKey));
        Assert.True(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_test_secret123", testKey));
        Assert.True(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_generic_secret123", liveKey));
        Assert.True(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_generic_secret123", testKey));

        // Explicit cross-environment prefixes fail closed.
        Assert.False(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_test_secret123", liveKey));
        Assert.False(PaymosValidation.IsWebhookSecretCompatibleWithApiKey("whsec_live_secret123", testKey));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateWebhookSecretFormat("whsec_test_secret123", liveKey));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateWebhookSecretFormat("whsec_live_secret123", testKey));
    }

    [Fact]
    public void MinorUnitsAndFormatCurrencyAmount_MatchCanonicalFiatAndCryptoRules()
    {
        Assert.Equal(0, PaymosConstants.GetFiatMinorUnits("JPY"));
        Assert.Equal(0, PaymosConstants.GetFiatMinorUnits("KRW"));
        Assert.Equal(0, PaymosConstants.GetFiatMinorUnits("VND"));
        Assert.Equal(0, PaymosConstants.GetFiatMinorUnits("CLP"));
        Assert.Equal(3, PaymosConstants.GetFiatMinorUnits("BHD"));
        Assert.Equal(3, PaymosConstants.GetFiatMinorUnits("KWD"));
        Assert.Equal(2, PaymosConstants.GetFiatMinorUnits("USD"));
        Assert.Equal(2, PaymosConstants.GetFiatMinorUnits("EUR"));

        Assert.Equal("1500", PaymosValidation.FormatCurrencyAmount(1500.4m, "JPY"));
        Assert.Equal("12.345", PaymosValidation.FormatCurrencyAmount(12.345m, "KWD"));
        Assert.Equal("99.50", PaymosValidation.FormatCurrencyAmount(99.5m, "USD"));

        // HIGH-2: Stablecoins strictly 2 decimals; XAUT strictly up to 6 decimals (matches FeeCalculator.InvoicePrecision).
        Assert.Equal(2, PaymosConstants.GetCryptoInvoicePrecision("USDT"));
        Assert.Equal(2, PaymosConstants.GetCryptoInvoicePrecision("USDC"));
        Assert.Equal(2, PaymosConstants.GetCryptoInvoicePrecision("USD1"));
        Assert.Equal(2, PaymosConstants.GetCryptoInvoicePrecision("DAI"));
        Assert.Equal(6, PaymosConstants.GetCryptoInvoicePrecision("XAUT"));

        Assert.Equal("10.13", PaymosValidation.FormatCurrencyAmount(10.1250m, "USDT"));
        Assert.Equal("10.00", PaymosValidation.FormatCurrencyAmount(10m, "USDC"));
        Assert.Equal("0.004123", PaymosValidation.FormatCurrencyAmount(0.004123m, "XAUT"));
        Assert.Equal("0.000001", PaymosValidation.FormatCurrencyAmount(0.000001m, "XAUT"));
        Assert.Equal("0.123457", PaymosValidation.FormatCurrencyAmount(0.1234567m, "XAUT"));
        Assert.Equal("1.00", PaymosValidation.FormatCurrencyAmount(1m, "XAUT"));
        Assert.Equal(10.13m, PaymosValidation.RoundCurrencyAmount(10.1250m, "USDT"));
        Assert.Equal(0.123457m, PaymosValidation.RoundCurrencyAmount(0.1234567m, "XAUT"));

        Assert.Equal("0", PaymosValidation.FormatCurrencyAmount(0m, "JPY", allowZero: true));
        Assert.Equal("0.000", PaymosValidation.FormatCurrencyAmount(0m, "BHD", allowZero: true));
        Assert.Equal("0.00", PaymosValidation.FormatCurrencyAmount(0m, "USDT", allowZero: true));
        Assert.Throws<ArgumentException>(() => PaymosValidation.FormatCurrencyAmount(10m, "XYZ"));
    }

    [Fact]
    public void SanitizeAndTruncateText_StripsHtmlTemplateMarkersControlsAndNeverSplitsSurrogatePairs()
    {
        var dirty = "<div\nclass=\"p\">Hello &amp; <b>World</b> {{order.secret}} &lt;script&gt;x&lt;/script&gt;\u0085\0</div>";
        var cleaned = PaymosValidation.SanitizeAndTruncateText(dirty, 200);
        Assert.Equal("Hello & World order.secret x", cleaned);

        // LOW-2: Strip ${, #{, {%, <%, bidi overrides (U+202A..U+202E, U+2066..U+2069), and stray < / >.
        var templateAndBidi = "Item ${env} #{ruby} {% if %} \u202Ertl\u2066iso\u2069 a > b < c";
        var cleanedTemplate = PaymosValidation.SanitizeAndTruncateText(templateAndBidi, 200);
        Assert.Equal("Item env} ruby} if rtliso a b c", cleanedTemplate);
        Assert.Equal("Prefix Suffix", PaymosValidation.SanitizeAndTruncateText("Prefix <% erb %> Suffix", 200));
        Assert.Equal("Prefix erb", PaymosValidation.SanitizeAndTruncateText("Prefix <% erb", 200));
        Assert.DoesNotContain("${", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("#{", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("{%", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("<%", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("<", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain(">", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", cleanedTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2066", cleanedTemplate, StringComparison.Ordinal);

        // NEW-LOW-1: Split markers using NUL / bidi chars must NOT re-assemble into active markers after rune filtering!
        var splitMarkers = PaymosValidation.SanitizeAndTruncateText("$\u202E{env} {\0{secret}} <\0script>alert(1)</script>", 200);
        Assert.NotNull(splitMarkers);
        Assert.DoesNotContain("${", splitMarkers!, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", splitMarkers!, StringComparison.Ordinal);
        Assert.DoesNotContain("}}", splitMarkers!, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", splitMarkers!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<", splitMarkers!, StringComparison.Ordinal);
        Assert.DoesNotContain(">", splitMarkers!, StringComparison.Ordinal);

        // Empty after sanitization returns null.
        Assert.Null(PaymosValidation.SanitizeAndTruncateText("<div>   {{}} <% %> <> \u202E \0 \u0085 </div>", 200));

        // Emoji surrogate pair boundary test: 3 scalars "A🚀B" truncated to 2 scalars must keep "A🚀", not broken high surrogate!
        var emojiInput = "A🚀B";
        var truncated = PaymosValidation.SanitizeAndTruncateText(emojiInput, 2);
        Assert.Equal("A🚀", truncated);
        Assert.True(truncated!.EnumerateRunes().Count() == 2);
        Assert.False(char.IsHighSurrogate(truncated[^1]));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("10.00")]
    [InlineData("0.000000000000000001")]
    [InlineData("12345678901234567890.123456789012345678")]
    public void IsValidPositiveDecimalAmount_AcceptsValidAmounts(string amount)
    {
        Assert.True(PaymosValidation.IsValidPositiveDecimalAmount(amount));
        Assert.True(PaymosValidation.IsValidNonNegativeDecimalAmount(amount));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0.00")]
    [InlineData("-10.00")]
    [InlineData("+10.00")]
    [InlineData(" 10.00")]
    [InlineData("10.00 ")]
    [InlineData("10.")]
    [InlineData(".50")]
    [InlineData("1e5")]
    [InlineData("1,000.00")]
    [InlineData("123456789012345678901")]
    [InlineData("1.1234567890123456789")]
    [InlineData("10.00\0")]
    public void IsValidPositiveDecimalAmount_RejectsInvalidAmounts(string amount)
    {
        Assert.False(PaymosValidation.IsValidPositiveDecimalAmount(amount));
    }

    [Fact]
    public void IsValidNonNegativeDecimalAmount_AllowsZeroForUnitAmount()
    {
        Assert.True(PaymosValidation.IsValidNonNegativeDecimalAmount("0"));
        Assert.True(PaymosValidation.IsValidNonNegativeDecimalAmount("0.00"));
        Assert.False(PaymosValidation.IsValidNonNegativeDecimalAmount("-0.01"));
    }

    [Fact]
    public void Utf16AndScalarLengthChecks_EnforceExactBounds()
    {
        PaymosValidation.ValidateExternalOrderId(new string('a', 128));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateExternalOrderId(new string('a', 129)));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateExternalOrderId("ord\01"));

        PaymosValidation.ValidateCancelReason(new string('r', 500));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateCancelReason(new string('r', 501)));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateCancelReason(""));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateCancelReason("bad\0reason"));

        PaymosValidation.ValidateRefundExternalOrderId(new string('x', 200));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateRefundExternalOrderId(new string('x', 201)));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateRefundExternalOrderId("ref\01"));

        // L1: ClientId max 200 UTF-16; Product Description max 2000 Unicode scalars.
        PaymosValidation.ValidateCreateInvoiceRequest(new PaymosCreateInvoiceRequest
        {
            ProjectId = "prj_1",
            Amount = "10.00",
            Currency = "USD",
            ExternalOrderId = "ord_1",
            ClientId = new string('c', 200),
            Products =
            [
                new PaymosInvoiceProduct
                {
                    Title = "Item",
                    Description = new string('d', 2000),
                    Quantity = 1,
                    UnitAmount = "10.00",
                },
            ],
        });

        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateCreateInvoiceRequest(new PaymosCreateInvoiceRequest
        {
            ProjectId = "prj_1",
            Amount = "10.00",
            Currency = "USD",
            ExternalOrderId = "ord_1",
            ClientId = new string('c', 201),
        }));

        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceProducts(
        [
            new PaymosInvoiceProduct
            {
                Title = "Item",
                Description = new string('d', 2001),
                Quantity = 1,
                UnitAmount = "10.00",
            },
        ]));
    }

    [Fact]
    public void FiatCurrencyNetworkRejectionAndWhitespace_BlocksNetworkForFiatAndTrimmedWhitespace()
    {
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USD", null);
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("EUR", null);
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USD", "TRC20"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("EUR", "ERC20"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("JPY", "TON"));

        // L1: Reject leading/trailing whitespace on network just like currency.
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", " TRC20"));
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", "TRC20 "));

        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", null);
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", "TRC20");
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDC", "SUI");
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", "NEAR");
        PaymosValidation.ValidateInvoiceCurrencyAndNetwork("XAUT", "ERC20");
        Assert.Throws<ArgumentException>(() => PaymosValidation.ValidateInvoiceCurrencyAndNetwork("USDT", "BITCOIN"));
    }

    [Fact]
    public void CanonicalProductCatalogCounts_MatchProductTruth()
    {
        Assert.Equal(45, PaymosConstants.SupportedFiatCurrencies.Count);
        Assert.Equal(4, PaymosConstants.SupportedStablecoins.Count);
        Assert.Equal(5, PaymosConstants.SupportedCryptoAssets.Count);
        Assert.DoesNotContain("XAUT", PaymosConstants.SupportedStablecoins);
        Assert.Contains("XAUT", PaymosConstants.SupportedCryptoAssets);
        Assert.Equal(13, PaymosConstants.SupportedDepositNetworks.Count);
        Assert.Equal(11, PaymosConstants.SupportedWithdrawalNetworks.Count);
        Assert.Contains("NEAR", PaymosConstants.SupportedDepositNetworks);
        Assert.Contains("SUI", PaymosConstants.SupportedDepositNetworks);
        Assert.DoesNotContain("NEAR", PaymosConstants.SupportedWithdrawalNetworks);
        Assert.DoesNotContain("SUI", PaymosConstants.SupportedWithdrawalNetworks);
        Assert.Single(PaymosConstants.TrustedCheckoutHosts);
        Assert.Contains("checkout.paymos.io", PaymosConstants.TrustedCheckoutHosts);
    }
}
