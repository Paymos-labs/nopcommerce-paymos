using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos;

/// <summary>
/// Constants, route definitions, and generic attribute keys for the Paymos nopCommerce 4.80 payment plugin.
/// </summary>
public static class PaymosDefaults
{
    public const string SystemName = PaymosConstants.PluginSystemName;

    public const string ConfigureRouteName = "Plugin.Payments.Paymos.Configure";
    public const string ConfigureRoutePattern = "Admin/Paymos/Configure";

    public const string WebhookRouteName = "Plugin.Payments.Paymos.Webhook";
    public const string WebhookRoutePattern = "Plugins/Paymos/Webhook";

    public const string OrderInvoiceIdAttribute = "Paymos.InvoiceId";
    public const string OrderExternalOrderIdAttribute = "Paymos.ExternalOrderId";
    public const string OrderInvoiceAmountAttribute = "Paymos.InvoiceAmount";
    public const string OrderInvoiceCurrencyAttribute = "Paymos.InvoiceCurrency";
    public const string OrderProjectIdAttribute = "Paymos.ProjectId";
    public const string OrderIsTestAttribute = "Paymos.IsTest";
    public const string OrderInvoiceAttemptAttribute = "Paymos.InvoiceAttempt";
    public const string OrderInvoiceHistoryAttribute = "Paymos.InvoiceHistory";
    public const string OrderRefundWithdrawalIdAttribute = "Paymos.RefundWithdrawalId";
    public const string OrderRefundAttemptAttribute = "Paymos.RefundAttempt";
    public const string OrderProcessedEventIdsAttribute = "Paymos.ProcessedEventIds";

    public const string OrderLockPrefix = "Paymos.OrderLock.";

    public const string ConfigureViewPath = "~/Plugins/Payments.Paymos/Views/Configure.cshtml";
    public const string PaymentInfoViewPath = "~/Plugins/Payments.Paymos/Views/PaymentInfo.cshtml";
}
