using System.Net;
using System.Text;
using System.Text.Json;
using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class ReverseVerificationAndOrderHelpersTests
{
    private static readonly Guid OrderGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task ReverseVerifier_VerifiesLivePaidInvoiceAndRejectsSpoofedOrStaleInvoices()
    {
        var order = new PaymosOrderSnapshot
        {
            OrderId = 42,
            CurrentPaymentStatus = PaymosNopPaymentStatus.Pending,
            ExpectedAmount = 99.50m,
            ExpectedCurrency = "USD",
            ExpectedInvoiceId = "inv_42",
            ExpectedExternalOrderId = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid),
            ExpectedProjectId = "prj_42",
            ExpectedIsTest = false,
        };

        var evt = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "99.50", "currency": "USD" }
            }
            """);
        var transition = PaymosOrderStateMapper.Evaluate(evt, order);
        Assert.True(PaymosReverseVerifier.RequiresReverseVerification(evt, transition));

        // 1. Live invoice matches -> Verified = true.
        var okHandler = new StaticResponseHandler();
        okHandler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_42","project_id":"prj_42","status":"paid","is_final":true,"is_test":false,"payment_url":"https://checkout.paymos.io/i/inv_42","order":{"external_id":"nop-11111111111111111111111111111111","amount":"99.50","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var okClient = CreateClient(okHandler);
        var okRes = await PaymosReverseVerifier.VerifyAsync(okClient, evt, order, transition, OrderGuid);
        Assert.True(okRes.Verified);
        Assert.Equal("GET /v1/invoices/inv_42", okHandler.Paths.Single());

        // 2. Live invoice still confirming -> Verified = false.
        var staleHandler = new StaticResponseHandler();
        staleHandler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_42","project_id":"prj_42","status":"confirming","is_final":false,"is_test":false,"payment_url":"https://checkout.paymos.io/i/inv_42","order":{"external_id":"nop-11111111111111111111111111111111","amount":"99.50","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var staleClient = CreateClient(staleHandler);
        var staleRes = await PaymosReverseVerifier.VerifyAsync(staleClient, evt, order, transition, OrderGuid);
        Assert.False(staleRes.Verified);
        Assert.Contains("confirming", staleRes.MismatchReason, StringComparison.Ordinal);

        // 3. Live invoice has wrong is_test (sandbox) -> Verified = false.
        var testHandler = new StaticResponseHandler();
        testHandler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_42","project_id":"prj_42","status":"paid","is_final":true,"is_test":true,"payment_url":"https://checkout.paymos.io/i/inv_42","order":{"external_id":"nop-11111111111111111111111111111111","amount":"99.50","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var testClient = CreateClient(testHandler);
        var testRes = await PaymosReverseVerifier.VerifyAsync(testClient, evt, order, transition, OrderGuid);
        Assert.False(testRes.Verified);
        Assert.Contains("is_test", testRes.MismatchReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReverseVerifier_VerifiesLiveFullRefundAndParentInvoiceAndRejectsOverpaymentOrPending()
    {
        var paidOrder = new PaymosOrderSnapshot
        {
            OrderId = 42,
            CurrentPaymentStatus = PaymosNopPaymentStatus.Paid,
            ExpectedAmount = 99.50m,
            ExpectedCurrency = "USD",
            ExpectedInvoiceId = "inv_42",
            ExpectedExternalOrderId = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid),
            ExpectedProjectId = "prj_42",
            ExpectedIsTest = false,
        };

        var refundEvt = BuildEvent("withdrawal.completed", """
            {
              "withdrawal_id": "wdr_77",
              "invoice_id": "inv_42",
              "project_id": "prj_42",
              "is_test": false,
              "type": "refund",
              "mode": "full",
              "amount": "99.50",
              "currency": "USDT"
            }
            """);
        var transition = PaymosOrderStateMapper.Evaluate(refundEvt, paidOrder);
        Assert.Equal(PaymosOrderTransitionAction.MarkRefunded, transition.Action);

        // 1. Live full completed refund + matching parent invoice -> Verified = true.
        var okHandler = new StaticResponseHandler();
        okHandler.Enqueue(HttpStatusCode.OK, """
            {"type":"refund","project_id":"prj_42","withdrawal_id":"wdr_77","invoice_id":"inv_42","mode":"full","external_order_id":"dashboard-ref-1","status":"completed","is_final":true,"is_test":false,"amount":"99.50","currency":"USDT","network":"TRC20","destination_address":"T1","first_sender":"T1","created_at":1700000000,"completed_at":1700000010}
            """);
        okHandler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_42","project_id":"prj_42","status":"paid","is_final":true,"is_test":false,"payment_url":"https://checkout.paymos.io/i/inv_42","order":{"external_id":"nop-11111111111111111111111111111111","amount":"99.50","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var okClient = CreateClient(okHandler);
        var okRes = await PaymosReverseVerifier.VerifyAsync(okClient, refundEvt, paidOrder, transition, OrderGuid);
        Assert.True(okRes.Verified);
        Assert.Equal(new[] { "GET /v1/refunds/wdr_77", "GET /v1/invoices/inv_42" }, okHandler.Paths);

        // 2. Live refund is actually overpayment mode -> Verified = false!
        var overpayHandler = new StaticResponseHandler();
        overpayHandler.Enqueue(HttpStatusCode.OK, """
            {"type":"refund","project_id":"prj_42","withdrawal_id":"wdr_77","invoice_id":"inv_42","mode":"overpayment","external_order_id":"dashboard-ref-1","status":"completed","is_final":true,"is_test":false,"amount":"5.00","currency":"USDT","network":"TRC20","destination_address":"T1","first_sender":"T1","created_at":1700000000,"completed_at":1700000010}
            """);
        overpayHandler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_42","project_id":"prj_42","status":"paid","is_final":true,"is_test":false,"payment_url":"https://checkout.paymos.io/i/inv_42","order":{"external_id":"nop-11111111111111111111111111111111","amount":"99.50","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var overpayClient = CreateClient(overpayHandler);
        var overpayRes = await PaymosReverseVerifier.VerifyAsync(overpayClient, refundEvt, paidOrder, transition, OrderGuid);
        Assert.False(overpayRes.Verified);
        Assert.Contains("Overpayment", overpayRes.MismatchReason, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluateInvoiceReuse_ProtectsAddressBearingInvoicesAndSupportsGenerationalRetry()
    {
        PaymosInvoice MakeInvoice(string status, string amount = "99.50", string currency = "USD") => new()
        {
            InvoiceId = "inv_1",
            ProjectId = "prj_42",
            Status = status,
            IsFinal = status is "paid" or "paid_over" or "expired" or "cancelled" or "underpaid",
            IsTest = false,
            PaymentUrl = "https://checkout.paymos.io/i/inv_1",
            Order = new PaymosInvoiceOrder
            {
                ExternalId = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid),
                Amount = amount,
                Currency = currency,
            },
            CreatedAt = 1700000000,
            UpdatedAt = 1700000000,
        };

        // Open matching invoices reuse URL.
        Assert.Equal(PaymosInvoiceReuseDecision.ReuseExistingUrl,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("awaiting_client"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.ReuseExistingUrl,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("awaiting_payment"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.ReuseExistingUrl,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("confirming"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.ReuseExistingUrl,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("underpaid_waiting"), 99.50m, "USD", "prj_42", false));

        // Stale awaiting_client cancels and mints next; stale address-bearing NEVER cancels!
        Assert.Equal(PaymosInvoiceReuseDecision.CancelAwaitingClientAndMintNext,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("awaiting_client", amount: "80.00"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.CannotReplaceManualReview,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("awaiting_payment", amount: "80.00"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.CannotReplaceManualReview,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("confirming", amount: "80.00"), 99.50m, "USD", "prj_42", false));

        // Already settled -> ReconcileAlreadyPaid.
        Assert.Equal(PaymosInvoiceReuseDecision.ReconcileAlreadyPaid,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("paid"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.ReconcileAlreadyPaid,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("paid_over"), 99.50m, "USD", "prj_42", false));

        // Terminal unpaid without partial credits -> MintNextGeneration.
        Assert.Equal(PaymosInvoiceReuseDecision.MintNextGeneration,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("expired"), 99.50m, "USD", "prj_42", false));
        Assert.Equal(PaymosInvoiceReuseDecision.MintNextGeneration,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("cancelled"), 99.50m, "USD", "prj_42", false));

        // HIGH-1: Underpaid closed invoices already credited partial funds; never auto-mint replacement invoice!
        Assert.Equal(PaymosInvoiceReuseDecision.CannotReplaceManualReview,
            PaymosOrderHelpers.EvaluateInvoiceReuse(MakeInvoice("underpaid"), 99.50m, "USD", "prj_42", false));

        // NEW-MEDIUM-1: Late-paid expired/cancelled invoices carry paid_late_at; never mint a replacement invoice!
        var lateExpired = MakeInvoice("expired") with { PaidLateAt = 1700007200L };
        Assert.Equal(PaymosInvoiceReuseDecision.CannotReplaceManualReview,
            PaymosOrderHelpers.EvaluateInvoiceReuse(lateExpired, 99.50m, "USD", "prj_42", false));
        var lateCancelled = MakeInvoice("cancelled") with { PaidLateAt = 1700007200L };
        Assert.Equal(PaymosInvoiceReuseDecision.CannotReplaceManualReview,
            PaymosOrderHelpers.EvaluateInvoiceReuse(lateCancelled, 99.50m, "USD", "prj_42", false));
    }

    [Fact]
    public async Task D8_01_UpdatedLiveOrderTotal_FlagsManualReviewAndRejectsStaleInvoiceSettlement()
    {
        // Order originally minted a $10 invoice, then live order.OrderTotal was updated to $500.
        var updatedOrderSnapshot = new PaymosOrderSnapshot
        {
            OrderId = 42,
            CurrentPaymentStatus = PaymosNopPaymentStatus.Pending,
            ExpectedAmount = 500.00m,
            ExpectedCurrency = "USD",
            ExpectedInvoiceId = "inv_stale_10",
            ExpectedExternalOrderId = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid),
            ExpectedProjectId = "prj_42",
            ExpectedIsTest = false,
        };

        var stalePaidEvt = BuildEvent("invoice.paid", """
            {
              "invoice_id": "inv_stale_10",
              "project_id": "prj_42",
              "is_test": false,
              "order": { "external_id": "nop-11111111111111111111111111111111", "amount": "10.00", "currency": "USD" }
            }
            """);

        var transition = PaymosOrderStateMapper.Evaluate(stalePaidEvt, updatedOrderSnapshot);
        Assert.Equal(PaymosOrderTransitionAction.FlagManualReview, transition.Action);
        Assert.Contains("Amount mismatch", transition.Note, StringComparison.OrdinalIgnoreCase);

        // Even if reverse-verifier runs with a forged MarkPaid transition against a $10 live invoice, it MUST reject.
        var handler = new StaticResponseHandler();
        handler.Enqueue(HttpStatusCode.OK, """
            {"invoice_id":"inv_stale_10","project_id":"prj_42","status":"paid","is_final":true,"is_test":false,"payment_url":"https://checkout.paymos.io/i/inv_stale_10","order":{"external_id":"nop-11111111111111111111111111111111","amount":"10.00","currency":"USD"},"created_at":1700000000,"updated_at":1700000001}
            """);
        using var client = CreateClient(handler);
        var forcedPaidTransition = new PaymosOrderTransitionResult
        {
            Action = PaymosOrderTransitionAction.MarkPaid,
            InvoiceId = "inv_stale_10",
            Note = "forced",
        };
        var rv = await PaymosReverseVerifier.VerifyAsync(client, stalePaidEvt, updatedOrderSnapshot, forcedPaidTransition, OrderGuid);
        Assert.False(rv.Verified);
        Assert.Contains("amount", rv.MismatchReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenerationalOrderAndRefundIdsAndBoundedLists_RoundTripDeterministically()
    {
        var order0 = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid, 0);
        var order1 = PaymosOrderHelpers.BuildExternalOrderId(OrderGuid, 1);
        var refund0 = PaymosOrderHelpers.BuildRefundExternalOrderId(OrderGuid, 0);
        var refund2 = PaymosOrderHelpers.BuildRefundExternalOrderId(OrderGuid, 2);

        Assert.Equal("nop-11111111111111111111111111111111", order0);
        Assert.Equal("nop-11111111111111111111111111111111-1", order1);
        Assert.Equal("nop-refund-11111111111111111111111111111111", refund0);
        Assert.Equal("nop-refund-11111111111111111111111111111111-r2", refund2);

        foreach (var id in new[] { order0, order1, refund0, refund2 })
        {
            Assert.True(PaymosOrderHelpers.TryExtractOrderGuid(id, out var parsed, out var isNop));
            Assert.True(isNop);
            Assert.Equal(OrderGuid, parsed);
        }

        // Dashboard-initiated external order ID is NOT flagged as nop format.
        Assert.False(PaymosOrderHelpers.TryExtractOrderGuid("dashboard-refund-abc", out _, out var isDashNop));
        Assert.False(isDashNop);

        // Bounded processed event IDs cap cleanly at maxEntries.
        var list = "";
        for (var i = 1; i <= 60; i++)
            list = PaymosOrderHelpers.AppendBoundedToken(list, $"evt_{i}", 50);

        var set = PaymosOrderHelpers.ParseBoundedTokenList(list);
        Assert.Equal(50, set.Count);
        Assert.DoesNotContain("evt_1", set);
        Assert.Contains("evt_11", set);
        Assert.Contains("evt_60", set);
    }

    private static PaymosWebhookEvent BuildEvent(string eventType, string dataJson)
    {
        using var doc = JsonDocument.Parse(dataJson);
        return new PaymosWebhookEvent
        {
            EventId = "evt_rv_1",
            EventType = eventType,
            Version = 1,
            OccurredAt = 1700000000L,
            Data = doc.RootElement.Clone(),
        };
    }

    private static PaymosApiClient CreateClient(StaticResponseHandler handler) =>
        new("pk_test_key", "sk_test_secret", "https://api.paymos.io", handler: handler, maxRetries: 0, baseDelay: TimeSpan.Zero);

    private sealed class StaticResponseHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
        public List<string> Paths { get; } = [];

        public void Enqueue(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add($"{request.Method.Method} {request.RequestUri!.PathAndQuery}");
            var (status, body) = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
