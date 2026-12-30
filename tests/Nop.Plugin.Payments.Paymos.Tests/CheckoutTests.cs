using Microsoft.Extensions.DependencyInjection;
using Nop.Core;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Xunit;

namespace Nop.Plugin.Payments.Paymos.Tests;

public class CheckoutTests : PaymosStoreTest
{
    [Fact]
    public async Task First_payment_creates_an_invoice_for_the_order_total_and_sends_the_customer_to_it()
    {
        var url = await PayAsync();

        var (invoiceId, invoice) = Api.Invoices.Single();
        Assert.Equal($"https://checkout.paymos.io/i/{invoiceId}", url);
        Assert.Equal(ProjectId, invoice["project_id"]!.GetValue<string>());
        Assert.Equal("99.50", invoice["order"]!["amount"]!.GetValue<string>());
        Assert.Equal("USD", invoice["order"]!["currency"]!.GetValue<string>());
        Assert.Equal(ExternalOrderId, invoice["order"]!["external_id"]!.GetValue<string>());
        Assert.Equal(invoiceId, (await ReadOrderAsync()).AuthorizationTransactionId);
    }

    [Theory]
    [InlineData("awaiting_client")]
    [InlineData("awaiting_payment")]
    [InlineData("confirming")]
    public async Task Retry_returns_the_customer_to_the_open_invoice(string status)
    {
        var first = await PayAsync();
        Api.SetInvoiceStatus(Api.Invoices.Keys.Single(), status);

        Assert.Equal(first, await PayAsync());

        Assert.Single(Api.Invoices);
    }

    [Fact]
    public async Task Retry_after_expiry_creates_the_next_invoice_and_only_that_one_can_pay_the_order()
    {
        await PayAsync();
        var expired = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(expired, "expired");

        await PayAsync();

        var next = Api.Invoices.Keys.Single(id => id != expired);
        Assert.Equal($"{ExternalOrderId}-1", Api.Invoices[next]["order"]!["external_id"]!.GetValue<string>());

        Api.SetInvoiceStatus(expired, "paid");
        await DeliverAsync("invoice.paid", InvoiceData(expired));
        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);

        Api.SetInvoiceStatus(next, "paid");
        await DeliverAsync("invoice.paid", InvoiceData(next, externalOrderId: $"{ExternalOrderId}-1"));
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
    }

    [Fact]
    public async Task Changed_total_cancels_an_untouched_invoice_before_the_new_one_is_created()
    {
        await PayAsync();
        var old = Api.Invoices.Keys.Single();
        await ChangeOrderAsync(o => o.OrderTotal = 120m);

        await PayAsync();

        var next = Api.Invoices.Single(i => i.Key != old).Value;
        Assert.Equal("cancelled", Api.Invoices[old]["status"]!.GetValue<string>());
        Assert.Equal("120.00", next["order"]!["amount"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("awaiting_payment")]
    [InlineData("confirming")]
    [InlineData("underpaid_waiting")]
    [InlineData("underpaid")]
    public async Task Changed_total_never_replaces_an_invoice_that_may_already_hold_money(string status)
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, status);
        await ChangeOrderAsync(o => o.OrderTotal = 120m);

        await Assert.ThrowsAsync<NopException>(() => PayAsync());

        Assert.Single(Api.Invoices);
        Assert.Equal(status, Api.Invoices[invoiceId]["status"]!.GetValue<string>());
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("requires manual review"));
    }

    [Fact]
    public async Task Retry_of_an_invoice_that_is_already_paid_marks_the_order_paid_without_a_second_invoice()
    {
        await PayAsync();
        Api.SetInvoiceStatus(Api.Invoices.Keys.Single(), "paid");

        await PayAsync();

        Assert.Single(Api.Invoices);
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
        Assert.Equal(1, await TimesMarkedPaidAsync());
    }

    [Fact]
    public async Task Paid_invoice_with_another_total_does_not_mark_the_order_paid()
    {
        await PayAsync();
        Api.SetInvoiceStatus(Api.Invoices.Keys.Single(), "paid");
        await ChangeOrderAsync(o => o.OrderTotal = 120m);

        await PayAsync();

        Assert.Equal(PaymentStatus.Pending, (await ReadOrderAsync()).PaymentStatus);
        Assert.Contains(await ReadNotesAsync(), n => n.Contains("Manual review required"));
    }

    [Fact]
    public async Task Order_paid_by_the_webhook_while_the_retry_page_was_loading_is_not_paid_a_second_time()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();

        await InRequestAsync(async s =>
        {
            // nopCommerce loads the order first and keeps it for the rest of the request.
            var order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(OrderId);
            Api.SetInvoiceStatus(invoiceId, "paid");
            await DeliverAsync("invoice.paid", InvoiceData(invoiceId));

            await Processor(s).PostProcessPaymentAsync(new PostProcessPaymentRequest { Order = order });
        });

        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
        Assert.Equal(1, await TimesMarkedPaidAsync());
    }

    [Fact]
    public async Task Cancelled_order_gets_no_invoice()
    {
        await ChangeOrderAsync(o => o.OrderStatus = OrderStatus.Cancelled);

        await PayAsync();

        Assert.Empty(Api.Calls);
    }

    [Fact]
    public async Task Second_click_while_the_first_is_running_is_refused()
    {
        await WhileOrderIsLockedAsync(() => Assert.ThrowsAsync<NopException>(() => PayAsync()));

        Assert.Empty(Api.Calls);
    }

    [Fact]
    public async Task Customer_is_told_when_Paymos_does_not_answer_and_the_retry_uses_the_same_invoice()
    {
        Api.ClientTimeout = TimeSpan.FromMilliseconds(500);
        Api.BreakResponse = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        await Assert.ThrowsAsync<NopException>(() => PayAsync());

        Api.BreakResponse = null;
        Api.ClientTimeout = TimeSpan.FromSeconds(30);
        var url = await PayAsync();

        Assert.Equal($"https://checkout.paymos.io/i/{Api.Invoices.Keys.Single()}", url);
    }
}
