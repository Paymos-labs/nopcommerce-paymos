using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Caching;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Core.Domain.Shipping;
using Nop.Plugin.Payments.Paymos.Controllers;
using Nop.Services.Configuration;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Nop.Tests;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Nop.Plugin.Payments.Paymos.Tests;

/// <summary>
/// A real nopCommerce store: nopCommerce's own test container, SQLite database and sample data. Orders are read back
/// from that database, so a test sees the status a merchant would see. Only the Paymos API is replaced.
/// </summary>
public abstract class PaymosStoreTest : BaseNopTest, IAsyncLifetime
{
    protected const string WebhookSecret = "whsec_main_store";
    protected const string ProjectId = "prj_nop";
    protected const decimal OrderTotal = 99.50m;

    protected PaymosApiStub Api { get; } = new();

    /// <summary>Replaces one nopCommerce service of the webhook controller, for a store that breaks half way.</summary>
    protected object? BrokenService { get; set; }

    protected int OrderId { get; private set; }

    protected Guid OrderGuid { get; private set; }

    protected string ExternalOrderId => $"nop-{OrderGuid:N}";

    public async Task InitializeAsync()
    {
        await InRequestAsync(s => s.GetRequiredService<ISettingService>().SaveSettingAsync(Settings()));
        (OrderId, OrderGuid) = await PlaceOrderAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    protected static PaymosPaymentSettings Settings(string webhookSecret = WebhookSecret) => new()
    {
        ApiKey = "pk_test_nop",
        ApiSecret = "sk_test_nop",
        WebhookSecret = webhookSecret,
        ProjectId = ProjectId,
        BaseUrl = "https://api.paymos.io",
        WebhookToleranceSeconds = 300,
    };

    /// <summary>Runs as one HTTP request: its own service scope, therefore its own nopCommerce per-request cache.</summary>
    protected async Task<T> InRequestAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        var httpContext = ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var outerRequest = httpContext.RequestServices;
        await using var scope = ServiceProvider.CreateAsyncScope();
        httpContext.RequestServices = scope.ServiceProvider;
        try
        {
            return await action(scope.ServiceProvider);
        }
        finally
        {
            httpContext.RequestServices = outerRequest;
        }
    }

    protected Task InRequestAsync(Func<IServiceProvider, Task> action) =>
        InRequestAsync(async s =>
        {
            await action(s);
            return true;
        });

    protected Task<(int Id, Guid Guid)> PlaceOrderAsync(int? storeId = null, string paymentMethod = PaymosDefaults.SystemName) =>
        InRequestAsync(async s =>
        {
            var orders = s.GetRequiredService<IOrderService>();
            var sample = await orders.GetOrderByIdAsync(1);
            var product = (await orders.GetOrderItemsAsync(sample.Id))[0];
            var order = new Order
            {
                OrderGuid = Guid.NewGuid(),
                StoreId = storeId ?? sample.StoreId,
                CustomerId = sample.CustomerId,
                BillingAddressId = sample.BillingAddressId,
                CustomerLanguageId = sample.CustomerLanguageId,
                CustomerCurrencyCode = "USD",
                CurrencyRate = 1m,
                OrderTotal = OrderTotal,
                OrderStatus = OrderStatus.Pending,
                PaymentStatus = PaymentStatus.Pending,
                ShippingStatus = ShippingStatus.NotYetShipped,
                PaymentMethodSystemName = paymentMethod,
                CustomOrderNumber = string.Empty,
                CreatedOnUtc = DateTime.UtcNow.AddMinutes(-5),
            };
            await orders.InsertOrderAsync(order);
            await orders.InsertOrderItemAsync(new OrderItem
            {
                OrderItemGuid = Guid.NewGuid(),
                OrderId = order.Id,
                ProductId = product.ProductId,
                Quantity = 1,
                UnitPriceInclTax = OrderTotal,
                UnitPriceExclTax = OrderTotal,
                PriceInclTax = OrderTotal,
                PriceExclTax = OrderTotal,
            });
            return (order.Id, order.OrderGuid);
        });

    protected Task<Order> ReadOrderAsync(int? orderId = null) =>
        InRequestAsync(s => s.GetRequiredService<IOrderService>().GetOrderByIdAsync(orderId ?? OrderId));

    protected Task ChangeOrderAsync(Action<Order> change) => InRequestAsync(async s =>
    {
        var orders = s.GetRequiredService<IOrderService>();
        var order = await orders.GetOrderByIdAsync(OrderId);
        change(order);
        await orders.UpdateOrderAsync(order);
    });

    protected async Task<IReadOnlyList<string>> ReadNotesAsync(int? orderId = null)
    {
        var notes = await InRequestAsync(s => s.GetRequiredService<IOrderService>().GetOrderNotesByOrderIdAsync(orderId ?? OrderId));
        return notes.Select(n => n.Note).ToList();
    }

    /// <summary>nopCommerce writes this note, and mails the customer, each time it marks an order as paid.</summary>
    protected async Task<int> TimesMarkedPaidAsync() =>
        (await ReadNotesAsync()).Count(n => n == "Order has been marked as paid");

