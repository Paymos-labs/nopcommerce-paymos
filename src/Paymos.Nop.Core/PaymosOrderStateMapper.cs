using System.Globalization;
using System.Text.Json;

namespace Paymos.Nop.Core;

public enum PaymosNopPaymentStatus
{
    Pending = 10,
    Authorized = 20,
    Paid = 30,
    PartiallyRefunded = 35,
    Refunded = 40,
    Voided = 50,
}

public enum PaymosOrderTransitionAction
{
    NoOp,
    MarkPaid,
    MarkRefunded,
    AddNoteOnly,
    FlagManualReview,
    RejectMismatch,
}

public sealed record PaymosOrderSnapshot
{
    public required int OrderId { get; init; }
    public required PaymosNopPaymentStatus CurrentPaymentStatus { get; init; }
    public required decimal ExpectedAmount { get; init; }
    public required string ExpectedCurrency { get; init; }
    public required string ExpectedInvoiceId { get; init; }
    public required string ExpectedExternalOrderId { get; init; }
    public required string ExpectedProjectId { get; init; }
    public required bool ExpectedIsTest { get; init; }
    public bool IsOrderCancelled { get; init; }
    public IReadOnlySet<string>? HistoricalInvoiceIds { get; init; }
}

public sealed record PaymosOrderTransitionResult
{
    public required PaymosOrderTransitionAction Action { get; init; }
    public required string Note { get; init; }
    public string? InvoiceId { get; init; }
    public string? TxHash { get; init; }
    public string? WithdrawalId { get; init; }
    public bool IsRefundFailure { get; init; }
    public bool IsHistoricalLatePayment { get; init; }
}

