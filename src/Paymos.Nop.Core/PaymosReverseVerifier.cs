using System.Globalization;

namespace Paymos.Nop.Core;

public sealed record PaymosReverseVerificationResult
{
    public required bool Verified { get; init; }
    public string? MismatchReason { get; init; }
    public PaymosInvoice? LiveInvoice { get; init; }
    public PaymosRefund? LiveRefund { get; init; }

    public static PaymosReverseVerificationResult Ok(PaymosInvoice? invoice = null, PaymosRefund? refund = null) =>
        new() { Verified = true, LiveInvoice = invoice, LiveRefund = refund };

    public static PaymosReverseVerificationResult Fail(string reason, PaymosInvoice? invoice = null, PaymosRefund? refund = null) =>
        new() { Verified = false, MismatchReason = reason, LiveInvoice = invoice, LiveRefund = refund };
}

/// <summary>
/// Performs live Merchant API reverse verification (GET /v1/invoices/{id} and GET /v1/refunds/{id})
/// before any terminal order state transition is applied from an incoming webhook.
/// </summary>
public static class PaymosReverseVerifier
{
    public static bool RequiresReverseVerification(
        PaymosWebhookEvent webhookEvent,
        PaymosOrderTransitionResult proposed)
    {
        ArgumentNullException.ThrowIfNull(webhookEvent);
        ArgumentNullException.ThrowIfNull(proposed);

        if (proposed.Action is PaymosOrderTransitionAction.MarkPaid or PaymosOrderTransitionAction.MarkRefunded)
            return true;

        var eventType = webhookEvent.EventType.Trim().ToLowerInvariant();
        if (eventType is "invoice.underpaid" or "invoice.paid_late"
            or "withdrawal.failed" or "withdrawal.cancelled" or "withdrawal.completion_rewound")
        {
            return proposed.Action is PaymosOrderTransitionAction.FlagManualReview or PaymosOrderTransitionAction.AddNoteOnly;
        }

        return false;
    }

