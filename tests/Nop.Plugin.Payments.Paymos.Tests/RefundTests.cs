using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Domain.Payments;
using Nop.Services.Common;
using Nop.Services.Configuration;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Xunit;

namespace Nop.Plugin.Payments.Paymos.Tests;

public class RefundTests : PaymosStoreTest
{
    [Fact]
    public async Task Order_is_refunded_only_after_the_payout_is_final_and_repeated_clicks_make_one_refund()
    {
        await PayInFullAsync();

        var first = await RefundAsync();
        var second = await RefundAsync();

        Assert.False(first.Success);
        Assert.False(second.Success);
        var withdrawalId = Api.Refunds.Keys.Single();
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);

        var early = await DeliverAsync("withdrawal.completed", RefundData(withdrawalId));
        Assert.Equal("ReverseVerificationMismatch", early.Action);
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);

        Api.SetRefundStatus(withdrawalId, "completed");
        await DeliverAsync("withdrawal.completed", RefundData(withdrawalId));
        var order = await ReadOrderAsync();
        Assert.Equal(PaymentStatus.Refunded, order.PaymentStatus);
        Assert.Equal(OrderTotal, order.RefundedAmount);
    }

    [Fact]
    public async Task Refund_that_is_final_at_once_succeeds_at_once()
    {
        var invoiceId = await PayInFullAsync();
        Api.Calls.Clear();
        Api.NewRefundStatus = "completed";

        var result = await RefundAsync();

        Assert.True(result.Success);
        Assert.Equal(PaymentStatus.Refunded, result.NewPaymentStatus);
        Assert.Equal(new[] { $"GET /v1/invoices/{invoiceId}", "POST /v1/refunds" }, Api.Calls);
    }

    [Fact]
    public async Task Partial_refund_is_refused_before_anything_is_sent()
    {
        await PayInFullAsync();
        Api.Calls.Clear();

        var result = await RefundAsync(partial: true);

        Assert.False(result.Success);
        Assert.Empty(Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Fact]
    public async Task Lost_answer_does_not_lead_to_a_second_refund()
    {
        await PayInFullAsync();
        Api.BreakResponse = (call, _) => call == "POST /v1/refunds"
            ? throw new HttpRequestException("connection reset")
            : Task.FromResult<HttpResponseMessage?>(null);
        await Assert.ThrowsAsync<HttpRequestException>(() => RefundAsync());
        Assert.Single(Api.Refunds);

        Api.BreakResponse = null;
        await RefundAsync();

        Assert.Equal($"nop-refund-{OrderGuid:N}", Api.Refunds.Values.Single()["external_order_id"]!.GetValue<string>());
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Failed_refund_can_be_repeated_and_its_late_event_does_not_forget_the_new_one(string outcome)
    {
        await PayInFullAsync();
        await RefundAsync();
        var failed = Api.Refunds.Keys.Single();
        Api.SetRefundStatus(failed, outcome);

        await RefundAsync();
        await DeliverAsync($"withdrawal.{outcome}", RefundData(failed));
        await RefundAsync();

        Assert.Equal(2, Api.Refunds.Count);
        var retry = Api.Refunds.Single(r => r.Key != failed);
        Assert.Equal($"nop-refund-{OrderGuid:N}-r1", retry.Value["external_order_id"]!.GetValue<string>());

        Api.SetRefundStatus(retry.Key, "completed");
        await DeliverAsync("withdrawal.completed", RefundData(retry.Key));
        Assert.Equal(PaymentStatus.Refunded, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Failure_reported_by_the_webhook_lets_the_merchant_refund_again()
    {
        await PayInFullAsync();
        await RefundAsync();
        var failed = Api.Refunds.Keys.Single();
        Api.SetRefundStatus(failed, "failed");

        await DeliverAsync("withdrawal.failed", RefundData(failed));
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
        await RefundAsync();

        Assert.Equal(2, Api.Refunds.Count);
    }

    [Fact]
    public async Task Refund_started_in_the_Paymos_dashboard_refunds_the_order()
    {
        var invoiceId = await PayInFullAsync();
        var withdrawalId = Api.AddRefund(invoiceId, "dashboard-1", "completed");

        await DeliverAsync("withdrawal.completed", RefundData(withdrawalId));

        Assert.Equal(PaymentStatus.Refunded, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Return_of_an_overpayment_leaves_the_order_paid()
    {
        var invoiceId = await PayInFullAsync();
        var withdrawalId = Api.AddRefund(invoiceId, "dashboard-2", "completed", mode: "overpayment");

        await DeliverAsync("withdrawal.completed", RefundData(withdrawalId));

        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("overpayment refund"));
    }

    [Fact]
    public async Task Refund_of_an_order_that_is_being_processed_is_refused()
    {
        await PayInFullAsync();

        await WhileOrderIsLockedAsync(async () => Assert.False((await RefundAsync()).Success));

        Assert.Empty(Api.Refunds);
    }

    [Fact]
    public async Task Mismatched_or_negative_amount_is_refused_even_when_IsPartialRefund_is_false()
    {
        await PayInFullAsync();
        Api.Calls.Clear();

        decimal[] rejectedAmounts = [OrderTotal / 2, OrderTotal + 10m, -1m];
        foreach (var requestedAmount in rejectedAmounts)
        {
            var result = await RefundAsync(partial: false, amountToRefund: requestedAmount);
            Assert.False(result.Success);
        }

        Assert.Empty(Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Fact]
    public async Task Stored_environment_mismatch_is_refused_before_any_api_call()
    {
        await PayInFullAsync();

        var liveSettings = Settings();
        liveSettings.ApiKey = "pk_" + "live_" + "nop";
        liveSettings.ApiSecret = "sk_" + "live_" + "nop";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(liveSettings));
        Api.Calls.Clear();

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Empty(Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Fact]
    public async Task Legacy_order_without_OrderIsTestAttribute_still_refunds_when_live_invoice_matches()
    {
        var invoiceId = await PayInFullAsync();
        await InRequestAsync(async s =>
        {
            var order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId);
            var attrs = s.GetRequiredService<IGenericAttributeService>();
            await attrs.SaveAttributeAsync(order, PaymosDefaults.OrderIsTestAttribute, string.Empty);
            Assert.Null(await attrs.GetAttributeAsync<bool?>(order, PaymosDefaults.OrderIsTestAttribute));
        });
        Api.Calls.Clear();
        Api.NewRefundStatus = "completed";

        var result = await RefundAsync();

        Assert.True(result.Success);
        Assert.Equal(PaymentStatus.Refunded, result.NewPaymentStatus);
        Assert.Equal(new[] { $"GET /v1/invoices/{invoiceId}", "POST /v1/refunds" }, Api.Calls);
        Assert.Single(Api.Refunds);
    }

    [Fact]
    public async Task Legacy_order_without_OrderIsTestAttribute_is_refused_when_live_invoice_environment_mismatches()
    {
        var invoiceId = await PayInFullAsync();
        await InRequestAsync(async s =>
        {
            var order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId);
            var attrs = s.GetRequiredService<IGenericAttributeService>();
            await attrs.SaveAttributeAsync(order, PaymosDefaults.OrderIsTestAttribute, string.Empty);
        });
        Api.Invoices[invoiceId]["is_test"] = false;
        Api.Calls.Clear();

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Contains($"GET /v1/invoices/{invoiceId}", Api.Calls);
        Assert.DoesNotContain("POST /v1/refunds", Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Fact]
    public async Task Stored_project_id_mismatch_is_refused_before_any_api_call()
    {
        await PayInFullAsync();

        var otherProjectSettings = Settings();
        otherProjectSettings.ProjectId = "prj_other";
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(otherProjectSettings));
        Api.Calls.Clear();

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Empty(Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Theory]
    [InlineData("paid_over")]
    [InlineData("confirming")]
    [InlineData("expired")]
    [InlineData("underpaid")]
    public async Task Live_invoice_paid_over_or_non_paid_status_is_refused_before_creating_refund(string liveStatus)
    {
        var invoiceId = await PayInFullAsync();
        Api.SetInvoiceStatus(invoiceId, liveStatus);
        Api.Calls.Clear();

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Contains($"GET /v1/invoices/{invoiceId}", Api.Calls);
        Assert.DoesNotContain("POST /v1/refunds", Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Theory]
    [InlineData("prj_other")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Live_invoice_project_mismatch_or_missing_is_refused_before_creating_refund(string? liveProjectId)
    {
        var invoiceId = await PayInFullAsync();
        if (liveProjectId is null)
            Api.Invoices[invoiceId].Remove("project_id");
        else
            Api.Invoices[invoiceId]["project_id"] = liveProjectId;
        Api.Calls.Clear();

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Contains($"GET /v1/invoices/{invoiceId}", Api.Calls);
        Assert.DoesNotContain("POST /v1/refunds", Api.Calls);
        Assert.Empty(Api.Refunds);
    }

    [Theory]
    [InlineData(false, null, ProjectId)]
    [InlineData(true, "inv_foreign_other", ProjectId)]
    [InlineData(true, null, "prj_other")]
    public async Task Refund_response_with_mismatched_is_test_invoice_id_or_project_id_is_rejected(
        bool responseIsTest,
        string? overrideInvoiceId,
        string responseProjectId)
    {
        var invoiceId = await PayInFullAsync();
        Api.BreakResponse = (call, _) =>
        {
            if (call != "POST /v1/refunds")
                return Task.FromResult<HttpResponseMessage?>(null);

            var badRefund = new JsonObject
            {
                ["type"] = "refund",
                ["project_id"] = responseProjectId,
                ["withdrawal_id"] = "wdr_mismatched",
                ["invoice_id"] = overrideInvoiceId ?? invoiceId,
                ["mode"] = "full",
                ["external_order_id"] = $"nop-refund-{OrderGuid:N}",
                ["status"] = "completed",
                ["is_final"] = true,
                ["is_test"] = responseIsTest,
                ["amount"] = "99.50",
                ["currency"] = "USDT",
                ["network"] = "TRC20",
                ["destination_address"] = "TDestination",
                ["first_sender"] = "TDestination",
                ["created_at"] = 1_700_000_000,
            };

            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(badRefund.ToJsonString(), Encoding.UTF8, "application/json"),
            });
        };

        var result = await RefundAsync();

        Assert.False(result.Success);
        Assert.Equal(PaymentStatus.Paid, result.NewPaymentStatus);
        var savedWithdrawalId = await InRequestAsync(async s =>
        {
            var order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId);
            return await s.GetRequiredService<IGenericAttributeService>()
                .GetAttributeAsync<string>(order, PaymosDefaults.OrderRefundWithdrawalIdAttribute);
        });
        Assert.True(string.IsNullOrEmpty(savedWithdrawalId));
    }

    private Task<RefundPaymentResult> RefundAsync(bool partial = false, decimal? amountToRefund = null) => InRequestAsync(async s =>
        await Processor(s).RefundAsync(new RefundPaymentRequest
        {
            Order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId),
            AmountToRefund = amountToRefund ?? (partial ? OrderTotal / 2 : OrderTotal),
            IsPartialRefund = partial,
        }));
}
