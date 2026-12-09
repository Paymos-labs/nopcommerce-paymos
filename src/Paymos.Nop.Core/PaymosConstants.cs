namespace Paymos.Nop.Core;

/// <summary>
/// Canonical Paymos Merchant API v1 constants, accepted assets, networks, and supported fiat currencies.
/// </summary>
public static class PaymosConstants
{
    public const string DefaultBaseUrl = "https://api.paymos.io";
    public const string ErrorDocsBaseUrl = "https://paymos.io/docs/errors/codes";
    public const string ProblemJsonMediaType = "application/problem+json";
    public const string PluginSystemName = "Payments.Paymos";
    public const string PluginVersion = "1.0.1";
    public const string UserAgent = "paymos-nopcommerce/" + PluginVersion;

    public const string TimestampHeaderName = "X-Request-Timestamp";
    public const string AuthorizationScheme = "HMAC-SHA256";
    public const string WebhookSignatureHeaderName = "X-Webhook-Signature";

    public const int DefaultWebhookToleranceSeconds = 300;
    public const int MaxWebhookToleranceSeconds = 86400;
    public const int MaxResponseBodyBytes = 10 * 1024 * 1024; // 10 MiB
    public const int MaxWebhookBodyBytes = 1 * 1024 * 1024;   // 1 MiB
    public const int DefaultTimeoutSeconds = 30;
    public const int DefaultMaxRetries = 2;
    public const int MaxRetriesCap = 10;
    public const int DefaultBaseRetryDelayMs = 150;
    public const int MaxRetryAfterSeconds = 30;
    public const int MaxErrorBodySummaryLength = 512;

    public const int MaxExternalOrderIdLength = 128;
    public const int MaxCancelReasonLength = 500;
    public const int MaxRefundExternalOrderIdLength = 200;
    public const int MaxClientIdLength = 200;
    public const int MaxInvoiceProducts = 50;
    public const int MaxProductTitleScalars = 200;
    public const int MaxProductDescriptionScalars = 2000;
    public const int MaxProcessedEventIds = 50;
    public const int MaxInvoiceHistoryEntries = 20;

    /// <summary>
    /// Trusted Paymos production hosted checkout hostnames for customer redirection (strict allowlist).
    /// </summary>
    public static readonly IReadOnlySet<string> TrustedCheckoutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "checkout.paymos.io",
    };

    /// <summary>
    /// Accepted stablecoins (4 assets).
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedStablecoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "USDT",
        "USDC",
        "USD1",
        "DAI",
    };

    /// <summary>
    /// Gold-backed asset (distinct from stablecoins).
    /// </summary>
    public const string GoldBackedAsset = "XAUT";

    /// <summary>
    /// All 5 accepted crypto assets (4 stablecoins + 1 gold-backed asset XAUT).
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedCryptoAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "USDT",
        "USDC",
        "USD1",
        "DAI",
        "XAUT",
    };

    /// <summary>
    /// All 13 mainnet deposit networks.
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedDepositNetworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "TRC20",
        "ERC20",
        "BEP20",
        "POLYGON",
        "ARBITRUM",
        "OPTIMISM",
        "BASE",
        "TON",
        "AVAX",
        "SOL",
        "NEAR",
        "PLASMA",
        "SUI",
    };

    /// <summary>
    /// All 11 mainnet withdrawal networks (NEAR and SUI are deposit-only).
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedWithdrawalNetworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "TRC20",
        "ERC20",
        "BEP20",
        "POLYGON",
        "ARBITRUM",
        "OPTIMISM",
        "BASE",
        "TON",
        "AVAX",
        "SOL",
        "PLASMA",
    };

    /// <summary>
    /// All 45 ISO-4217 fiat currencies supported for Paymos invoice pricing.
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedFiatCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Major (8)
        "USD", "EUR", "GBP", "CHF", "CAD", "AUD", "NZD", "JPY",
        // Europe (6)
        "PLN", "CZK", "DKK", "SEK", "NOK", "HUF",
        // CIS / Eastern Europe (3)
        "RUB", "UAH", "GEL",
        // Asia (11)
        "CNY", "HKD", "KRW", "INR", "IDR", "MYR", "PHP", "THB", "VND", "PKR", "SGD",
        // Americas (4)
        "BRL", "MXN", "ARS", "CLP",
        // Middle East / Africa (5)
        "TRY", "AED", "ILS", "NGN", "ZAR",
        // Additional supported fiat currencies (8)
        "BDT", "BHD", "BMD", "KWD", "LKR", "MMK", "SAR", "TWD",
    };

    public static bool IsSupportedCurrency(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
            return false;

        var trimmed = currency.Trim();
        return SupportedFiatCurrencies.Contains(trimmed) || SupportedCryptoAssets.Contains(trimmed);
    }

    /// <summary>
    /// Canonical ISO-4217 minor unit count for Paymos supported fiat currencies.
    /// Zero-decimal: JPY, KRW, VND, CLP. Three-decimal: BHD, KWD. Two-decimal: all remaining 39 fiats.
    /// </summary>
    public static int GetFiatMinorUnits(string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var code = currency.Trim().ToUpperInvariant();
        if (!SupportedFiatCurrencies.Contains(code))
            throw new ArgumentException($"Unsupported Paymos fiat currency: '{currency}'.", nameof(currency));

        return code switch
        {
            "JPY" or "KRW" or "VND" or "CLP" => 0,
            "BHD" or "KWD" => 3,
            _ => 2,
        };
    }

    /// <summary>
    /// Canonical Paymos invoice decimal precision for accepted crypto assets
    /// (matches FeeCalculator.InvoicePrecision: 2 decimals for stablecoins, 6 decimals for XAUT).
    /// </summary>
    public static int GetCryptoInvoicePrecision(string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var code = currency.Trim().ToUpperInvariant();
        if (!SupportedCryptoAssets.Contains(code))
            throw new ArgumentException($"Unsupported Paymos crypto asset: '{currency}'.", nameof(currency));

        return code == GoldBackedAsset ? 6 : 2;
    }
}