    public static async Task<PaymosReverseVerificationResult> VerifyAsync(
        PaymosApiClient client,
        PaymosWebhookEvent webhookEvent,
        PaymosOrderSnapshot order,
        PaymosOrderTransitionResult proposed,
        Guid orderGuid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(webhookEvent);
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(proposed);

        var eventType = webhookEvent.EventType.Trim().ToLowerInvariant();
        if (PaymosOrderStateMapper.IsRefundWithdrawalEvent(eventType, webhookEvent.Data))
            return await VerifyRefundTransitionAsync(client, eventType, order, proposed, cancellationToken).ConfigureAwait(false);

        return await VerifyInvoiceTransitionAsync(client, eventType, order, proposed, orderGuid, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<PaymosReverseVerificationResult> VerifyInvoiceTransitionAsync(
        PaymosApiClient client,
        string eventType,
        PaymosOrderSnapshot order,
        PaymosOrderTransitionResult proposed,
        Guid orderGuid,
        CancellationToken cancellationToken = default)
    {
        var invoiceId = proposed.InvoiceId;
        if (string.IsNullOrWhiteSpace(invoiceId))
            return PaymosReverseVerificationResult.Fail("Missing invoice_id for live reverse verification.");

        var live = await client.GetInvoiceAsync(invoiceId, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(live.InvoiceId, invoiceId, StringComparison.Ordinal))
            return PaymosReverseVerificationResult.Fail($"Live invoice_id '{live.InvoiceId}' does not match '{invoiceId}'.", live);

        if (!string.Equals(live.ProjectId, order.ExpectedProjectId, StringComparison.Ordinal))
            return PaymosReverseVerificationResult.Fail($"Live project_id '{live.ProjectId}' does not match expected '{order.ExpectedProjectId}'.", live);

        if (live.IsTest != order.ExpectedIsTest)
            return PaymosReverseVerificationResult.Fail($"Live is_test={live.IsTest} does not match expected is_test={order.ExpectedIsTest}.", live);

        // Verify external order ID matches either exact current external_order_id or historical order GUID generation.
        if (proposed.IsHistoricalLatePayment)
        {
            if (!PaymosOrderHelpers.TryExtractOrderGuid(live.Order.ExternalId, out var liveGuid, out _)
                || liveGuid != orderGuid)
            {
                return PaymosReverseVerificationResult.Fail($"Live historical external_id '{live.Order.ExternalId}' does not belong to order GUID {orderGuid:N}.", live);
            }
        }
        else if (!string.Equals(live.Order.ExternalId, order.ExpectedExternalOrderId, StringComparison.Ordinal))
        {
            return PaymosReverseVerificationResult.Fail($"Live external_id '{live.Order.ExternalId}' does not match expected '{order.ExpectedExternalOrderId}'.", live);
        }

        if (!string.Equals(live.Order.Currency, order.ExpectedCurrency, StringComparison.OrdinalIgnoreCase))
            return PaymosReverseVerificationResult.Fail($"Live currency '{live.Order.Currency}' does not match expected '{order.ExpectedCurrency}'.", live);

        if (!PaymosValidation.IsValidPositiveDecimalAmount(live.Order.Amount)
            || !decimal.TryParse(live.Order.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var liveAmount)
            || liveAmount != order.ExpectedAmount)
        {
            return PaymosReverseVerificationResult.Fail($"Live amount '{live.Order.Amount}' does not match expected {order.ExpectedAmount.ToString(CultureInfo.InvariantCulture)}.", live);
        }

        var liveStatus = live.Status.Trim().ToLowerInvariant();
        if (proposed.Action == PaymosOrderTransitionAction.MarkPaid)
        {
            if (liveStatus is not ("paid" or "paid_over"))
                return PaymosReverseVerificationResult.Fail($"Live invoice status is '{live.Status}', not paid/paid_over.", live);
        }
        else if (eventType == "invoice.paid_late")
        {
            if (live.PaidLateAt is null or <= 0)
                return PaymosReverseVerificationResult.Fail("Live invoice does not carry a paid_late_at timestamp.", live);
        }
        else if (eventType == "invoice.underpaid")
        {
            if (liveStatus != "underpaid")
                return PaymosReverseVerificationResult.Fail($"Live invoice status is '{live.Status}', expected 'underpaid'.", live);
        }

        return PaymosReverseVerificationResult.Ok(invoice: live);
    }

    public static async Task<PaymosReverseVerificationResult> VerifyRefundTransitionAsync(
        PaymosApiClient client,
        string eventType,
        PaymosOrderSnapshot order,
        PaymosOrderTransitionResult proposed,
        CancellationToken cancellationToken = default)
    {
        var withdrawalId = proposed.WithdrawalId;
        if (string.IsNullOrWhiteSpace(withdrawalId))
            return PaymosReverseVerificationResult.Fail("Missing withdrawal_id for refund reverse verification.");

        var liveRefund = await client.GetRefundAsync(withdrawalId, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(liveRefund.WithdrawalId, withdrawalId, StringComparison.Ordinal))
            return PaymosReverseVerificationResult.Fail($"Live withdrawal_id '{liveRefund.WithdrawalId}' does not match '{withdrawalId}'.", refund: liveRefund);

        if (!string.Equals(liveRefund.InvoiceId, order.ExpectedInvoiceId, StringComparison.Ordinal))
            return PaymosReverseVerificationResult.Fail($"Live refund invoice_id '{liveRefund.InvoiceId}' does not match expected '{order.ExpectedInvoiceId}'.", refund: liveRefund);

        if (!string.IsNullOrWhiteSpace(liveRefund.ProjectId)
            && !string.Equals(liveRefund.ProjectId, order.ExpectedProjectId, StringComparison.Ordinal))
        {
            return PaymosReverseVerificationResult.Fail($"Live refund project_id '{liveRefund.ProjectId}' does not match expected '{order.ExpectedProjectId}'.", refund: liveRefund);
        }

        if (liveRefund.IsTest != order.ExpectedIsTest)
            return PaymosReverseVerificationResult.Fail($"Live refund is_test={liveRefund.IsTest} does not match expected is_test={order.ExpectedIsTest}.", refund: liveRefund);

        // Also reverse-verify the parent invoice so project_id/environment/external_id are confirmed on-record.
        var liveInvoice = await client.GetInvoiceAsync(liveRefund.InvoiceId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(liveInvoice.ProjectId, order.ExpectedProjectId, StringComparison.Ordinal)
            || liveInvoice.IsTest != order.ExpectedIsTest
            || !string.Equals(liveInvoice.Order.ExternalId, order.ExpectedExternalOrderId, StringComparison.Ordinal))
        {
            return PaymosReverseVerificationResult.Fail("Live parent invoice for refund does not match order project/environment/external_id.", liveInvoice, liveRefund);
        }

        var liveStatus = liveRefund.Status.Trim().ToLowerInvariant();
        if (proposed.Action == PaymosOrderTransitionAction.MarkRefunded)
        {
            if (liveRefund.Mode != PaymosRefundMode.Full)
                return PaymosReverseVerificationResult.Fail($"Live refund mode is '{liveRefund.Mode}', not Full.", liveInvoice, liveRefund);

            if (liveStatus != "completed" || !liveRefund.IsFinal)
                return PaymosReverseVerificationResult.Fail($"Live refund status is '{liveRefund.Status}' (is_final={liveRefund.IsFinal}), not completed.", liveInvoice, liveRefund);
        }
        else if (eventType == "withdrawal.failed" && liveStatus != "failed")
        {
            return PaymosReverseVerificationResult.Fail($"Live refund status is '{liveRefund.Status}', expected 'failed'.", liveInvoice, liveRefund);
        }
        else if (eventType == "withdrawal.cancelled" && liveStatus != "cancelled")
        {
            return PaymosReverseVerificationResult.Fail($"Live refund status is '{liveRefund.Status}', expected 'cancelled'.", liveInvoice, liveRefund);
        }

        return PaymosReverseVerificationResult.Ok(liveInvoice, liveRefund);
    }
}
