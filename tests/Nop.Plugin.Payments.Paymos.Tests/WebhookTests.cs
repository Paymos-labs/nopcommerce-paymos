using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Core.Domain.Stores;
using Nop.Services.Configuration;
using Nop.Services.Orders;
using Nop.Services.Stores;
using Xunit;

namespace Nop.Plugin.Payments.Paymos.Tests;

public class WebhookTests : PaymosStoreTest
{
    [Fact]
    public async Task Paid_invoice_marks_the_order_paid_once_even_when_the_event_is_delivered_twice()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        var first = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_same");
        var second = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_same");

        var order = await ReadOrderAsync();
        Assert.Equal(PaymentStatus.Paid, order.PaymentStatus);
        Assert.Equal(OrderStatus.Processing, order.OrderStatus);
        Assert.Equal("0xpaid", order.CaptureTransactionId);
        Assert.Equal(1, await TimesMarkedPaidAsync());
        Assert.Equal("MarkPaid", first.Action);
        Assert.Equal(200, second.Status);
        Assert.True(second.Body["duplicate"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unsigned_foreign_stale_or_doubled_signature_never_touches_the_order()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        var body = Envelope("invoice.paid", InvoiceData(invoiceId));
        string[][] rejected =
        [
            [],
            [Sign(body, "whsec_somebody_else")],
            [Sign(body, at: DateTimeOffset.UtcNow.AddMinutes(-6))],
            [Sign(body), Sign(body)],
        ];

        foreach (var signatures in rejected)
        {
            var reply = await DeliverAsync(body, signatures);
            Assert.Equal(401, reply.Status);
            Assert.Equal("invalid_signature", reply.Code);
        }

        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Order_stays_unpaid_until_the_Paymos_API_confirms_the_payment()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        var body = Envelope("invoice.paid", InvoiceData(invoiceId));

        var unconfirmed = await DeliverAsync(body, Sign(body));
        Assert.Equal("ReverseVerificationMismatch", unconfirmed.Action);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        Api.BreakResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.BadGateway));
        var unavailable = await DeliverAsync(body, Sign(body));
        Assert.Equal(503, unavailable.Status);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        // The same event is delivered again: neither attempt above may have used it up.
        Api.BreakResponse = null;
        Api.SetInvoiceStatus(invoiceId, "paid");
        await DeliverAsync(body, Sign(body));
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Event_for_an_invoice_the_order_is_not_bound_to_is_rejected()
    {
        await PayAsync();

        var reply = await DeliverAsync("invoice.paid", InvoiceData("inv_of_another_order"));

        Assert.Equal("RejectMismatch", reply.Action);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Paid_amount_that_differs_from_the_order_waits_for_a_manual_review()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        var reply = await DeliverAsync("invoice.paid", InvoiceData(invoiceId, amount: "9.95"));

        Assert.Equal("FlagManualReview", reply.Action);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("Amount mismatch"));
    }

    [Fact]
    public async Task Order_total_increase_after_invoice_creation_flags_manual_review_instead_of_settling_at_stale_attribute()
    {
        // D8-01: Invoice minted at original OrderTotal (e.g. $10); merchant later updates OrderTotal to $500.
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        await ChangeOrderAsync(o => o.OrderTotal = 500.00m);

        var reply = await DeliverAsync("invoice.paid", InvoiceData(invoiceId));

        Assert.Equal("FlagManualReview", reply.Action);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("Amount mismatch"));
    }

    [Fact]
    public async Task Payment_for_a_cancelled_order_waits_for_a_manual_review()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        await ChangeOrderAsync(o => o.OrderStatus = OrderStatus.Cancelled);

        var reply = await DeliverAsync("invoice.paid", InvoiceData(invoiceId));

        var order = await ReadOrderAsync();
        Assert.Equal("FlagManualReview", reply.Action);
        Assert.Equal(PaymentStatus.Pending, order.PaymentStatus);
        Assert.Equal(OrderStatus.Cancelled, order.OrderStatus);
    }

    [Fact]
    public async Task Event_that_arrives_too_early_is_asked_for_again()
    {
        var notBound = await DeliverAsync("invoice.paid", InvoiceData("inv_not_bound_yet"));
        var notPlaced = await DeliverAsync("invoice.paid", InvoiceData("inv_x", externalOrderId: $"nop-{Guid.NewGuid():N}"));
        var foreign = await DeliverAsync("invoice.paid", InvoiceData("inv_x", externalOrderId: "shop-42"));

        Assert.Equal((409, "invoice_binding_pending"), (notBound.Status, notBound.Code));
        Assert.Equal((409, "order_not_ready"), (notPlaced.Status, notPlaced.Code));
        Assert.Equal(200, foreign.Status);
        Assert.False(foreign.Body["matched"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Event_for_an_order_that_is_being_processed_is_asked_for_again()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        var body = Envelope("invoice.paid", InvoiceData(invoiceId));

        await WhileOrderIsLockedAsync(async () =>
        {
            var busy = await DeliverAsync(body, Sign(body));
            Assert.Equal((409, "order_busy"), (busy.Status, busy.Code));
            Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        });

        await DeliverAsync(body, Sign(body));
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Event_whose_processing_was_interrupted_is_asked_for_again()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        var body = Envelope("invoice.paid", InvoiceData(invoiceId));

        BrokenService = DispatchProxy.Create<IOrderProcessingService, InterruptedOrderProcessing>();
        var interrupted = await DeliverAsync(body, Sign(body));
        Assert.Equal((503, "processing_interrupted"), (interrupted.Status, interrupted.Code));
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        BrokenService = null;
        await DeliverAsync(body, Sign(body));
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Order_paid_with_another_method_is_left_alone()
    {
        var (id, guid) = await PlaceOrderAsync(paymentMethod: "Payments.CheckMoneyOrder");

        var reply = await DeliverAsync("invoice.paid", InvoiceData("inv_x", externalOrderId: $"nop-{guid:N}"));

        Assert.False(reply.Body["matched"]!.GetValue<bool>());
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync(id)).PaymentStatus);
    }

    [Fact]
    public async Task Secret_of_one_store_cannot_pay_an_order_of_another_store()
    {
        var storeId = await InRequestAsync(async s =>
        {
            var store = new Store { Name = "Second", Url = "https://second.example/", Hosts = "second.example", DisplayOrder = 9 };
            await s.GetRequiredService<IStoreService>().InsertStoreAsync(store);
            await s.GetRequiredService<ISettingService>().SaveSettingAsync(Settings("whsec_second_store"), store.Id);
            return store.Id;
        });
        var (id, guid) = await PlaceOrderAsync(storeId);
        await PayAsync(id);
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        var reply = await DeliverAsync("invoice.paid", InvoiceData(invoiceId, externalOrderId: $"nop-{guid:N}"));

        Assert.Equal((401, "invalid_signature"), (reply.Status, reply.Code));
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync(id)).PaymentStatus);
    }

    [Fact]
    public async Task Active_store_environment_switch_blocks_cross_env_webhooks_before_reverse_verification()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        // Switch store from Sandbox (pk_test_nop) to Live (pk_live_nop) after the Sandbox order was created.
        var liveSettings = Settings();
        liveSettings.ApiKey = "pk_" + "live_" + "nop";
        liveSettings.ApiSecret = "sk_" + "live_" + "nop";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(liveSettings));
        Api.Calls.Clear();

        // Both a Sandbox webhook (is_test=true) and a Live webhook (is_test=false) for the old Sandbox order MUST be blocked.
        var first = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_env_switch_1");
        Assert.Equal(200, first.Status);
        Assert.Equal("FlagManualReview", first.Action);
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        var notesAfterFirst = await ReadNotesAsync();
        Assert.Equal(1, notesAfterFirst.Count(n => n.Contains("environment mismatch")));

        // Same event_id is deduplicated; a distinct event_id with the same mismatch does not duplicate the manual-review note.
        var dup = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_env_switch_1");
        Assert.Equal(200, dup.Status);
        Assert.True(dup.Body["duplicate"]!.GetValue<bool>());

        var livePayload = InvoiceData(invoiceId);
        livePayload["is_test"] = false;
        var second = await DeliverAsync("invoice.paid", livePayload, "evt_env_switch_2");
        Assert.Equal(200, second.Status);
        Assert.Equal("FlagManualReview", second.Action);
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Equal(1, (await ReadNotesAsync()).Count(n => n.Contains("environment mismatch")));
    }

    [Fact]
    public async Task Empty_or_unprefixed_store_api_key_is_never_treated_as_live_environment()
    {
        // Create a Live order (storedIsTest = false) under pk_live_nop.
        var liveSettings = Settings();
        liveSettings.ApiKey = "pk_" + "live_" + "nop";
        liveSettings.ApiSecret = "sk_" + "live_" + "nop";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(liveSettings));
        Api.NextInvoiceIsTest = false;
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        // Clear ApiKey to empty string: PaymosValidation.IsTestApiKey("") is false, so controller MUST NOT treat it as live!
        var emptyKeySettings = Settings();
        emptyKeySettings.ApiKey = string.Empty;
        emptyKeySettings.ApiSecret = string.Empty;
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(emptyKeySettings));
        Api.Calls.Clear();

        var livePayload = InvoiceData(invoiceId);
        livePayload["is_test"] = false;

        var reply = await DeliverAsync("invoice.paid", livePayload, "evt_empty_apikey_1");
        Assert.Equal(200, reply.Status);
        Assert.Equal("FlagManualReview", reply.Action);
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("pk_test_/pk_live_"));

        var dup = await DeliverAsync("invoice.paid", livePayload, "evt_empty_apikey_1");
        Assert.Equal(200, dup.Status);
        Assert.True(dup.Body["duplicate"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Live_store_blocks_sandbox_or_missing_is_test_webhook_before_reverse_verification()
    {
        var liveSettings = Settings();
        liveSettings.ApiKey = "pk_" + "live_" + "nop";
        liveSettings.ApiSecret = "sk_" + "live_" + "nop";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(liveSettings));
        Api.NextInvoiceIsTest = false;
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        Api.Calls.Clear();

        // Sandbox webhook (is_test=true) targeting a Live order under Live ApiKey -> blocked before reverse verify.
        var sandboxPayload = InvoiceData(invoiceId);
        sandboxPayload["is_test"] = true;
        var sbxReply = await DeliverAsync("invoice.paid", sandboxPayload, "evt_sbx_in_live_1");
        Assert.Equal(200, sbxReply.Status);
        Assert.Equal("FlagManualReview", sbxReply.Action);
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        // Missing is_test -> also blocked before reverse verify.
        var missingIsTestPayload = InvoiceData(invoiceId);
        missingIsTestPayload.Remove("is_test");
        var missingReply = await DeliverAsync("invoice.paid", missingIsTestPayload, "evt_missing_istest_1");
        Assert.Equal(200, missingReply.Status);
        Assert.Equal("FlagManualReview", missingReply.Action);
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Non_transient_4xx_during_reverse_verification_flags_manual_review_and_commits_dedup(HttpStatusCode statusCode)
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        Api.Calls.Clear();
        Api.SimulateHttpError(statusCode, "non_transient_test");

        var first = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_4xx_perm");

        Assert.Equal(200, first.Status);
        Assert.Equal("FlagManualReview", first.Action);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains($"HTTP {(int)statusCode}") && n.Contains("Manual review required"));

        // Event is committed to dedup so Paymos redelivery does not trigger a retry storm or extra API call.
        Api.Calls.Clear();
        Api.ClearHttpError();
        var redelivered = await DeliverAsync("invoice.paid", InvoiceData(invoiceId), "evt_4xx_perm");
        Assert.Equal(200, redelivered.Status);
        Assert.True(redelivered.Body["duplicate"]!.GetValue<bool>());
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Transient_api_errors_during_reverse_verification_return_503_and_allow_retry(HttpStatusCode statusCode)
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        Api.SimulateHttpError(statusCode, "transient_test");

        var body = Envelope("invoice.paid", InvoiceData(invoiceId), "evt_transient_retry");
        var unavailable = await DeliverAsync(body, Sign(body));

        Assert.Equal((503, "reverse_verification_unavailable"), (unavailable.Status, unavailable.Code));
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        Api.ClearHttpError();
        var retried = await DeliverAsync(body, Sign(body));
        Assert.Equal(200, retried.Status);
        Assert.Equal("MarkPaid", retried.Action);
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Webhook_rejects_mismatched_explicit_whsec_prefix_and_accepts_matching_prefix()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");

        // 1. Sandbox ApiKey (pk_test_nop) + explicit whsec_live_* secret -> uniform 401 before any API call or order mutation.
        var sbxWithLiveWhsec = Settings("whsec_live_mismatched");
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(sbxWithLiveWhsec));
        Api.Calls.Clear();

        var body = Envelope("invoice.paid", InvoiceData(invoiceId), "evt_whsec_parity_1");
        var rejectedLiveSecret = await DeliverAsync(body, Sign(body, "whsec_live_mismatched"));
        Assert.Equal((401, "invalid_signature"), (rejectedLiveSecret.Status, rejectedLiveSecret.Code));
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        // 2. Live ApiKey (pk_live_nop) + explicit whsec_test_* secret -> uniform 401 before any API call or order mutation.
        var liveWithTestWhsec = Settings("whsec_test_mismatched");
        liveWithTestWhsec.ApiKey = "pk_" + "live_" + "nop";
        liveWithTestWhsec.ApiSecret = "sk_" + "live_" + "nop";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(liveWithTestWhsec));
        Api.Calls.Clear();

        var livePayload = InvoiceData(invoiceId);
        livePayload["is_test"] = false;
        var liveBody = Envelope("invoice.paid", livePayload, "evt_whsec_parity_2");
        var rejectedTestSecret = await DeliverAsync(liveBody, Sign(liveBody, "whsec_test_mismatched"));
        Assert.Equal((401, "invalid_signature"), (rejectedTestSecret.Status, rejectedTestSecret.Code));
        Assert.Empty(Api.Calls);
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        // 3. Sandbox ApiKey (pk_test_nop) + matching whsec_test_* secret -> accepted and marks order paid.
        var matchingSbxSettings = Settings("whsec_test_matching");
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(matchingSbxSettings));
        var accepted = await DeliverAsync(body, Sign(body, "whsec_test_matching"));
        Assert.Equal(200, accepted.Status);
        Assert.Equal("MarkPaid", accepted.Action);
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    public class InterruptedOrderProcessing : DispatchProxy
    {
        protected override object Invoke(MethodInfo? method, object?[]? arguments) => throw new OperationCanceledException();
    }
}
