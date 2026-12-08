using System.Globalization;

namespace Paymos.Nop.Core;

public enum PaymosInvoiceReuseDecision
{
    ReuseExistingUrl,
    CancelAwaitingClientAndMintNext,
    ReconcileAlreadyPaid,
    MintNextGeneration,
    CannotReplaceManualReview,
}

/// <summary>
/// Pure helper methods for deterministic external order/refund IDs, Retry Payment invoice reuse
/// decisions, and bounded persistence lists (processed webhook event IDs and invoice history).
/// </summary>
public static class PaymosOrderHelpers
{
    public const string ExternalOrderIdPrefix = "nop-";
    public const string RefundExternalOrderIdPrefix = "nop-refund-";

    /// <summary>
    /// Builds a generational external_order_id for nopCommerce orders:
    /// attempt 0 -> nop-{guid:N}; attempt >= 1 -> nop-{guid:N}-{attempt}.
    /// </summary>
    public static string BuildExternalOrderId(Guid orderGuid, int attempt = 0)
    {
        if (attempt < 0)
            throw new ArgumentOutOfRangeException(nameof(attempt), "Attempt cannot be negative.");

        return attempt == 0
            ? ExternalOrderIdPrefix + orderGuid.ToString("N")
            : $"{ExternalOrderIdPrefix}{orderGuid:N}-{attempt.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Builds a deterministic refund external_order_id:
    /// attempt 0 -> nop-refund-{guid:N}; attempt >= 1 -> nop-refund-{guid:N}-r{attempt}.
    /// Retries after timeouts reuse the same attempt number; retries after confirmed failed/cancelled
    /// refunds increment the attempt number.
    /// </summary>
    public static string BuildRefundExternalOrderId(Guid orderGuid, int attempt = 0)
    {
        if (attempt < 0)
            throw new ArgumentOutOfRangeException(nameof(attempt), "Refund attempt cannot be negative.");

        return attempt == 0
            ? RefundExternalOrderIdPrefix + orderGuid.ToString("N")
            : $"{RefundExternalOrderIdPrefix}{orderGuid:N}-r{attempt.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Extracts a nopCommerce OrderGuid from a Paymos external_order_id.
    /// Supports nop-{32hex}, nop-{32hex}-{attempt}, nop-refund-{32hex}, and nop-refund-{32hex}-r{attempt}.
    /// Sets <paramref name="isNopOrderFormat"/> to true whenever the ID carries a nopCommerce prefix.
    /// </summary>
    public static bool TryExtractOrderGuid(string? externalOrderId, out Guid orderGuid, out bool isNopOrderFormat)
    {
        orderGuid = Guid.Empty;
        isNopOrderFormat = false;

        if (string.IsNullOrWhiteSpace(externalOrderId))
            return false;

        var trimmed = externalOrderId.Trim();

        if (trimmed.StartsWith(RefundExternalOrderIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            isNopOrderFormat = true;
            var rest = trimmed[RefundExternalOrderIdPrefix.Length..];
            var dashIdx = rest.IndexOf('-');
            if (dashIdx == 32 && rest.Length > 34 && rest[33] is 'r' or 'R' && IsAsciiDigits(rest[(dashIdx + 2)..]))
                return Guid.TryParseExact(rest[..32], "N", out orderGuid);

            return rest.Length == 32 && Guid.TryParseExact(rest, "N", out orderGuid);
        }

        if (trimmed.StartsWith(ExternalOrderIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            isNopOrderFormat = true;
            var rest = trimmed[ExternalOrderIdPrefix.Length..];
            var dashIdx = rest.IndexOf('-');
            if (dashIdx == 32 && rest.Length > 33 && IsAsciiDigits(rest[(dashIdx + 1)..]))
                return Guid.TryParseExact(rest[..32], "N", out orderGuid);

            return rest.Length == 32 && Guid.TryParseExact(rest, "N", out orderGuid);
        }

        return false;
    }

    /// <summary>
    /// Decides what PostProcessPayment / Retry Payment must do when an order already has a Paymos invoice.
    /// Never cancels an address-bearing invoice (awaiting_payment / confirming / underpaid_waiting).
    /// </summary>
    public static PaymosInvoiceReuseDecision EvaluateInvoiceReuse(
        PaymosInvoice existing,
        decimal expectedAmount,
        string expectedCurrency,
        string expectedProjectId,
        bool expectedIsTest)
    {
        ArgumentNullException.ThrowIfNull(existing);

        var status = existing.Status.Trim().ToLowerInvariant();
        if (status is "paid" or "paid_over")
            return PaymosInvoiceReuseDecision.ReconcileAlreadyPaid;

        // Late-paid closed invoices retain terminal status (e.g. expired/underpaid) with paid_late_at set;
        // never mint a replacement invoice or overwrite the order's invoice binding.
        if (existing.PaidLateAt is > 0)
            return PaymosInvoiceReuseDecision.CannotReplaceManualReview;

        if (status is "expired" or "cancelled")
            return PaymosInvoiceReuseDecision.MintNextGeneration;

        // Underpaid closed invoices already credited partial funds to the merchant balance;
        // never auto-mint a replacement full invoice (would double-charge and overwrite invoice binding).
        if (status == "underpaid")
            return PaymosInvoiceReuseDecision.CannotReplaceManualReview;

        var sameProjectAndEnv = string.Equals(existing.ProjectId, expectedProjectId, StringComparison.Ordinal)
            && existing.IsTest == expectedIsTest;
        var sameCurrency = string.Equals(existing.Order.Currency, expectedCurrency, StringComparison.OrdinalIgnoreCase);
        var sameAmount = decimal.TryParse(existing.Order.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var existingAmount)
            && existingAmount == expectedAmount;

        if (status == "awaiting_client")
        {
            return sameProjectAndEnv && sameCurrency && sameAmount
                ? PaymosInvoiceReuseDecision.ReuseExistingUrl
                : PaymosInvoiceReuseDecision.CancelAwaitingClientAndMintNext;
        }

        // Address-bearing in-flight states (awaiting_payment, confirming, underpaid_waiting):
        // NEVER cancel or overwrite; reuse checkout URL if order terms still match, else require manual review.
        if (status is "awaiting_payment" or "confirming" or "underpaid_waiting")
        {
            return sameProjectAndEnv && sameCurrency && sameAmount
                ? PaymosInvoiceReuseDecision.ReuseExistingUrl
                : PaymosInvoiceReuseDecision.CannotReplaceManualReview;
        }

        return PaymosInvoiceReuseDecision.CannotReplaceManualReview;
    }

    public static HashSet<string> ParseBoundedTokenList(string? serialized)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(serialized))
            return set;

        foreach (var item in serialized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.Length > 0)
                set.Add(item);
        }

        return set;
    }

    public static string AppendBoundedToken(string? serialized, string token, int maxEntries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (maxEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));

        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(serialized))
        {
            foreach (var item in serialized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (item.Length > 0 && !string.Equals(item, token, StringComparison.Ordinal))
                    list.Add(item);
            }
        }

        list.Add(token.Trim());
        if (list.Count > maxEntries)
            list.RemoveRange(0, list.Count - maxEntries);

        return string.Join(",", list);
    }

    private static bool IsAsciiDigits(string value)
    {
        if (value.Length == 0 || value.Length > 9)
            return false;
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
                return false;
        }
        return true;
    }
}