/// <summary>
/// Pure, idempotent state transition mapper between canonical Paymos webhook events and nopCommerce order states.
/// Enforces non-empty invoice_id, project_id, is_test environment isolation, external_order_id, amount,
/// currency, and strict refund mode consistency checks.
/// </summary>
public static class PaymosOrderStateMapper
{
    public static PaymosOrderTransitionResult Evaluate(PaymosWebhookEvent webhookEvent, PaymosOrderSnapshot order)
    {
        ArgumentNullException.ThrowIfNull(webhookEvent);
        ArgumentNullException.ThrowIfNull(order);

        var eventType = webhookEvent.EventType.Trim().ToLowerInvariant();
        var data = webhookEvent.Data;
        var invoiceId = ExtractString(data, "invoice_id");
        var externalOrderId = ExtractExternalOrderId(data);
        var txHash = ExtractLatestTxHash(data);
        var withdrawalId = ExtractString(data, "withdrawal_id");

        var isInvoiceEvent = eventType.StartsWith("invoice.", StringComparison.Ordinal);
        var isRefundWithdrawalEvent = IsRefundWithdrawalEvent(eventType, data);

        if (!isInvoiceEvent && !isRefundWithdrawalEvent)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook event '{webhookEvent.EventType}' does not target a nopCommerce order.",
            };
        }

        // H1: Require non-empty ExpectedInvoiceId and non-empty event invoice_id (no null bypass).
        if (string.IsNullOrWhiteSpace(order.ExpectedInvoiceId))
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.RejectMismatch,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook rejected: order #{order.OrderId} has no bound Paymos invoice_id.",
            };
        }

        if (string.IsNullOrWhiteSpace(invoiceId))
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.RejectMismatch,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook rejected: event '{webhookEvent.EventType}' is missing data.invoice_id.",
            };
        }

        // C1: Enforce strict project_id isolation (reject if absent or mismatched).
        var eventProjectId = ExtractString(data, "project_id");
        if (string.IsNullOrWhiteSpace(order.ExpectedProjectId)
            || string.IsNullOrWhiteSpace(eventProjectId)
            || !string.Equals(order.ExpectedProjectId, eventProjectId, StringComparison.Ordinal))
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.RejectMismatch,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook rejected: project_id '{eventProjectId ?? "<missing>"}' does not match order project '{order.ExpectedProjectId}'.",
            };
        }

        // C1: Enforce strict is_test environment isolation (Sandbox vs Production; reject if absent or mismatched).
        var eventIsTest = ExtractBool(data, "is_test");
        if (!eventIsTest.HasValue || eventIsTest.Value != order.ExpectedIsTest)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.RejectMismatch,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook rejected: is_test '{eventIsTest?.ToString() ?? "<missing>"}' does not match order environment is_test={order.ExpectedIsTest}.",
            };
        }

        // Check invoice_id match (invoice.paid_late may also match a recorded historical invoice ID).
        var matchesCurrentInvoice = string.Equals(order.ExpectedInvoiceId, invoiceId, StringComparison.Ordinal);
        var matchesHistoricalInvoice = !matchesCurrentInvoice
            && eventType == "invoice.paid_late"
            && order.HistoricalInvoiceIds is not null
            && order.HistoricalInvoiceIds.Contains(invoiceId);

        if (!matchesCurrentInvoice && !matchesHistoricalInvoice)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.RejectMismatch,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                Note = $"Paymos webhook rejected: invoice_id '{invoiceId}' does not match order invoice '{order.ExpectedInvoiceId}'.",
            };
        }

        if (isRefundWithdrawalEvent)
        {
            return EvaluateRefundWithdrawalEvent(order, eventType, data, invoiceId, withdrawalId, txHash);
        }

        // For current-invoice events, enforce strict external_order_id equality (no null bypass).
        if (matchesCurrentInvoice)
        {
            if (string.IsNullOrWhiteSpace(order.ExpectedExternalOrderId)
                || string.IsNullOrWhiteSpace(externalOrderId)
                || !string.Equals(order.ExpectedExternalOrderId, externalOrderId, StringComparison.Ordinal))
            {
                return new PaymosOrderTransitionResult
                {
                    Action = PaymosOrderTransitionAction.RejectMismatch,
                    InvoiceId = invoiceId,
                    Note = $"Paymos webhook rejected: external_order_id '{externalOrderId ?? "<missing>"}' does not match order external ID '{order.ExpectedExternalOrderId}'.",
                };
            }
        }

        // Canonical Paymos invoice events only (L2: non-canonical aliases dropped).
        return eventType switch
        {
            "invoice.paid" or "invoice.paid_over" =>
                EvaluateInvoicePaid(order, eventType, data, invoiceId, txHash),

            "invoice.underpaid_waiting" =>
                EvaluatePartialPayment(order, eventType, data, invoiceId, txHash),

            "invoice.confirming" or "invoice.awaiting_payment" =>
                EvaluateInFlight(order, eventType, invoiceId, txHash),

            // M2: Underpaid closed invoice received partial funds — NEVER auto-cancel; flag for manual review.
            "invoice.underpaid" =>
                EvaluateInvoiceUnderpaid(order, data, invoiceId, txHash),

            // M2: Expired/cancelled invoices leave the order Pending so Retry Payment works cleanly.
            "invoice.expired" or "invoice.cancelled" =>
                EvaluateInvoiceExpiredOrCancelled(order, eventType, invoiceId),

            // L2: Distinct admin guidance when order is already paid/refunded vs unpaid/closed.
            "invoice.paid_late" =>
                EvaluateInvoicePaidLate(order, webhookEvent.EventId, invoiceId, txHash, matchesHistoricalInvoice),

            _ => new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                Note = $"Paymos webhook event '{webhookEvent.EventType}' is not a handled canonical invoice event.",
            },
        };
    }

    public static string? ExtractExternalOrderId(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        if (data.TryGetProperty("order", out var orderObj) && orderObj.ValueKind == JsonValueKind.Object)
        {
            var fromOrder = ExtractString(orderObj, "external_id") ?? ExtractString(orderObj, "external_order_id");
            if (!string.IsNullOrWhiteSpace(fromOrder))
                return fromOrder;
        }

        return ExtractString(data, "external_order_id");
    }

    public static string? ExtractInvoiceId(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object ? ExtractString(data, "invoice_id") : null;

    public static string? ExtractWithdrawalId(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object ? ExtractString(data, "withdrawal_id") : null;

    public static bool IsRefundWithdrawalEvent(string eventType, JsonElement data)
    {
        var normalized = eventType.Trim().ToLowerInvariant();
        if (normalized is not ("withdrawal.completed" or "withdrawal.failed" or "withdrawal.cancelled" or "withdrawal.completion_rewound"))
            return false;

        if (data.ValueKind != JsonValueKind.Object)
            return false;

        var type = ExtractString(data, "type");
        if (string.Equals(type, "refund", StringComparison.OrdinalIgnoreCase))
            return true;

        var hasInvoiceId = !string.IsNullOrWhiteSpace(ExtractString(data, "invoice_id"));
        var hasMode = !string.IsNullOrWhiteSpace(ExtractString(data, "mode"));
        return hasInvoiceId && hasMode;
    }

    private static PaymosOrderTransitionResult EvaluateInvoicePaid(
        PaymosOrderSnapshot order,
        string eventType,
        JsonElement data,
        string invoiceId,
        string? txHash)
    {
        if (order.CurrentPaymentStatus is PaymosNopPaymentStatus.Paid
            or PaymosNopPaymentStatus.PartiallyRefunded
            or PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                TxHash = txHash,
                Note = $"Paymos event '{eventType}' ignored: order #{order.OrderId} is already in status {order.CurrentPaymentStatus}.",
            };
        }

        if (order.IsOrderCancelled || order.CurrentPaymentStatus == PaymosNopPaymentStatus.Voided)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.FlagManualReview,
                InvoiceId = invoiceId,
                TxHash = txHash,
                Note = $"Paymos event '{eventType}' arrived for cancelled/voided order #{order.OrderId} (invoice {invoiceId}). Manual review required.",
            };
        }

        if (!VerifyOrderAmountAndCurrency(data, order.ExpectedAmount, order.ExpectedCurrency, out var mismatchReason))
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.FlagManualReview,
                InvoiceId = invoiceId,
                TxHash = txHash,
                Note = $"Paymos payment requires manual review: {mismatchReason}",
            };
        }

        var overpaidSuffix = eventType == "invoice.paid_over"
            ? " (customer overpaid; excess credited to your Paymos balance)"
            : "";
        var txSuffix = !string.IsNullOrWhiteSpace(txHash) ? $" TxHash: {txHash}." : "";

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.MarkPaid,
            InvoiceId = invoiceId,
            TxHash = txHash,
            Note = $"Paymos invoice {invoiceId} settled ({eventType}){overpaidSuffix}.{txSuffix}",
        };
    }

    private static PaymosOrderTransitionResult EvaluatePartialPayment(
        PaymosOrderSnapshot order,
        string eventType,
        JsonElement data,
        string invoiceId,
        string? txHash)
    {
        if (order.CurrentPaymentStatus is PaymosNopPaymentStatus.Paid
            or PaymosNopPaymentStatus.PartiallyRefunded
            or PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                Note = $"Paymos partial-payment event '{eventType}' ignored because order #{order.OrderId} is already {order.CurrentPaymentStatus}.",
            };
        }

        string? remaining = null;
        string? paymentCurrency = null;
        if (data.TryGetProperty("payment", out var payment) && payment.ValueKind == JsonValueKind.Object)
        {
            remaining = ExtractString(payment, "remaining");
            paymentCurrency = ExtractString(payment, "currency");
        }

        var detail = !string.IsNullOrWhiteSpace(remaining)
            ? $" Remaining balance: {remaining} {paymentCurrency ?? ""}".TrimEnd() + "."
            : "";

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.AddNoteOnly,
            InvoiceId = invoiceId,
            TxHash = txHash,
            Note = $"Paymos partial payment received for invoice {invoiceId} ({eventType}). Order remains pending until paid in full.{detail}",
        };
    }

    private static PaymosOrderTransitionResult EvaluateInFlight(
        PaymosOrderSnapshot order,
        string eventType,
        string invoiceId,
        string? txHash)
    {
        if (order.CurrentPaymentStatus is not PaymosNopPaymentStatus.Pending)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                Note = $"Paymos event '{eventType}' ignored because order #{order.OrderId} is already {order.CurrentPaymentStatus}.",
            };
        }

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.AddNoteOnly,
            InvoiceId = invoiceId,
            TxHash = txHash,
            Note = $"Paymos invoice {invoiceId} status updated: {eventType}.",
        };
    }

    private static PaymosOrderTransitionResult EvaluateInvoiceUnderpaid(
        PaymosOrderSnapshot order,
        JsonElement data,
        string invoiceId,
        string? txHash)
    {
        if (order.CurrentPaymentStatus is PaymosNopPaymentStatus.Paid
            or PaymosNopPaymentStatus.PartiallyRefunded
            or PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                Note = $"Paymos event 'invoice.underpaid' ignored because order #{order.OrderId} is already {order.CurrentPaymentStatus}.",
            };
        }

        string? paid = null;
        string? expected = null;
        string? remaining = null;
        string? payCurrency = null;
        if (data.TryGetProperty("payment", out var payment) && payment.ValueKind == JsonValueKind.Object)
        {
            paid = ExtractString(payment, "paid");
            expected = ExtractString(payment, "expected");
            remaining = ExtractString(payment, "remaining");
            payCurrency = ExtractString(payment, "currency");
        }

        var amountsSummary = $"paid={paid ?? "unknown"}, expected={expected ?? "unknown"}, remaining={remaining ?? "unknown"}";
        if (!string.IsNullOrWhiteSpace(payCurrency))
            amountsSummary += $" ({payCurrency})";

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.FlagManualReview,
            InvoiceId = invoiceId,
            TxHash = txHash,
            Note = $"Paymos invoice {invoiceId} closed underpaid ({amountsSummary}). Partial funds were credited to your Paymos balance; order left pending for manual review (fulfill or refund).",
        };
    }

    private static PaymosOrderTransitionResult EvaluateInvoiceExpiredOrCancelled(
        PaymosOrderSnapshot order,
        string eventType,
        string invoiceId)
    {
        if (order.CurrentPaymentStatus is PaymosNopPaymentStatus.Paid
            or PaymosNopPaymentStatus.PartiallyRefunded
            or PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                Note = $"Paymos event '{eventType}' ignored because order #{order.OrderId} is already {order.CurrentPaymentStatus}.",
            };
        }

        // M2: Keep order Pending (note only) so customer can retry payment via CanRePostProcessPaymentAsync.
        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.AddNoteOnly,
            InvoiceId = invoiceId,
            Note = $"Paymos invoice {invoiceId} closed unpaid ({eventType}). Order remains Pending so the customer can retry payment or an admin can cancel it.",
        };
    }

    private static PaymosOrderTransitionResult EvaluateInvoicePaidLate(
        PaymosOrderSnapshot order,
        string eventId,
        string invoiceId,
        string? txHash,
        bool isHistoricalInvoice)
    {
        var invoiceDesc = isHistoricalInvoice ? $"historical invoice {invoiceId}" : $"invoice {invoiceId}";

        if (order.CurrentPaymentStatus is PaymosNopPaymentStatus.Paid
            or PaymosNopPaymentStatus.PartiallyRefunded
            or PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.AddNoteOnly,
                InvoiceId = invoiceId,
                TxHash = txHash,
                IsHistoricalLatePayment = isHistoricalInvoice,
                Note = $"Paymos late payment received ({eventId}) on {invoiceDesc}, but order #{order.OrderId} is already {order.CurrentPaymentStatus}. Review for duplicate payment or refund.",
            };
        }

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.AddNoteOnly,
            InvoiceId = invoiceId,
            TxHash = txHash,
            IsHistoricalLatePayment = isHistoricalInvoice,
            Note = $"Paymos late payment received ({eventId}) after {invoiceDesc} closed. Verify inventory and fulfill manually or issue a refund.",
        };
    }

    private static PaymosOrderTransitionResult EvaluateRefundWithdrawalEvent(
        PaymosOrderSnapshot order,
        string eventType,
        JsonElement data,
        string invoiceId,
        string? withdrawalId,
        string? txHash)
    {
        var mode = ExtractString(data, "mode")?.Trim().ToLowerInvariant();
        var refundAmount = ExtractString(data, "amount");
        var refundCurrency = ExtractString(data, "currency");
        var amountText = !string.IsNullOrWhiteSpace(refundAmount)
            ? $"{refundAmount} {refundCurrency ?? ""}".Trim()
            : "unknown amount";

        if (eventType is "withdrawal.failed" or "withdrawal.cancelled")
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.FlagManualReview,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                IsRefundFailure = string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase),
                Note = $"Paymos refund {withdrawalId ?? "unknown"} for invoice {invoiceId} ended with '{eventType}' ({amountText}, mode: {mode ?? "unknown"}). Reserved funds returned to your Paymos balance; manual review or refund retry required.",
            };
        }

        if (eventType == "withdrawal.completion_rewound")
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.FlagManualReview,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                Note = $"Paymos refund {withdrawalId ?? "unknown"} for invoice {invoiceId} was rewound by a chain reorganization ('withdrawal.completion_rewound', {amountText}). Do not assume refund finality until a subsequent 'withdrawal.completed' webhook confirms it.",
            };
        }

        // withdrawal.completed: C1 strict mode check — ONLY mode == "full" may mark the order Refunded.
        if (mode == "overpayment")
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.AddNoteOnly,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                Note = $"Paymos overpayment refund {withdrawalId ?? "unknown"} completed ({amountText}). Order remains {order.CurrentPaymentStatus}.",
            };
        }

        if (mode != "full")
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.FlagManualReview,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                Note = $"Paymos refund {withdrawalId ?? "unknown"} completed for invoice {invoiceId} with missing or non-full mode '{mode ?? "<missing>"}' ({amountText}). Manual review required; order status unchanged.",
            };
        }

        if (order.CurrentPaymentStatus == PaymosNopPaymentStatus.Refunded)
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                Note = $"Paymos refund event ignored: order #{order.OrderId} is already refunded.",
            };
        }

        if (order.CurrentPaymentStatus is not (PaymosNopPaymentStatus.Paid or PaymosNopPaymentStatus.PartiallyRefunded))
        {
            return new PaymosOrderTransitionResult
            {
                Action = PaymosOrderTransitionAction.NoOp,
                InvoiceId = invoiceId,
                WithdrawalId = withdrawalId,
                TxHash = txHash,
                Note = $"Paymos refund event ignored: order #{order.OrderId} is in non-refundable status {order.CurrentPaymentStatus}.",
            };
        }

        return new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.MarkRefunded,
            InvoiceId = invoiceId,
            WithdrawalId = withdrawalId,
            TxHash = txHash,
            Note = $"Paymos full refund {withdrawalId ?? "unknown"} completed for invoice {invoiceId} ({amountText}).",
        };
    }

    private static bool VerifyOrderAmountAndCurrency(
        JsonElement data,
        decimal expectedAmount,
        string expectedCurrency,
        out string mismatchReason)
    {
        mismatchReason = "";
        if (data.ValueKind != JsonValueKind.Object)
        {
            mismatchReason = "Webhook event data is missing order amount and currency.";
            return false;
        }

        string? actualAmountStr = null;
        string? actualCurrency = null;

        if (data.TryGetProperty("order", out var orderObj) && orderObj.ValueKind == JsonValueKind.Object)
        {
            actualAmountStr = ExtractString(orderObj, "amount");
            actualCurrency = ExtractString(orderObj, "currency");
        }

        if (string.IsNullOrWhiteSpace(actualAmountStr) && string.IsNullOrWhiteSpace(actualCurrency))
        {
            actualAmountStr = ExtractString(data, "amount");
            actualCurrency = ExtractString(data, "currency");
        }

        if (string.IsNullOrWhiteSpace(actualAmountStr) && string.IsNullOrWhiteSpace(actualCurrency)
            && data.TryGetProperty("payment", out var paymentObj) && paymentObj.ValueKind == JsonValueKind.Object)
        {
            var payCurrency = ExtractString(paymentObj, "currency");
            var payExpected = ExtractString(paymentObj, "expected");
            if (!string.IsNullOrWhiteSpace(payCurrency)
                && string.Equals(payCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                actualCurrency = payCurrency;
                actualAmountStr = payExpected;
            }
        }

        if (string.IsNullOrWhiteSpace(actualAmountStr) || string.IsNullOrWhiteSpace(actualCurrency))
        {
            mismatchReason = "Webhook payload does not include order amount and currency for verification.";
            return false;
        }

        if (!string.Equals(actualCurrency.Trim(), expectedCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = $"Currency mismatch: webhook reported '{actualCurrency}', expected '{expectedCurrency}'.";
            return false;
        }

        if (!PaymosValidation.IsValidPositiveDecimalAmount(actualAmountStr)
            || !decimal.TryParse(actualAmountStr, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var actualAmount))
        {
            mismatchReason = $"Invalid invoice amount '{actualAmountStr}' in webhook payload.";
            return false;
        }

        if (actualAmount != expectedAmount)
        {
            mismatchReason = $"Amount mismatch: webhook reported {actualAmountStr} {actualCurrency}, expected {expectedAmount.ToString(CultureInfo.InvariantCulture)} {expectedCurrency}.";
            return false;
        }

        return true;
    }

    private static string? ExtractString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        return prop.GetString();
    }

    private static bool? ExtractBool(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        if (!obj.TryGetProperty(propertyName, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static string? ExtractLatestTxHash(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        var directTx = ExtractString(data, "tx_hash");
        if (!string.IsNullOrWhiteSpace(directTx))
            return directTx;

        if (data.TryGetProperty("payment", out var payment)
            && payment.ValueKind == JsonValueKind.Object
            && payment.TryGetProperty("transfers", out var transfers)
            && transfers.ValueKind == JsonValueKind.Array)
        {
            string? confirmedHash = null;
            string? latestHash = null;
            foreach (var transfer in transfers.EnumerateArray())
            {
                if (transfer.ValueKind != JsonValueKind.Object)
                    continue;
                var hash = ExtractString(transfer, "tx_hash");
                if (string.IsNullOrWhiteSpace(hash))
                    continue;
                latestHash = hash;
                var status = ExtractString(transfer, "status");
                if (string.Equals(status, "confirmed", StringComparison.OrdinalIgnoreCase))
                    confirmedHash = hash;
            }

            return confirmedHash ?? latestHash;
        }

        return null;
    }
}
