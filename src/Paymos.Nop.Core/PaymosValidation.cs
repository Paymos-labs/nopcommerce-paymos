using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Paymos.Nop.Core;

/// <summary>
/// Strict input, credential, amount, length, currency/network, text-sanitization,
/// and anti-SSRF / open-redirect URL validation helpers.
/// </summary>
public static partial class PaymosValidation
{
    private static readonly IdnMapping StrictIdn = new() { UseStd3AsciiRules = true };

    private static readonly HashSet<string> BlockedHostSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".localhost",
        ".local",
        ".internal",
        ".localdomain",
        ".home.arpa",
        ".arpa",
        ".lan",
        ".home",
        ".corp",
        ".intranet",
        ".private",
        ".invalid",
    };

    private static readonly HashSet<string> BlockedExactHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "ip6-localhost",
        "ip6-loopback",
        "metadata",
        "metadata.google.internal",
        "metadata.goog",
        "instance-data",
    };

    [GeneratedRegex(@"^[0-9]{1,20}(\.[0-9]{1,18})?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalAmountRegex();

    [GeneratedRegex(@"^[A-Z0-9]{2,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyCodeRegex();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex AsciiDnsLabelRegex();

    [GeneratedRegex(@"^[a-z]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex AsciiTldRegex();

    [GeneratedRegex(@"^0[xX][0-9a-fA-F]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HexLabelRegex();

    [GeneratedRegex(@"^[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericLabelRegex();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();

    /// <summary>
    /// Returns true if the string contains a NUL byte or any C0/DEL/C1 Unicode control character.
    /// </summary>
    public static bool ContainsNullOrControl(string? value)
    {
        if (value is null)
            return false;

        foreach (var ch in value)
        {
            if (ch == '\0' || char.IsControl(ch))
                return true;
        }

        return false;
    }

    public static bool ContainsNullByte(string? value) =>
        value is not null && value.IndexOf('\0') >= 0;

    /// <summary>
    /// Validates a Paymos API base URL with strict anti-SSRF checks.
    /// Allows HTTPS root URLs only (empty path or "/"), rejects non-root paths, userinfo,
    /// query, fragment, CRLF/C0/C1 control chars, IPv4/IPv6/hex/octal/integer IPs,
    /// loopback/private/link-local/metadata hosts, non-443 ports, and invalid punycode TLDs.
    /// </summary>
    public static bool IsValidBaseUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return false;

        if (HasDisallowedUrlCharacters(url, requireAscii: false))
            return false;

        if (url.IndexOf('?') >= 0 || url.IndexOf('#') >= 0)
            return false;

        if (!TryExtractHttpsAuthorityAndHost(url, out var rawHost, out var rawPath, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        // H2: Base URL must be root-only (empty or "/"); reject prefixes like /v1 or //.
        if (!string.IsNullOrEmpty(rawPath) && rawPath != "/")
            return false;

        return IsPublicRoutableHostname(rawHost, uri);
    }

    /// <summary>
    /// Validates a hosted checkout payment URL before redirecting a customer.
    /// Enforces pure ASCII HTTPS on default port 443, anti-SSRF host checks, non-root path,
    /// no userinfo/control chars, and strict allowlist matching against trusted Paymos checkout hosts.
    /// </summary>
    public static bool IsValidHttpsPaymentUrl(string? url, IReadOnlySet<string>? allowedHosts = null)
    {
        if (string.IsNullOrEmpty(url))
            return false;

        if (HasDisallowedUrlCharacters(url, requireAscii: true))
            return false;

        if (!TryExtractHttpsAuthorityAndHost(url, out var rawHost, out var rawPath, out var uri))
            return false;

        if (!IsPublicRoutableHostname(rawHost, uri))
            return false;

        var hosts = allowedHosts ?? PaymosConstants.TrustedCheckoutHosts;
        if (!hosts.Contains(rawHost))
            return false;

        // M1: Hosted checkout URL must carry a non-root invoice path (e.g. /i/inv_...).
        if (string.IsNullOrEmpty(rawPath) || rawPath.Length <= 1)
            return false;

        try
        {
            PaymosCrypto.ValidatePath(rawPath);
        }
        catch (ArgumentException)
        {
            return false;
        }

        return true;
    }

    public static Uri ValidateAndNormalizeBaseUrl(string? url)
    {
        if (!IsValidBaseUrl(url))
            throw new ArgumentException("Base URL must be a valid public root HTTPS URL without path prefixes, userinfo, query, fragment, IP literals, or private hosts.", nameof(url));

        var normalized = url!.TrimEnd('/');
        return new Uri(normalized, UriKind.Absolute);
    }

    /// <summary>
    /// Validates a Paymos Payment API key (pk_live_... or pk_test_...). Explicitly rejects rk_* Payout keys.
    /// </summary>
    public static void ValidatePaymentApiKeyFormat(string? apiKey)
    {
        PaymosCrypto.ValidateApiKey(apiKey);
        if (apiKey!.StartsWith("rk_", StringComparison.Ordinal))
            throw new ArgumentException("Payout API keys (rk_...) cannot be used for checkout payments. Provide a Payment API key (pk_live_... or pk_test_...).", nameof(apiKey));

        if (!apiKey.StartsWith("pk_live_", StringComparison.Ordinal)
            && !apiKey.StartsWith("pk_test_", StringComparison.Ordinal))
        {
            throw new ArgumentException("Payment API key must begin with 'pk_live_' or 'pk_test_'.", nameof(apiKey));
        }
    }

    /// <summary>
    /// Validates a Paymos Payment API secret (sk_live_... or sk_test_...) and enforces environment parity
    /// when paired with an API key.
    /// </summary>
    public static void ValidateApiSecretFormat(string? apiSecret, string? pairedApiKey = null)
    {
        PaymosCrypto.ValidateApiSecret(apiSecret);
        var isLiveSecret = apiSecret!.StartsWith("sk_live_", StringComparison.Ordinal);
        var isTestSecret = apiSecret.StartsWith("sk_test_", StringComparison.Ordinal);

        if (!isLiveSecret && !isTestSecret)
            throw new ArgumentException("API secret must begin with 'sk_live_' or 'sk_test_'.", nameof(apiSecret));

        if (!string.IsNullOrWhiteSpace(pairedApiKey))
        {
            var isLiveKey = pairedApiKey.StartsWith("pk_live_", StringComparison.Ordinal);
            var isTestKey = pairedApiKey.StartsWith("pk_test_", StringComparison.Ordinal);
            if ((isLiveKey && !isLiveSecret) || (isTestKey && !isTestSecret))
                throw new ArgumentException("API key and API secret environments do not match (pk_live_ requires sk_live_; pk_test_ requires sk_test_).", nameof(apiSecret));
        }
    }

    /// <summary>
    /// Validates a Paymos webhook signing secret (whsec_...) and enforces explicit whsec_live_/whsec_test_
    /// environment prefix parity when paired with an API key (keeping generic unprefixed whsec_* accepted).
    /// </summary>
    public static void ValidateWebhookSecretFormat(string? webhookSecret, string? pairedApiKey = null)
    {
        if (string.IsNullOrWhiteSpace(webhookSecret) || ContainsNullOrControl(webhookSecret))
            throw new ArgumentException("Webhook secret cannot be empty or contain control characters.", nameof(webhookSecret));

        if (!webhookSecret.StartsWith("whsec_", StringComparison.Ordinal))
            throw new ArgumentException("Webhook secret must begin with 'whsec_'.", nameof(webhookSecret));

        if (!string.IsNullOrWhiteSpace(pairedApiKey) && !IsWebhookSecretCompatibleWithApiKey(webhookSecret, pairedApiKey))
        {
            throw new ArgumentException(
                "API key and webhook secret environments do not match (pk_live_ cannot use whsec_test_; pk_test_ cannot use whsec_live_).",
                nameof(webhookSecret));
        }
    }

    /// <summary>
    /// Returns true when the webhook secret has no explicit environment prefix (generic whsec_*)
    /// or when its explicit whsec_live_/whsec_test_ prefix matches the paired API key's pk_live_/pk_test_ prefix.
    /// </summary>
    public static bool IsWebhookSecretCompatibleWithApiKey(string? webhookSecret, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(webhookSecret) || string.IsNullOrWhiteSpace(apiKey))
            return true;

        var trimmedSecret = webhookSecret.Trim();
        var trimmedKey = apiKey.Trim();

        var isLiveSecret = trimmedSecret.StartsWith("whsec_live_", StringComparison.Ordinal);
        var isTestSecret = trimmedSecret.StartsWith("whsec_test_", StringComparison.Ordinal);
        if (!isLiveSecret && !isTestSecret)
            return true;

        var isLiveKey = trimmedKey.StartsWith("pk_live_", StringComparison.Ordinal);
        var isTestKey = trimmedKey.StartsWith("pk_test_", StringComparison.Ordinal);
        if (isLiveKey && isTestSecret)
            return false;
        if (isTestKey && isLiveSecret)
            return false;

        return true;
    }

    public static void ValidateProjectIdFormat(string? projectId)
    {
        ValidateProjectId(projectId);
        if (!projectId!.StartsWith("prj_", StringComparison.Ordinal))
            throw new ArgumentException("Project ID must begin with 'prj_'.", nameof(projectId));
    }

    public static bool IsTestApiKey(string? apiKey) =>
        !string.IsNullOrWhiteSpace(apiKey) && apiKey.Trim().StartsWith("pk_test_", StringComparison.Ordinal);

    /// <summary>
    /// Validates a strictly positive decimal string: no whitespace, no sign, 1..20 integer digits,
    /// optional 1..18 fractional digits, and at least one non-zero digit.
    /// </summary>
    public static bool IsValidPositiveDecimalAmount(string? amount)
    {
        if (!IsValidNonNegativeDecimalAmount(amount))
            return false;

        foreach (var ch in amount!)
        {
            if (ch is >= '1' and <= '9')
                return true;
        }

        return false;
    }

    /// <summary>
    /// Validates a non-negative decimal string (used for <c>products[].unit_amount</c>):
    /// no whitespace, no sign, 1..20 integer digits, optional 1..18 fractional digits.
    /// </summary>
    public static bool IsValidNonNegativeDecimalAmount(string? amount)
    {
        if (string.IsNullOrEmpty(amount) || ContainsNullByte(amount))
            return false;

        return DecimalAmountRegex().IsMatch(amount);
    }

    /// <summary>
    /// Formats an order or product amount using canonical precision for the given Paymos currency:
    /// 0 decimals for JPY/KRW/VND/CLP, 3 decimals for BHD/KWD, 2 decimals for all other fiats
    /// and stablecoins (USDT/USDC/USD1/DAI), and up to 6 decimals for XAUT.
    /// </summary>
    public static string FormatCurrencyAmount(decimal amount, string currency, bool allowZero = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var code = currency.Trim().ToUpperInvariant();

        if (allowZero ? amount < 0m : amount <= 0m)
            throw new ArgumentOutOfRangeException(nameof(amount), allowZero ? "Amount cannot be negative." : "Amount must be strictly positive.");

        if (PaymosConstants.SupportedFiatCurrencies.Contains(code))
        {
            var minorUnits = PaymosConstants.GetFiatMinorUnits(code);
            return allowZero
                ? FormatNonNegativeAmount(amount, minorUnits)
                : FormatPositiveAmount(amount, minorUnits);
        }

        if (PaymosConstants.SupportedCryptoAssets.Contains(code))
        {
            var precision = PaymosConstants.GetCryptoInvoicePrecision(code);
            if (precision == 2)
            {
                return allowZero
                    ? FormatNonNegativeAmount(amount, 2)
                    : FormatPositiveAmount(amount, 2);
            }

            // XAUT: up to 6 decimal places (matches FeeCalculator.InvoicePrecision).
            var rounded = Math.Round(amount, precision, MidpointRounding.AwayFromZero);
            if (!allowZero && rounded <= 0m)
                throw new ArgumentOutOfRangeException(nameof(amount), "Rounded crypto amount must be strictly positive.");

            var raw = rounded.ToString("0.00####", CultureInfo.InvariantCulture);
            if (!(allowZero ? IsValidNonNegativeDecimalAmount(raw) : IsValidPositiveDecimalAmount(raw)))
                throw new ArgumentException("Formatted crypto amount is not a valid Paymos decimal string.", nameof(amount));
            return raw;
        }

        throw new ArgumentException($"Unsupported Paymos currency: '{currency}'.", nameof(currency));
    }

    public static decimal RoundCurrencyAmount(decimal amount, string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var code = currency.Trim().ToUpperInvariant();
        if (PaymosConstants.SupportedFiatCurrencies.Contains(code))
            return Math.Round(amount, PaymosConstants.GetFiatMinorUnits(code), MidpointRounding.AwayFromZero);

        if (PaymosConstants.SupportedCryptoAssets.Contains(code))
            return Math.Round(amount, PaymosConstants.GetCryptoInvoicePrecision(code), MidpointRounding.AwayFromZero);

        throw new ArgumentException($"Unsupported Paymos currency: '{currency}'.", nameof(currency));
    }

    public static string FormatPositiveAmount(decimal amount, int decimals = 2)
    {
        if (amount <= 0m)
            throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be strictly positive.");

        if (decimals < 0 || decimals > 18)
            throw new ArgumentOutOfRangeException(nameof(decimals), "Decimal places must be between 0 and 18.");

        var rounded = Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
        if (rounded <= 0m)
            throw new ArgumentOutOfRangeException(nameof(amount), "Rounded amount must be strictly positive.");

        var formatted = rounded.ToString($"F{decimals}", CultureInfo.InvariantCulture);
        if (!IsValidPositiveDecimalAmount(formatted))
            throw new ArgumentException("Formatted amount is not a valid Paymos decimal string.", nameof(amount));

        return formatted;
    }

    public static string FormatNonNegativeAmount(decimal amount, int decimals = 2)
    {
        if (amount < 0m)
            throw new ArgumentOutOfRangeException(nameof(amount), "Unit amount cannot be negative.");

        if (decimals < 0 || decimals > 18)
            throw new ArgumentOutOfRangeException(nameof(decimals), "Decimal places must be between 0 and 18.");

        var rounded = Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
        var formatted = rounded.ToString($"F{decimals}", CultureInfo.InvariantCulture);
        if (!IsValidNonNegativeDecimalAmount(formatted))
            throw new ArgumentException("Formatted unit amount is not a valid Paymos decimal string.", nameof(amount));

        return formatted;
    }

    /// <summary>
    /// Strips HTML tags (including multiline), decodes HTML entities, removes control/NUL characters
    /// and template markers ('{{' / '}}'), normalizes whitespace, and truncates safely on Unicode
    /// scalar (Rune) boundaries so UTF-16 surrogate pairs are never split.
    /// </summary>
    public static string? SanitizeAndTruncateText(string? input, int maxScalars)
    {
        if (maxScalars < 1)
            throw new ArgumentOutOfRangeException(nameof(maxScalars), "maxScalars must be positive.");

        if (string.IsNullOrWhiteSpace(input))
            return null;

        var stripped = HtmlTagRegex().Replace(input, " ");
        var decoded = WebUtility.HtmlDecode(stripped);

        // NEW-LOW-1: Remove NUL, Unicode bidi overrides/isolates, and control characters BEFORE
        // template-marker / tag stripping so split sequences like "$\u202E{env}" or "{\0{secret}}"
        // cannot re-assemble into active markers afterward.
        var cleanedBuilder = new StringBuilder(decoded.Length);
        foreach (var rune in decoded.EnumerateRunes())
        {
            if (rune.Value == 0)
                continue;
            // Strip Unicode bidi override / isolate characters (U+202A..U+202E, U+2066..U+2069).
            if (rune.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069))
                continue;
            if (Rune.IsControl(rune))
            {
                cleanedBuilder.Append(' ');
                continue;
            }
            cleanedBuilder.Append(rune.ToString());
        }

        // Strip any tags revealed by HTML decoding or invisible-char removal, then strip template markers until stable.
        var sanitized = HtmlTagRegex().Replace(cleanedBuilder.ToString(), " ");
        string previous;
        do
        {
            previous = sanitized;
            sanitized = sanitized
                .Replace("{{", " ", StringComparison.Ordinal)
                .Replace("}}", " ", StringComparison.Ordinal)
                .Replace("${", " ", StringComparison.Ordinal)
                .Replace("#{", " ", StringComparison.Ordinal)
                .Replace("{%", " ", StringComparison.Ordinal)
                .Replace("%}", " ", StringComparison.Ordinal)
                .Replace("<%", " ", StringComparison.Ordinal)
                .Replace("%>", " ", StringComparison.Ordinal)
                .Replace('<', ' ')
                .Replace('>', ' ');
        } while (!string.Equals(sanitized, previous, StringComparison.Ordinal));

        var normalized = MultiWhitespaceRegex().Replace(sanitized, " ").Trim();
        if (normalized.Length == 0)
            return null;

        return TruncateByScalars(normalized, maxScalars);
    }

    public static string TruncateByScalars(string input, int maxScalars)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (maxScalars < 1)
            throw new ArgumentOutOfRangeException(nameof(maxScalars));

        var count = 0;
        var builder = new StringBuilder(Math.Min(input.Length, maxScalars * 2));
        foreach (var rune in input.EnumerateRunes())
        {
            if (count >= maxScalars)
                break;
            builder.Append(rune.ToString());
            count++;
        }

        return builder.ToString();
    }

    public static int CountUnicodeScalars(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
            count++;
        return count;
    }

    public static void ValidateProjectId(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || ContainsNullOrControl(projectId))
            throw new ArgumentException("Project ID is required and cannot contain control characters.", nameof(projectId));

        if (!string.Equals(projectId, projectId.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Project ID cannot contain leading or trailing whitespace.", nameof(projectId));

        if (projectId.Length > 128)
            throw new ArgumentException("Project ID exceeds the maximum allowed length of 128 UTF-16 code units.", nameof(projectId));
    }

    public static void ValidateExternalOrderId(string? externalOrderId)
    {
        if (string.IsNullOrWhiteSpace(externalOrderId) || ContainsNullOrControl(externalOrderId))
            throw new ArgumentException("external_order_id is required and cannot contain control or NUL characters.", nameof(externalOrderId));

        if (externalOrderId.Length > PaymosConstants.MaxExternalOrderIdLength)
            throw new ArgumentException($"external_order_id must be at most {PaymosConstants.MaxExternalOrderIdLength} UTF-16 code units.", nameof(externalOrderId));
    }

    public static void ValidateCancelReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || ContainsNullByte(reason))
            throw new ArgumentException("Cancellation reason is required and cannot contain NUL bytes.", nameof(reason));

        if (reason.Length < 1 || reason.Length > PaymosConstants.MaxCancelReasonLength)
            throw new ArgumentException($"Cancellation reason must be between 1 and {PaymosConstants.MaxCancelReasonLength} UTF-16 code units.", nameof(reason));
    }

    public static void ValidateRefundExternalOrderId(string? externalOrderId)
    {
        if (string.IsNullOrWhiteSpace(externalOrderId) || ContainsNullOrControl(externalOrderId))
            throw new ArgumentException("Refund external_order_id is required and cannot contain control or NUL characters.", nameof(externalOrderId));

        if (externalOrderId.Length < 1 || externalOrderId.Length > PaymosConstants.MaxRefundExternalOrderIdLength)
            throw new ArgumentException($"Refund external_order_id must be between 1 and {PaymosConstants.MaxRefundExternalOrderIdLength} UTF-16 code units.", nameof(externalOrderId));
    }

    public static void ValidateResourceId(string? id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id) || ContainsNullOrControl(id))
            throw new ArgumentException("Identifier is required and cannot contain control or NUL characters.", paramName);

        if (id is "." or "..")
            throw new ArgumentException("Identifier cannot be a path traversal segment.", paramName);
    }

    public static void ValidateInvoiceCurrencyAndNetwork(string? currency, string? network)
    {
        if (string.IsNullOrWhiteSpace(currency) || ContainsNullOrControl(currency))
            throw new ArgumentException("Currency is required and cannot contain control or NUL characters.", nameof(currency));

        if (!string.Equals(currency, currency.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Currency cannot contain leading or trailing whitespace.", nameof(currency));

        var normalizedCurrency = currency.ToUpperInvariant();
        if (!CurrencyCodeRegex().IsMatch(normalizedCurrency))
            throw new ArgumentException($"Invalid currency code: '{currency}'.", nameof(currency));

        var isFiat = PaymosConstants.SupportedFiatCurrencies.Contains(normalizedCurrency);
        var isCrypto = PaymosConstants.SupportedCryptoAssets.Contains(normalizedCurrency);
        if (!isFiat && !isCrypto)
            throw new ArgumentException($"Unsupported Paymos currency: '{currency}'.", nameof(currency));

        if (network is null)
            return;

        if (ContainsNullOrControl(network))
            throw new ArgumentException("Network cannot contain control or NUL characters.", nameof(network));

        if (string.IsNullOrWhiteSpace(network))
            throw new ArgumentException("Network must be omitted (null) rather than blank.", nameof(network));

        if (!string.Equals(network, network.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Network cannot contain leading or trailing whitespace.", nameof(network));

        if (isFiat)
            throw new ArgumentException($"Network must be omitted when pricing an invoice in fiat currency '{normalizedCurrency}'.", nameof(network));

        if (!PaymosConstants.SupportedDepositNetworks.Contains(network))
            throw new ArgumentException($"Unsupported Paymos deposit network: '{network}'.", nameof(network));
    }

    public static void ValidateInvoiceProducts(IReadOnlyList<PaymosInvoiceProduct>? products)
    {
        if (products is null)
            return;

        if (products.Count < 1 || products.Count > PaymosConstants.MaxInvoiceProducts)
            throw new ArgumentException($"Invoice products must contain between 1 and {PaymosConstants.MaxInvoiceProducts} items when provided.", nameof(products));

        for (var i = 0; i < products.Count; i++)
        {
            var item = products[i] ?? throw new ArgumentException($"Invoice product at index {i} cannot be null.", nameof(products));
            if (string.IsNullOrWhiteSpace(item.Title) || ContainsNullOrControl(item.Title))
                throw new ArgumentException($"Invoice product title at index {i} is required and cannot contain control or NUL characters.", nameof(products));
            if (CountUnicodeScalars(item.Title) > PaymosConstants.MaxProductTitleScalars)
                throw new ArgumentException($"Invoice product title at index {i} exceeds {PaymosConstants.MaxProductTitleScalars} Unicode scalars.", nameof(products));
            if (item.Description is not null)
            {
                if (ContainsNullOrControl(item.Description))
                    throw new ArgumentException($"Invoice product description at index {i} cannot contain control or NUL characters.", nameof(products));
                if (CountUnicodeScalars(item.Description) > PaymosConstants.MaxProductDescriptionScalars)
                    throw new ArgumentException($"Invoice product description at index {i} exceeds {PaymosConstants.MaxProductDescriptionScalars} Unicode scalars.", nameof(products));
            }
            if (item.Quantity < 1)
                throw new ArgumentException($"Invoice product quantity at index {i} must be at least 1.", nameof(products));
            if (!IsValidNonNegativeDecimalAmount(item.UnitAmount))
                throw new ArgumentException($"Invoice product unit_amount at index {i} must be a non-negative decimal string.", nameof(products));
        }
    }

    public static void ValidateCreateInvoiceRequest(PaymosCreateInvoiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateProjectId(request.ProjectId);

        if (!IsValidPositiveDecimalAmount(request.Amount))
            throw new ArgumentException("Invoice amount must be a strictly positive decimal string (1..20 integer digits, 0..18 fractional digits, no whitespace).", nameof(request));

        ValidateInvoiceCurrencyAndNetwork(request.Currency, request.Network);
        ValidateExternalOrderId(request.ExternalOrderId);

        if (request.CustomerFeePercent is > 100)
            throw new ArgumentOutOfRangeException(nameof(request), "customer_fee_percent must be between 0 and 100.");

        if (request.ClientId is not null)
        {
            if (string.IsNullOrWhiteSpace(request.ClientId)
                || ContainsNullOrControl(request.ClientId)
                || request.ClientId.Length > PaymosConstants.MaxClientIdLength)
            {
                throw new ArgumentException($"client_id must be a non-blank string of at most {PaymosConstants.MaxClientIdLength} UTF-16 code units without control or NUL characters.", nameof(request));
            }
        }

        ValidateInvoiceProducts(request.Products);
    }

    public static void ValidateCreateRefundRequest(PaymosCreateRefundRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateResourceId(request.InvoiceId, nameof(request));
        if (request.Mode is not (PaymosRefundMode.Full or PaymosRefundMode.Overpayment))
            throw new ArgumentOutOfRangeException(nameof(request), "Refund mode must be full or overpayment.");
        ValidateRefundExternalOrderId(request.ExternalOrderId);
    }

    private static bool HasDisallowedUrlCharacters(string url, bool requireAscii)
    {
        foreach (var ch in url)
        {
            if (ch <= 0x20 || ch == 0x7F || char.IsControl(ch) || ch == '\\')
                return true;
            if (requireAscii && ch >= 0x7F)
                return true;
        }

        return false;
    }

    private static bool TryExtractHttpsAuthorityAndHost(string url, out string rawHost, out string rawPath, out Uri uri)
    {
        rawHost = "";
        rawPath = "";
        uri = null!;

        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        var afterScheme = url.AsSpan(8);
        if (afterScheme.IsEmpty)
            return false;

        var authorityEnd = afterScheme.IndexOfAny('/', '?', '#');
        var authority = authorityEnd >= 0 ? afterScheme[..authorityEnd] : afterScheme;
        if (authority.IsEmpty)
            return false;

        if (authorityEnd >= 0 && afterScheme[authorityEnd] == '/')
        {
            var rest = afterScheme[authorityEnd..];
            var pathEnd = rest.IndexOfAny('?', '#');
            rawPath = (pathEnd >= 0 ? rest[..pathEnd] : rest).ToString();
        }

        // Reject userinfo (`user:pass@host`) and IPv6 brackets (`[::1]`).
        if (authority.IndexOf('@') >= 0 || authority.IndexOf('[') >= 0 || authority.IndexOf(']') >= 0)
            return false;

        var colonIndex = authority.IndexOf(':');
        if (colonIndex >= 0)
        {
            // Only allow a single explicit `:443` port; reject IPv6 colons and all non-443 ports.
            var portSpan = authority[(colonIndex + 1)..];
            if (!portSpan.Equals("443", StringComparison.Ordinal))
                return false;
            authority = authority[..colonIndex];
            if (authority.IsEmpty || authority.IndexOf(':') >= 0)
                return false;
        }

        rawHost = authority.ToString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed is null)
            return false;

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(parsed.UserInfo))
            return false;

        if (parsed.Port != 443)
            return false;

        if (parsed.HostNameType != UriHostNameType.Dns)
            return false;

        uri = parsed;
        return true;
    }

    private static bool IsPublicRoutableHostname(string rawHost, Uri uri)
    {
        if (string.IsNullOrEmpty(rawHost) || rawHost.Length > 253)
            return false;

        // Reject leading/trailing dots (`localhost.`, `.example.com`) and empty labels.
        if (rawHost.StartsWith('.') || rawHost.EndsWith('.') || rawHost.Contains("..", StringComparison.Ordinal))
            return false;

        // Reject raw IPv4/IPv6 literals before and after URI normalization.
        if (IPAddress.TryParse(rawHost, out _) || IPAddress.TryParse(uri.DnsSafeHost, out _))
            return false;

        var rawLabels = rawHost.Split('.');
        if (rawLabels.Length < 2)
            return false;

        // Reject shorthand, octal, hex, or decimal IPv4 encodings such as 0177.0.0.1, 0x7f.0.0.1, 127.1.
        if (rawLabels.All(label => NumericLabelRegex().IsMatch(label) || HexLabelRegex().IsMatch(label)))
            return false;

        string asciiHost;
        try
        {
            asciiHost = StrictIdn.GetAscii(rawHost).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (asciiHost.Length == 0 || asciiHost.Length > 253)
            return false;

        if (BlockedExactHosts.Contains(asciiHost))
            return false;

        foreach (var suffix in BlockedHostSuffixes)
        {
            if (asciiHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var labels = asciiHost.Split('.');
        if (labels.Length < 2)
            return false;

        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || !AsciiDnsLabelRegex().IsMatch(label))
                return false;

            if (label.StartsWith("xn--", StringComparison.Ordinal))
            {
                if (!IsValidPunycodeLabel(label))
                    return false;
            }
        }

        // Validate TLD: strictly 2+ ASCII letters or a valid punycode IDN TLD.
        var tld = labels[^1];
        if (tld.StartsWith("xn--", StringComparison.Ordinal))
        {
            if (!IsValidPunycodeTld(tld))
                return false;
        }
        else if (!AsciiTldRegex().IsMatch(tld))
        {
            return false;
        }

        return true;
    }

    private static bool IsValidPunycodeLabel(string label)
    {
        if (label.Length <= 4)
            return false;

        try
        {
            var decoded = StrictIdn.GetUnicode(label);
            if (string.IsNullOrEmpty(decoded) || string.Equals(decoded, label, StringComparison.OrdinalIgnoreCase))
                return false;

            var reencoded = StrictIdn.GetAscii(decoded);
            return string.Equals(reencoded, label, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsValidPunycodeTld(string tld)
    {
        if (!IsValidPunycodeLabel(tld))
            return false;

        try
        {
            var decoded = StrictIdn.GetUnicode(tld);
            if (decoded.Length < 2)
                return false;

            var hasNonAsciiLetter = false;
            foreach (var rune in decoded.EnumerateRunes())
            {
                var category = Rune.GetUnicodeCategory(rune);
                if (category is not (UnicodeCategory.LowercaseLetter
                    or UnicodeCategory.UppercaseLetter
                    or UnicodeCategory.TitlecaseLetter
                    or UnicodeCategory.ModifierLetter
                    or UnicodeCategory.OtherLetter
                    or UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark))
                {
                    return false;
                }

                if (!rune.IsAscii)
                    hasNonAsciiLetter = true;
            }

            return hasNonAsciiLetter;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
