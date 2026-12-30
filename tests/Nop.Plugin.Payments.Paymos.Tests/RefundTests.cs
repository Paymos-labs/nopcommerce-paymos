using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Domain.Payments;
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
        await PayInFullAsync();
        Api.NewRefundStatus = "completed";

        var result = await RefundAsync();

        Assert.True(result.Success);
        Assert.Equal(PaymentStatus.Refunded, result.NewPaymentStatus);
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
        Api.BreakResponse = (_, _) => throw new HttpRequestException("connection reset");
        await Assert.ThrowsAsync<HttpRequestException>(() => RefundAsync());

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

    private Task<RefundPaymentResult> RefundAsync(bool partial = false) => InRequestAsync(async s =>
        await Processor(s).RefundAsync(new RefundPaymentRequest
        {
            Order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId),
            AmountToRefund = partial ? OrderTotal / 2 : OrderTotal,
            IsPartialRefund = partial,
        }));
}