    protected PaymosPaymentProcessor Processor(IServiceProvider request) =>
        ActivatorUtilities.CreateInstance<PaymosPaymentProcessor>(request, Api);

    /// <summary>The customer presses "confirm" or "retry payment". Returns where the browser is sent.</summary>
    protected Task<string?> PayAsync(int? orderId = null) => InRequestAsync(async s =>
    {
        var response = s.GetRequiredService<IHttpContextAccessor>().HttpContext!.Response;
        response.Headers.Remove("Location");
        response.StatusCode = StatusCodes.Status200OK;
        var order = await s.GetRequiredService<IOrderService>().GetOrderByIdAsync(orderId ?? OrderId);
        await Processor(s).PostProcessPaymentAsync(new PostProcessPaymentRequest { Order = order });
        return response.Headers.Location.FirstOrDefault();
    });

    /// <summary>The customer pays: an invoice exists, Paymos says it is paid and the webhook has arrived.</summary>
    protected async Task<string> PayInFullAsync()
    {
        await PayAsync();
        var invoiceId = Api.Invoices.Keys.Single();
        Api.SetInvoiceStatus(invoiceId, "paid");
        var reply = await DeliverAsync("invoice.paid", InvoiceData(invoiceId));
        Assert.Equal(200, reply.Status);
        Assert.Equal(PaymentStatus.Paid, (await ReadOrderAsync()).PaymentStatus);
        return invoiceId;
    }

    protected JsonObject InvoiceData(string invoiceId, string amount = "99.50", string? externalOrderId = null) => new()
    {
        ["invoice_id"] = invoiceId,
        ["project_id"] = ProjectId,
        ["is_test"] = true,
        ["order"] = new JsonObject
        {
            ["external_id"] = externalOrderId ?? ExternalOrderId,
            ["amount"] = amount,
            ["currency"] = "USD",
        },
        ["payment"] = new JsonObject
        {
            ["transfers"] = new JsonArray(new JsonObject { ["tx_hash"] = "0xpaid", ["status"] = "confirmed" }),
        },
    };

    protected JsonObject RefundData(string withdrawalId) => new()
    {
        ["type"] = "refund",
        ["withdrawal_id"] = withdrawalId,
        ["invoice_id"] = Api.Refunds[withdrawalId]["invoice_id"]!.GetValue<string>(),
        ["external_order_id"] = Api.Refunds[withdrawalId]["external_order_id"]!.GetValue<string>(),
        ["mode"] = Api.Refunds[withdrawalId]["mode"]!.GetValue<string>(),
        ["project_id"] = ProjectId,
        ["is_test"] = true,
        ["amount"] = "99.50",
        ["currency"] = "USDT",
    };

    protected static byte[] Envelope(string eventType, JsonObject data, string? eventId = null) =>
        Encoding.UTF8.GetBytes(new JsonObject
        {
            ["event_id"] = eventId ?? $"evt_{Guid.NewGuid():N}",
            ["event_type"] = eventType,
            ["version"] = 1,
            ["occurred_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["data"] = data.DeepClone(),
        }.ToJsonString());

    protected static string Sign(byte[] body, string secret = WebhookSecret, DateTimeOffset? at = null)
    {
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        byte[] signed = [.. Encoding.ASCII.GetBytes($"{timestamp}."), .. body];
        return $"t={timestamp},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed))}";
    }

    protected Task<WebhookReply> DeliverAsync(string eventType, JsonObject data, string? eventId = null)
    {
        var body = Envelope(eventType, data, eventId);
        return DeliverAsync(body, Sign(body));
    }

    protected Task<WebhookReply> DeliverAsync(byte[] body, params string[] signatures) => InRequestAsync(async s =>
    {
        var httpContext = new DefaultHttpContext { RequestServices = s };
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.Body = new MemoryStream(body);
        httpContext.Request.Headers["X-Webhook-Signature"] = signatures;

        object[] replaced = BrokenService is null ? [Api] : [Api, BrokenService];
        var controller = ActivatorUtilities.CreateInstance<PaymosWebhookController>(s, replaced);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        var result = Assert.IsAssignableFrom<ObjectResult>(await controller.WebhookHandler(CancellationToken.None));
        return new WebhookReply(result.StatusCode ?? 200, JsonSerializer.SerializeToNode(result.Value)!.AsObject());
    });

    /// <summary>Holds the order lock the way a request that is still running does.</summary>
    protected async Task WhileOrderIsLockedAsync(Func<Task> action)
    {
        var ran = await ServiceProvider.GetRequiredService<ILocker>()
            .PerformActionWithLockAsync(PaymosDefaults.OrderLockPrefix + OrderId, TimeSpan.FromMinutes(1), action);
        Assert.True(ran);
    }

    protected sealed record WebhookReply(int Status, JsonObject Body)
    {
        public string? Code => Body["code"]?.GetValue<string>();

        public string? Action => Body["action"]?.GetValue<string>();
    }
}
