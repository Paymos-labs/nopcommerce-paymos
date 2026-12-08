using System.Text.Json;
using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class OrderStateMapperTests
{
    private static PaymosOrderSnapshot PendingOrder() => new()
    {
        OrderId = 42,
        CurrentPaymentStatus = PaymosNopPaymentStatus.Pending,
        ExpectedAmount = 99.50m,
        ExpectedCurrency = "USD",
        ExpectedInvoiceId = "inv_42",
        ExpectedExternalOrderId = "nop-11111111111111111111111111111111",
        ExpectedProjectId = "prj_42",
        ExpectedIsTest = false,
        HistoricalInvoiceIds = new HashSet<string>(StringComparer.Ordinal) { "inv_42_old", "inv_42" },
    };

    private static PaymosWebhookEvent BuildEvent(string eventType, string dataJson)
    {
        using var doc = JsonDocument.Parse(dataJson);
        return new PaymosWebhookEvent
        {
            EventId = "evt_test_1",
            EventType = eventType,
            Version = 1,
            OccurredAt = 1700000000L,
            Data = doc.RootElement.Clone(),
        };
    }

    [Theory]
    [InlineData("invoice.paid")]
    [InlineData("invoice.paid_over")]
    public void CanonicalPaidEvents_TransitionPendingOrderToPaid(string eventType)
    {
        var evt = BuildEvent(eventType, """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "status": "paid",
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" },
              "payment": { "currency": "USDT", "network": "TRC20", "transfers": [{ "tx_hash": "0xabc123", "status": "confirmed" }] }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, PendingOrder());

        Assert.Equal(PaymosOrderTransitionAction.MarkPaid, result.Action);
        Assert.Equal("inv_42", result.InvoiceId);
        Assert.Equal("0xabc123", result.TxHash);
    }

    [Theory]
    [InlineData("invoice.overpaid")]
    [InlineData("invoice.partially_paid")]
    [InlineData("invoice.failed")]
    [InlineData("refund.completed")]
    public void NonCanonicalEventAliases_AreDroppedAsNoOp(string aliasEventType)
    {
        var evt = BuildEvent(aliasEventType, """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, PendingOrder());
        Assert.Equal(PaymosOrderTransitionAction.NoOp, result.Action);
    }

    [Fact]
    public void DuplicatePaidEvent_IsIdempotentAndNeverDoubleMarksPaid()
    {
        var paidOrder = PendingOrder() with { CurrentPaymentStatus = PaymosNopPaymentStatus.Paid };
        var evt = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, paidOrder);
        Assert.Equal(PaymosOrderTransitionAction.NoOp, result.Action);
    }

    [Fact]
    public void UnderpaidWaitingEvent_AddsNoteAndKeepsOrderPending()
    {
        var evt = BuildEvent("invoice.underpaid_waiting", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" },
              "payment": { "currency": "USDT", "remaining": "25.00" }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, PendingOrder());
        Assert.Equal(PaymosOrderTransitionAction.AddNoteOnly, result.Action);
        Assert.Contains("25.00 USDT", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void InvoiceUnderpaid_FlagsManualReviewWithPaidExpectedRemainingNeverCancels()
    {
        var evt = BuildEvent("invoice.underpaid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" },
              "payment": { "currency": "USDT", "paid": "70.00", "expected": "99.50", "remaining": "29.50" }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, PendingOrder());
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, result.Action);
        Assert.Contains("paid=70.00", result.Note, StringComparison.Ordinal);
        Assert.Contains("expected=99.50", result.Note, StringComparison.Ordinal);
        Assert.Contains("remaining=29.50", result.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("invoice.expired")]
    [InlineData("invoice.cancelled")]
    public void ExpiredAndCancelledEvents_AddNoteOnlyLeavingOrderPendingForRetry(string eventType)
    {
        var evt = BuildEvent(eventType, """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);

        var result = PaymosOrderStateMapper.Evaluate(evt, PendingOrder());
        Assert.Equal(PaymosOrderTransitionAction.AddNoteOnly, result.Action);

        var paidOrder = PendingOrder() with { CurrentPaymentStatus = PaymosNopPaymentStatus.Paid };
        Assert.Equal(PaymosOrderTransitionAction.NoOp, PaymosOrderStateMapper.Evaluate(evt, paidOrder).Action);
    }

    [Fact]
    public void CanonicalRefundWithdrawals_EnforceStrictFullModeAndHandleFailuresAndRewinds()
    {
        var paidOrder = PendingOrder() with { CurrentPaymentStatus = PaymosNopPaymentStatus.Paid };

        // Full mode -> MarkRefunded.
        var fullRefund = BuildEvent("withdrawal.completed", """
            {
              "withdrawal_id": "wdr_99",
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "type": "refund",
              "mode": "full",
              "amount": "99.50",
              "currency": "USDT"
            }
            """);
        var resFull = PaymosOrderStateMapper.Evaluate(fullRefund, paidOrder);
        Assert.Equal(PaymosOrderTransitionAction.MarkRefunded, resFull.Action);
        Assert.Equal("wdr_99", resFull.WithdrawalId);

        // Overpayment mode -> AddNoteOnly (order remains Paid).
        var overpayRefund = BuildEvent("withdrawal.completed", """
            {
              "withdrawal_id": "wdr_100",
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "type": "refund",
              "mode": "overpayment",
              "amount": "5.00",
              "currency": "USDT"
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.AddNoteOnly, PaymosOrderStateMapper.Evaluate(overpayRefund, paidOrder).Action);

        // Missing or null mode -> NEVER MarkRefunded; FlagManualReview!
        var missingModeRefund = BuildEvent("withdrawal.completed", """
            {
              "withdrawal_id": "wdr_101",
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "type": "refund",
              "amount": "99.50",
              "currency": "USDT"
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, PaymosOrderStateMapper.Evaluate(missingModeRefund, paidOrder).Action);

        // withdrawal.failed & withdrawal.cancelled -> FlagManualReview; IsRefundFailure ONLY when mode == "full" (MEDIUM-1).
        foreach (var failType in new[] { "withdrawal.failed", "withdrawal.cancelled" })
        {
            var fullFailEvt = BuildEvent(failType, """
                {
                  "withdrawal_id": "wdr_102",
                  "invoice_id": "inv_42",
                  "project_id": "prj_42",
                  "is_test": false,
                  "type": "refund",
                  "mode": "full",
                  "amount": "99.50",
                  "currency": "USDT"
                }
                """);
            var failRes = PaymosOrderStateMapper.Evaluate(fullFailEvt, paidOrder);
            Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, failRes.Action);
            Assert.True(failRes.IsRefundFailure);
            Assert.Equal("wdr_102", failRes.WithdrawalId);

            // Failed overpayment refund must NOT set IsRefundFailure = true.
            var overpayFailEvt = BuildEvent(failType, """
                {
                  "withdrawal_id": "wdr_103",
                  "invoice_id": "inv_42",
                  "project_id": "prj_42",
                  "is_test": false,
                  "type": "refund",
                  "mode": "overpayment",
                  "amount": "5.00",
                  "currency": "USDT"
                }
                """);
            var overpayFailRes = PaymosOrderStateMapper.Evaluate(overpayFailEvt, paidOrder);
            Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, overpayFailRes.Action);
            Assert.False(overpayFailRes.IsRefundFailure);

            // Failed unknown/missing-mode refund must NOT set IsRefundFailure = true.
            var unknownModeFailEvt = BuildEvent(failType, """
                {
                  "withdrawal_id": "wdr_104",
                  "invoice_id": "inv_42",
                  "project_id": "prj_42",
                  "is_test": false,
                  "type": "refund",
                  "amount": "5.00",
                  "currency": "USDT"
                }
                """);
            var unknownModeFailRes = PaymosOrderStateMapper.Evaluate(unknownModeFailEvt, paidOrder);
            Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, unknownModeFailRes.Action);
            Assert.False(unknownModeFailRes.IsRefundFailure);
        }

        // withdrawal.completion_rewound -> FlagManualReview (not failure, chain reorg warning).
        var rewoundEvt = BuildEvent("withdrawal.completion_rewound", """
            {
              "withdrawal_id": "wdr_99",
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "type": "refund",
              "mode": "full",
              "amount": "99.50",
              "currency": "USDT"
            }
            """);
        var rewoundRes = PaymosOrderStateMapper.Evaluate(rewoundEvt, paidOrder);
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, rewoundRes.Action);
        Assert.False(rewoundRes.IsRefundFailure);
        Assert.Contains("completion_rewound", rewoundRes.Note, StringComparison.Ordinal);

        // Duplicate completed full refund on already Refunded order -> NoOp.
        var refundedOrder = paidOrder with { CurrentPaymentStatus = PaymosNopPaymentStatus.Refunded };
        Assert.Equal(PaymosOrderTransitionAction.NoOp, PaymosOrderStateMapper.Evaluate(fullRefund, refundedOrder).Action);
    }

    [Fact]
    public void IsolationAndNullGuards_RejectMissingOrMismatchedProjectEnvInvoiceOrExternalId()
    {
        // Missing project_id -> RejectMismatch.
        var missingProject = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(missingProject, PendingOrder()).Action);

        // Wrong project_id -> RejectMismatch.
        var wrongProject = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_OTHER",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(wrongProject, PendingOrder()).Action);

        // Sandbox event targeting Production order (is_test mismatch) -> RejectMismatch!
        var sandboxOnProd = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": true,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(sandboxOnProd, PendingOrder()).Action);

        // Missing is_test -> RejectMismatch!
        var missingIsTest = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(missingIsTest, PendingOrder()).Action);

        // Missing invoice_id in event OR empty ExpectedInvoiceId on order -> RejectMismatch (H1: no null bypass!).
        var missingInvoiceId = BuildEvent("invoice.paid", """
            {
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(missingInvoiceId, PendingOrder()).Action);

        var unboundOrder = PendingOrder() with { ExpectedInvoiceId = "" };
        var validEvt = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.RejectMismatch, PaymosOrderStateMapper.Evaluate(validEvt, unboundOrder).Action);

        // Amount / currency mismatches -> FlagManualReview.
        var wrongAmount = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "10.00", "currency": "USD" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, PaymosOrderStateMapper.Evaluate(wrongAmount, PendingOrder()).Action);

        var wrongCurrency = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "EUR" }
            }
            """);
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, PaymosOrderStateMapper.Evaluate(wrongCurrency, PendingOrder()).Action);
    }

    [Fact]
    public void LatePaymentEvent_DistinguishesPaidOrdersAndSupportsHistoricalInvoices()
    {
        // Historical expired invoice on an unpaid/cancelled order.
        var cancelledOrder = PendingOrder() with { IsOrderCancelled = true };
        var historicalLate = BuildEvent("invoice.paid_late", """
            {
              "invoice_id": "inv_42_old",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);

        var unpaidRes = PaymosOrderStateMapper.Evaluate(historicalLate, cancelledOrder);
        Assert.Equal(PaymosOrderTransitionAction.AddNoteOnly, unpaidRes.Action);
        Assert.True(unpaidRes.IsHistoricalLatePayment);
        Assert.Contains("fulfill manually", unpaidRes.Note, StringComparison.OrdinalIgnoreCase);

        // Already-paid order receiving late payment on older invoice -> distinct duplicate/refund warning (L2).
        var paidOrder = PendingOrder() with { CurrentPaymentStatus = PaymosNopPaymentStatus.Paid };
        var paidRes = PaymosOrderStateMapper.Evaluate(historicalLate, paidOrder);
        Assert.Equal(PaymosOrderTransitionAction.AddNoteOnly, paidRes.Action);
        Assert.Contains("already Paid", paidRes.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("fulfill manually", paidRes.Note, StringComparison.OrdinalIgnoreCase);
    }
}
