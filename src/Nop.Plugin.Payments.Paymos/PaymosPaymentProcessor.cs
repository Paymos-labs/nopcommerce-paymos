using Microsoft.AspNetCore.Http;
using Nop.Core;
using Nop.Core.Caching;
using Nop.Core.Domain.Directory;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Plugin.Payments.Paymos.Components;
using Nop.Plugin.Payments.Paymos.Services;
using Nop.Services.Common;
using Nop.Services.Configuration;
using Nop.Services.Directory;
using Nop.Services.Localization;
using Nop.Services.Logging;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Nop.Services.Plugins;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos;

/// <summary>
/// Paymos hosted checkout payment processor for nopCommerce 4.80.
/// Supports USDT, USDC, USD1, DAI stablecoins and gold-backed XAUT across 13 deposit networks.
/// </summary>
public class PaymosPaymentProcessor : BasePlugin, IPaymentMethod
{
    private static readonly TimeSpan OrderLockExpiration = TimeSpan.FromSeconds(30);

    private readonly CurrencySettings _currencySettings;
    private readonly ICurrencyService _currencyService;
    private readonly IGenericAttributeService _genericAttributeService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILocalizationService _localizationService;
    private readonly ILocker _locker;
    private readonly ILogger _logger;
    private readonly IOrderProcessingService _orderProcessingService;
    private readonly IOrderService _orderService;
    private readonly IOrderTotalCalculationService _orderTotalCalculationService;
    private readonly IPaymosClientFactory _clientFactory;
    private readonly ISettingService _settingService;
    private readonly IWebHelper _webHelper;
    private readonly PaymosPaymentSettings _paymosPaymentSettings;

    public PaymosPaymentProcessor(
        CurrencySettings currencySettings,
        ICurrencyService currencyService,
        IGenericAttributeService genericAttributeService,
        IHttpContextAccessor httpContextAccessor,
        ILocalizationService localizationService,
        ILocker locker,
        ILogger logger,
        IOrderProcessingService orderProcessingService,
        IOrderService orderService,
        IOrderTotalCalculationService orderTotalCalculationService,
        IPaymosClientFactory clientFactory,
        ISettingService settingService,
        IWebHelper webHelper,
        PaymosPaymentSettings paymosPaymentSettings)
    {
        _currencySettings = currencySettings;
        _currencyService = currencyService;
        _genericAttributeService = genericAttributeService;
        _httpContextAccessor = httpContextAccessor;
        _localizationService = localizationService;
        _locker = locker;
        _logger = logger;
        _orderProcessingService = orderProcessingService;
        _orderService = orderService;
        _orderTotalCalculationService = orderTotalCalculationService;
        _clientFactory = clientFactory;
        _settingService = settingService;
        _webHelper = webHelper;
        _paymosPaymentSettings = paymosPaymentSettings;
    }

    public Task<ProcessPaymentResult> ProcessPaymentAsync(ProcessPaymentRequest processPaymentRequest) =>
        Task.FromResult(new ProcessPaymentResult());

    public async Task PostProcessPaymentAsync(PostProcessPaymentRequest postProcessPaymentRequest)
    {
        ArgumentNullException.ThrowIfNull(postProcessPaymentRequest);
        var order = postProcessPaymentRequest.Order
            ?? throw new ArgumentException("Order is required.", nameof(postProcessPaymentRequest));

        var settings = await _settingService.LoadSettingAsync<PaymosPaymentSettings>(order.StoreId);
        if (!IsConfigured(settings))
        {
            await _logger.ErrorAsync($"Paymos payment processor is not configured for store {order.StoreId}.");
            throw new NopException("Paymos payment method is not configured.");
        }

        // H5: Fail closed if primary store currency is missing or not supported by Paymos.
        var primaryCurrency = await _currencyService.GetCurrencyByIdAsync(_currencySettings.PrimaryStoreCurrencyId);
        if (primaryCurrency is null || !PaymosConstants.IsSupportedCurrency(primaryCurrency.CurrencyCode))
        {
            await _logger.ErrorAsync(
                $"Paymos checkout refused for order #{order.Id}: primary store currency '{primaryCurrency?.CurrencyCode ?? "<missing>"}' is not supported.");
            throw new NopException("The store's primary currency is not supported by Paymos.");
        }

        var currencyCode = primaryCurrency.CurrencyCode.Trim().ToUpperInvariant();
        var expectedProjectId = settings.ProjectId.Trim();
        var expectedIsTest = PaymosValidation.IsTestApiKey(settings.ApiKey);

        string? redirectUrl = null;
        var lockKey = PaymosDefaults.OrderLockPrefix + order.Id;
        var acquired = await _locker.PerformActionWithLockAsync(lockKey, OrderLockExpiration, async () =>
        {
            // GetOrderByIdAsync would return the copy this request loaded before it got the lock.
            var freshOrder = await _orderService.GetOrderByGuidAsync(order.OrderGuid) ?? order;

            // MEDIUM-2: Refuse minting or redirecting checkout for an already-cancelled order.
            if (freshOrder.OrderStatus == OrderStatus.Cancelled)
            {
                await _logger.WarningAsync($"Paymos checkout skipped for already-cancelled order #{freshOrder.Id}.");
                redirectUrl = $"{_webHelper.GetStoreLocation()}orderdetails/{freshOrder.Id}";
                return;
            }

            // D8-01: Recompute expected and formatted amounts from freshOrder.OrderTotal inside the lock.
            var formattedAmount = PaymosValidation.FormatCurrencyAmount(freshOrder.OrderTotal, currencyCode);
            var expectedAmount = PaymosValidation.RoundCurrencyAmount(freshOrder.OrderTotal, currencyCode);

            using var client = _clientFactory.CreateClient(settings);

            var attempt = await _genericAttributeService.GetAttributeAsync<int>(freshOrder, PaymosDefaults.OrderInvoiceAttemptAttribute);
            var existingInvoiceId = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderInvoiceIdAttribute);
            var history = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderInvoiceHistoryAttribute);

            // C3: Inspect any existing invoice before minting a new one.
            if (!string.IsNullOrWhiteSpace(existingInvoiceId))
            {
                var existing = await client.GetInvoiceAsync(existingInvoiceId.Trim());
                var reuseDecision = PaymosOrderHelpers.EvaluateInvoiceReuse(
                    existing,
                    expectedAmount,
                    currencyCode,
                    expectedProjectId,
                    expectedIsTest);

                switch (reuseDecision)
                {
                    case PaymosInvoiceReuseDecision.ReuseExistingUrl:
                        if (!PaymosValidation.IsValidHttpsPaymentUrl(existing.PaymentUrl))
                            throw new NopException("Paymos returned an invalid hosted checkout URL.");

                        redirectUrl = existing.PaymentUrl;
                        return;

                    case PaymosInvoiceReuseDecision.ReconcileAlreadyPaid:
                        await ReconcilePaidInvoiceAsync(freshOrder, existing, expectedAmount, currencyCode, expectedProjectId, expectedIsTest);
                        redirectUrl = $"{_webHelper.GetStoreLocation()}orderdetails/{freshOrder.Id}";
                        return;

                    case PaymosInvoiceReuseDecision.CancelAwaitingClientAndMintNext:
                        await client.CancelInvoiceAsync(existing.InvoiceId, "superseded_by_updated_order");
                        history = PaymosOrderHelpers.AppendBoundedToken(history, existing.InvoiceId, PaymosConstants.MaxInvoiceHistoryEntries);
                        attempt++;
                        break;

                    case PaymosInvoiceReuseDecision.MintNextGeneration:
                        history = PaymosOrderHelpers.AppendBoundedToken(history, existing.InvoiceId, PaymosConstants.MaxInvoiceHistoryEntries);
                        attempt++;
                        break;

                    case PaymosInvoiceReuseDecision.CannotReplaceManualReview:
                    default:
                        var lateSuffix = existing.PaidLateAt is > 0 ? ", paid late" : string.Empty;
                        await _orderService.InsertOrderNoteAsync(new OrderNote
                        {
                            OrderId = freshOrder.Id,
                            Note = $"Paymos invoice {existing.InvoiceId} ({existing.Status}{lateSuffix}) requires manual review before creating a replacement invoice.",
                            DisplayToCustomer = false,
                            CreatedOnUtc = DateTime.UtcNow,
                        });
                        throw new NopException("This Paymos payment requires review before a new invoice can be created. Please contact support.");
                }
            }

            var externalOrderId = PaymosOrderHelpers.BuildExternalOrderId(freshOrder.OrderGuid, attempt);
            var products = await BuildInvoiceProductsAsync(freshOrder, currencyCode);

            var createRequest = new PaymosCreateInvoiceRequest
            {
                ProjectId = expectedProjectId,
                Amount = formattedAmount,
                Currency = currencyCode,
                ExternalOrderId = externalOrderId,
                // Omit network for fiat currencies; customer selects asset and network on hosted checkout.
                Network = null,
                Products = products.Count > 0 ? products : null,
            };

            var invoice = await client.CreateInvoiceAsync(createRequest);
            if (!PaymosValidation.IsValidHttpsPaymentUrl(invoice.PaymentUrl))
            {
                await _logger.ErrorAsync(
                    $"Paymos API returned an untrusted or invalid checkout URL for order #{freshOrder.Id} (invoice {invoice.InvoiceId}).");
                throw new NopException("Paymos returned an invalid hosted checkout URL.");
            }

            freshOrder.AuthorizationTransactionId = invoice.InvoiceId;
            await _orderService.UpdateOrderAsync(freshOrder);

            history = PaymosOrderHelpers.AppendBoundedToken(history, invoice.InvoiceId, PaymosConstants.MaxInvoiceHistoryEntries);

            // C1 & C3: Persist complete binding metadata (project_id, is_test, invoice_id, attempt, history).
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderInvoiceIdAttribute, invoice.InvoiceId);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderExternalOrderIdAttribute, externalOrderId);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderInvoiceAmountAttribute, formattedAmount);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderInvoiceCurrencyAttribute, currencyCode);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderProjectIdAttribute, invoice.ProjectId);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderIsTestAttribute, invoice.IsTest);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderInvoiceAttemptAttribute, attempt);
            await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderInvoiceHistoryAttribute, history);

            await _orderService.InsertOrderNoteAsync(new OrderNote
            {
                OrderId = freshOrder.Id,
                Note = $"Paymos invoice created: {invoice.InvoiceId} ({formattedAmount} {currencyCode}, external_order_id: {externalOrderId}, is_test: {invoice.IsTest}). Redirecting customer to Paymos hosted checkout.",
                DisplayToCustomer = false,
                CreatedOnUtc = DateTime.UtcNow,
            });

            redirectUrl = invoice.PaymentUrl;
        });

        if (!acquired)
            throw new NopException("Payment initialization is already in progress for this order. Please retry shortly.");

        // The nopCommerce locker swallows OperationCanceledException, which is how a request to Paymos times out.
        if (redirectUrl is null)
        {
            await _logger.ErrorAsync($"Paymos did not respond in time while starting the payment for order #{order.Id}.");
            throw new NopException("Paymos did not respond in time. Please retry the payment.");
        }

        var httpContext = _httpContextAccessor.HttpContext;
        httpContext?.Response.Redirect(redirectUrl);
    }

    public async Task<bool> HidePaymentMethodAsync(IList<ShoppingCartItem> cart)
    {
        if (!IsConfigured(_paymosPaymentSettings))
            return true;

        // H5: Hide Paymos during checkout if primary store currency is unsupported.
        var primaryCurrency = await _currencyService.GetCurrencyByIdAsync(_currencySettings.PrimaryStoreCurrencyId);
        return primaryCurrency is null || !PaymosConstants.IsSupportedCurrency(primaryCurrency.CurrencyCode);
    }

    public async Task<decimal> GetAdditionalHandlingFeeAsync(IList<ShoppingCartItem> cart) =>
        await _orderTotalCalculationService.CalculatePaymentAdditionalFeeAsync(
            cart,
            _paymosPaymentSettings.AdditionalFee,
            _paymosPaymentSettings.AdditionalFeePercentage);

    public Task<CapturePaymentResult> CaptureAsync(CapturePaymentRequest capturePaymentRequest) =>
        Task.FromResult(new CapturePaymentResult { Errors = ["Capture method is not supported by Paymos."] });

    public async Task<RefundPaymentResult> RefundAsync(RefundPaymentRequest refundPaymentRequest)
    {
        ArgumentNullException.ThrowIfNull(refundPaymentRequest);

        if (refundPaymentRequest.IsPartialRefund)
        {
            return new RefundPaymentResult
            {
                Errors = ["Paymos supports server-calculated full invoice refunds only; partial amount refunds are not supported."],
            };
        }

        var order = refundPaymentRequest.Order;
        if (order is null)
            return new RefundPaymentResult { Errors = ["Order is missing."] };

        var settings = await _settingService.LoadSettingAsync<PaymosPaymentSettings>(order.StoreId);
        if (!IsConfigured(settings))
            return new RefundPaymentResult { Errors = ["Paymos credentials are not configured for this store."] };

        var expectedIsTest = PaymosValidation.IsTestApiKey(settings.ApiKey);
        var expectedProjectId = settings.ProjectId?.Trim() ?? string.Empty;

        RefundPaymentResult? result = null;
        var lockKey = PaymosDefaults.OrderLockPrefix + order.Id;
        var acquired = await _locker.PerformActionWithLockAsync(lockKey, OrderLockExpiration, async () =>
        {
            var freshOrder = await _orderService.GetOrderByGuidAsync(order.OrderGuid) ?? order;

            // Defense-in-depth: refuse partial, negative, or mismatched refund amounts even if IsPartialRefund is false.
            if (refundPaymentRequest.AmountToRefund < 0m
                || (refundPaymentRequest.AmountToRefund > 0m && refundPaymentRequest.AmountToRefund != freshOrder.OrderTotal))
            {
                result = new RefundPaymentResult
                {
                    Errors = [$"Paymos supports server-calculated full invoice refunds only; requested amount ({refundPaymentRequest.AmountToRefund}) does not match order total ({freshOrder.OrderTotal})."],
                };
                return;
            }

            var invoiceId = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderInvoiceIdAttribute);
            if (string.IsNullOrWhiteSpace(invoiceId))
                invoiceId = !string.IsNullOrWhiteSpace(freshOrder.AuthorizationTransactionId)
                    ? freshOrder.AuthorizationTransactionId
                    : freshOrder.CaptureTransactionId;

            if (string.IsNullOrWhiteSpace(invoiceId))
            {
                result = new RefundPaymentResult { Errors = ["Cannot refund order: original Paymos invoice ID was not recorded."] };
                return;
            }

            var trimmedInvoiceId = invoiceId.Trim();

            // Fail closed on stored environment or project mismatch before making any API calls.
            // Nullable bool? preserves compatibility with legacy orders that predate OrderIsTestAttribute.
            var storedIsTest = await _genericAttributeService.GetAttributeAsync<bool?>(freshOrder, PaymosDefaults.OrderIsTestAttribute);
            if (storedIsTest.HasValue && storedIsTest.Value != expectedIsTest)
            {
                await _logger.WarningAsync(
                    $"Paymos refund blocked for order #{freshOrder.Id}: stored environment (is_test={storedIsTest.Value}) does not match active store environment (is_test={expectedIsTest}).");
                result = new RefundPaymentResult
                {
                    Errors = [$"Cannot refund order: stored Paymos environment (is_test={storedIsTest.Value}) does not match active store environment (is_test={expectedIsTest})."],
                };
                return;
            }

            var storedProjectId = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderProjectIdAttribute);
            if (!string.IsNullOrWhiteSpace(storedProjectId)
                && !string.IsNullOrWhiteSpace(expectedProjectId)
                && !string.Equals(storedProjectId.Trim(), expectedProjectId, StringComparison.Ordinal))
            {
                await _logger.WarningAsync(
                    $"Paymos refund blocked for order #{freshOrder.Id}: stored project ID '{storedProjectId.Trim()}' does not match active store project ID '{expectedProjectId}'.");
                result = new RefundPaymentResult
                {
                    Errors = [$"Cannot refund order: stored Paymos project ID '{storedProjectId.Trim()}' does not match active store project ID '{expectedProjectId}'."],
                };
                return;
            }

            try
            {
                using var client = _clientFactory.CreateClient(settings);

                var refundAttempt = await _genericAttributeService.GetAttributeAsync<int>(freshOrder, PaymosDefaults.OrderRefundAttemptAttribute);
                var existingWithdrawalId = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderRefundWithdrawalIdAttribute);

                // C2: Inspect existing pending refund before initiating a new request.
                if (!string.IsNullOrWhiteSpace(existingWithdrawalId))
                {
                    var existingRefund = await client.GetRefundAsync(existingWithdrawalId.Trim());
                    if (existingRefund.IsTest != expectedIsTest
                        || !string.Equals(existingRefund.InvoiceId?.Trim(), trimmedInvoiceId, StringComparison.Ordinal)
                        || (!string.IsNullOrWhiteSpace(existingRefund.ProjectId)
                            && !string.IsNullOrWhiteSpace(expectedProjectId)
                            && !string.Equals(existingRefund.ProjectId.Trim(), expectedProjectId, StringComparison.Ordinal)))
                    {
                        await _logger.ErrorAsync(
                            $"Paymos existing refund parity check failed for order #{freshOrder.Id} (withdrawal {existingRefund.WithdrawalId}, invoice {existingRefund.InvoiceId}, project {existingRefund.ProjectId}, is_test={existingRefund.IsTest}).");
                        result = new RefundPaymentResult
                        {
                            NewPaymentStatus = freshOrder.PaymentStatus,
                            Errors = [$"Paymos existing refund {existingRefund.WithdrawalId} failed environment, project, or invoice parity verification."],
                        };
                        return;
                    }

                    var existingStatus = existingRefund.Status.Trim().ToLowerInvariant();

                    if (existingStatus == "completed" && existingRefund.IsFinal)
                    {
                        result = new RefundPaymentResult { NewPaymentStatus = PaymentStatus.Refunded };
                        return;
                    }

                    if (existingStatus is "failed" or "cancelled")
                    {
                        // Confirmed terminal failure: advance attempt counter so next request uses a fresh idempotency key.
                        refundAttempt++;
                        await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderRefundAttemptAttribute, refundAttempt);
                        await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderRefundWithdrawalIdAttribute, string.Empty);
                    }
                    else
                    {
                        result = new RefundPaymentResult
                        {
                            NewPaymentStatus = freshOrder.PaymentStatus,
                            Errors = [$"Paymos refund {existingRefund.WithdrawalId} is already in progress (status: {existingRefund.Status}). Order status remains {freshOrder.PaymentStatus} until confirmed via webhook."],
                        };
                        return;
                    }
                }

                // Fetch live invoice state before initiating a full refund to verify environment, project, and status.
                var liveInvoice = await client.GetInvoiceAsync(trimmedInvoiceId);
                if (!string.Equals(liveInvoice.InvoiceId?.Trim(), trimmedInvoiceId, StringComparison.Ordinal))
                {
                    result = new RefundPaymentResult
                    {
                        Errors = [$"Cannot refund order: Paymos returned invoice '{liveInvoice.InvoiceId}' instead of expected '{trimmedInvoiceId}'."],
                    };
                    return;
                }

                if (liveInvoice.IsTest != expectedIsTest)
                {
                    result = new RefundPaymentResult
                    {
                        Errors = [$"Cannot refund order: live Paymos invoice {trimmedInvoiceId} environment (is_test={liveInvoice.IsTest}) does not match active store environment (is_test={expectedIsTest})."],
                    };
                    return;
                }

                if (!string.IsNullOrWhiteSpace(expectedProjectId)
                    && (string.IsNullOrWhiteSpace(liveInvoice.ProjectId)
                        || !string.Equals(liveInvoice.ProjectId.Trim(), expectedProjectId, StringComparison.Ordinal)))
                {
                    result = new RefundPaymentResult
                    {
                        Errors = [$"Cannot refund order: live Paymos invoice {trimmedInvoiceId} project ID '{liveInvoice.ProjectId?.Trim() ?? string.Empty}' does not match active store project ID '{expectedProjectId}'."],
                    };
                    return;
                }

                var liveStatus = (liveInvoice.Status ?? string.Empty).Trim().ToLowerInvariant();
                if (liveStatus == "paid_over")
                {
                    result = new RefundPaymentResult
                    {
                        Errors = [$"Cannot execute a full refund on overpaid Paymos invoice {trimmedInvoiceId} (status: paid_over); use overpayment refund or reconcile manually."],
                    };
                    return;
                }

                if (liveStatus != "paid")
                {
                    result = new RefundPaymentResult
                    {
                        Errors = [$"Cannot execute a full refund on Paymos invoice {trimmedInvoiceId} in status '{liveInvoice.Status}'; only 'paid' invoices can be full-refunded."],
                    };
                    return;
                }

                // Timeout retries reuse the exact same refundAttempt key; post-failure retries advance refundAttempt.
                var refundExternalOrderId = PaymosOrderHelpers.BuildRefundExternalOrderId(freshOrder.OrderGuid, refundAttempt);
                var refund = await client.CreateRefundAsync(trimmedInvoiceId, PaymosRefundMode.Full, refundExternalOrderId);

                if (refund.IsTest != expectedIsTest
                    || !string.Equals(refund.InvoiceId?.Trim(), trimmedInvoiceId, StringComparison.Ordinal)
                    || (!string.IsNullOrWhiteSpace(refund.ProjectId)
                        && !string.IsNullOrWhiteSpace(expectedProjectId)
                        && !string.Equals(refund.ProjectId.Trim(), expectedProjectId, StringComparison.Ordinal)))
                {
                    await _logger.ErrorAsync(
                        $"Paymos refund response parity check failed for order #{freshOrder.Id} (withdrawal {refund.WithdrawalId}, invoice {refund.InvoiceId}, project {refund.ProjectId}, is_test={refund.IsTest}).");
                    result = new RefundPaymentResult
                    {
                        NewPaymentStatus = freshOrder.PaymentStatus,
                        Errors = [$"Paymos refund response for withdrawal {refund.WithdrawalId} failed environment, project, or invoice parity verification; order status was not modified."],
                    };
                    return;
                }

                var refundStatus = refund.Status.Trim().ToLowerInvariant();

                await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderRefundWithdrawalIdAttribute, refund.WithdrawalId);
                await _orderService.InsertOrderNoteAsync(new OrderNote
                {
                    OrderId = freshOrder.Id,
                    Note = $"Paymos full refund submitted: withdrawal {refund.WithdrawalId} for invoice {refund.InvoiceId} ({refund.Amount} {refund.Currency} on {refund.Network}, status: {refund.Status}, external_order_id: {refundExternalOrderId}).",
                    DisplayToCustomer = false,
                    CreatedOnUtc = DateTime.UtcNow,
                });

                if (refundStatus == "completed" && refund.IsFinal)
                {
                    result = new RefundPaymentResult { NewPaymentStatus = PaymentStatus.Refunded };
                    return;
                }

                if (refundStatus is "failed" or "cancelled")
                {
                    refundAttempt++;
                    await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderRefundAttemptAttribute, refundAttempt);
                    await _genericAttributeService.SaveAttributeAsync(freshOrder, PaymosDefaults.OrderRefundWithdrawalIdAttribute, string.Empty);
                    result = new RefundPaymentResult
                    {
                        NewPaymentStatus = freshOrder.PaymentStatus,
                        Errors = [$"Paymos refund {refund.WithdrawalId} ended with status '{refund.Status}'."],
                    };
                    return;
                }

                // C2: Non-terminal async refund (created/pending_review/signed/cancelling):
                // Do NOT mark Refunded prematurely; keep Paid status until verified withdrawal.completed webhook arrives.
                result = new RefundPaymentResult
                {
                    NewPaymentStatus = freshOrder.PaymentStatus,
                    Errors = [$"Paymos refund {refund.WithdrawalId} submitted (status: {refund.Status}) and awaiting on-chain confirmation. Order status remains {freshOrder.PaymentStatus} until the verified withdrawal.completed webhook arrives."],
                };
            }
            catch (PaymosException ex)
            {
                await _logger.ErrorAsync($"Paymos refund failed for order #{freshOrder.Id}: {ex.Message}", ex);
                result = new RefundPaymentResult { Errors = [ex.Message] };
            }
        });

        if (!acquired)
            return new RefundPaymentResult { Errors = ["Order is currently locked by another payment operation; please retry."] };

        return result ?? new RefundPaymentResult { Errors = ["Refund did not produce a result."] };
    }

    public Task<VoidPaymentResult> VoidAsync(VoidPaymentRequest voidPaymentRequest) =>
        Task.FromResult(new VoidPaymentResult { Errors = ["Void method is not supported by Paymos."] });

    public Task<ProcessPaymentResult> ProcessRecurringPaymentAsync(ProcessPaymentRequest processPaymentRequest) =>
        Task.FromResult(new ProcessPaymentResult { Errors = ["Recurring payments are not supported by Paymos."] });

    public Task<CancelRecurringPaymentResult> CancelRecurringPaymentAsync(CancelRecurringPaymentRequest cancelPaymentRequest) =>
        Task.FromResult(new CancelRecurringPaymentResult { Errors = ["Recurring payments are not supported by Paymos."] });

    public Task<bool> CanRePostProcessPaymentAsync(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);

        if (order.OrderStatus == OrderStatus.Cancelled)
            return Task.FromResult(false);

        if (order.PaymentStatus != PaymentStatus.Pending)
            return Task.FromResult(false);

        if ((DateTime.UtcNow - order.CreatedOnUtc).TotalSeconds < 5)
            return Task.FromResult(false);

        return Task.FromResult(true);
    }

    public Task<IList<string>> ValidatePaymentFormAsync(IFormCollection form) =>
        Task.FromResult<IList<string>>([]);

    public Task<ProcessPaymentRequest> GetPaymentInfoAsync(IFormCollection form) =>
        Task.FromResult(new ProcessPaymentRequest());

    public override string GetConfigurationPageUrl() =>
        $"{_webHelper.GetStoreLocation()}{PaymosDefaults.ConfigureRoutePattern}";

    public Type GetPublicViewComponent() => typeof(PaymosPaymentInfoViewComponent);

    public async Task<string> GetPaymentMethodDescriptionAsync() =>
        await _localizationService.GetResourceAsync("Plugins.Payments.Paymos.PaymentMethodDescription");

    public override async Task InstallAsync()
    {
        await _settingService.SaveSettingAsync(new PaymosPaymentSettings
        {
            BaseUrl = PaymosConstants.DefaultBaseUrl,
            WebhookToleranceSeconds = PaymosConstants.DefaultWebhookToleranceSeconds,
        });

        await _localizationService.AddOrUpdateLocaleResourceAsync(new Dictionary<string, string>
        {
            ["Plugins.Payments.Paymos.Fields.ApiKey"] = "API Key",
            ["Plugins.Payments.Paymos.Fields.ApiKey.Hint"] = "Your Paymos Payment API key (pk_live_... or pk_test_...). Payout keys (rk_...) are rejected.",
            ["Plugins.Payments.Paymos.Fields.ApiSecret"] = "API Secret",
            ["Plugins.Payments.Paymos.Fields.ApiSecret.Hint"] = "Your Paymos Payment API secret (sk_live_... or sk_test_...). Leave blank when editing to preserve the existing saved secret.",
            ["Plugins.Payments.Paymos.Fields.WebhookSecret"] = "Webhook Secret",
            ["Plugins.Payments.Paymos.Fields.WebhookSecret.Hint"] = "Your Paymos webhook signing secret (whsec_...) used to verify X-Webhook-Signature headers. Leave blank when editing to preserve the existing saved secret.",
            ["Plugins.Payments.Paymos.Fields.ProjectId"] = "Project ID",
            ["Plugins.Payments.Paymos.Fields.ProjectId.Hint"] = "Your Paymos Project ID (prj_...) from the Merchant Dashboard.",
            ["Plugins.Payments.Paymos.Fields.BaseUrl"] = "API Base URL",
            ["Plugins.Payments.Paymos.Fields.BaseUrl.Hint"] = "Paymos Merchant API root URL. Default: https://api.paymos.io (HTTPS root URL only).",
            ["Plugins.Payments.Paymos.Fields.WebhookToleranceSeconds"] = "Webhook Timestamp Tolerance (seconds)",
            ["Plugins.Payments.Paymos.Fields.WebhookToleranceSeconds.Hint"] = "Maximum allowed clock skew in seconds when verifying webhook timestamps (0 to 86400; default 300).",
            ["Plugins.Payments.Paymos.Fields.AdditionalFee"] = "Additional Fee",
            ["Plugins.Payments.Paymos.Fields.AdditionalFee.Hint"] = "Optional non-negative additional fee charged to customers paying with Paymos.",
            ["Plugins.Payments.Paymos.Fields.AdditionalFeePercentage"] = "Additional Fee (Use Percentage)",
            ["Plugins.Payments.Paymos.Fields.AdditionalFeePercentage.Hint"] = "Apply the additional fee as a percentage of the order total instead of a fixed amount.",
            ["Plugins.Payments.Paymos.Fields.WebhookUrl"] = "Webhook Endpoint URL",
            ["Plugins.Payments.Paymos.Fields.WebhookUrl.Hint"] = "Copy this URL into your Paymos Merchant Dashboard webhook settings.",
            ["Plugins.Payments.Paymos.PaymentMethodDescription"] = "Pay with USDT, USDC, USD1, DAI stablecoins or gold-backed XAUT across 13 networks via Paymos hosted checkout.",
            ["Plugins.Payments.Paymos.PaymentInfo.Description"] = "You will be redirected to the Paymos hosted checkout page to complete your payment in USDT, USDC, USD1, DAI, or XAUT.",
        });

        await base.InstallAsync();
    }

    public override async Task UninstallAsync()
    {
        await _settingService.DeleteSettingAsync<PaymosPaymentSettings>();
        await _localizationService.DeleteLocaleResourcesAsync("Plugins.Payments.Paymos");
        await base.UninstallAsync();
    }

    public bool SupportCapture => false;
    public bool SupportPartiallyRefund => false;
    public bool SupportRefund => true;
    public bool SupportVoid => false;
    public RecurringPaymentType RecurringPaymentType => RecurringPaymentType.NotSupported;
    public PaymentMethodType PaymentMethodType => PaymentMethodType.Redirection;
    public bool SkipPaymentInfo => false;

    private async Task ReconcilePaidInvoiceAsync(
        Order order,
        PaymosInvoice existing,
        decimal expectedAmount,
        string expectedCurrency,
        string expectedProjectId,
        bool expectedIsTest)
    {
        var amountMatches = decimal.TryParse(
                existing.Order.Amount,
                System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture,
                out var liveAmount)
            && liveAmount == expectedAmount;
        var currencyMatches = string.Equals(existing.Order.Currency, expectedCurrency, StringComparison.OrdinalIgnoreCase);
        var projectMatches = string.Equals(existing.ProjectId, expectedProjectId, StringComparison.Ordinal);
        var envMatches = existing.IsTest == expectedIsTest;

        if (!amountMatches || !currencyMatches || !projectMatches || !envMatches)
        {
            await _orderService.InsertOrderNoteAsync(new OrderNote
            {
                OrderId = order.Id,
                Note = $"Paymos invoice {existing.InvoiceId} is already '{existing.Status}', but order verification failed (amount/currency/project/environment mismatch). Manual review required.",
                DisplayToCustomer = false,
                CreatedOnUtc = DateTime.UtcNow,
            });
            return;
        }

        if (_orderProcessingService.CanMarkOrderAsPaid(order))
        {
            order.CaptureTransactionId = existing.InvoiceId;
            order.CaptureTransactionResult = existing.Status;
            await _orderService.UpdateOrderAsync(order);
            await _orderProcessingService.MarkOrderAsPaidAsync(order);
            await _orderService.InsertOrderNoteAsync(new OrderNote
            {
                OrderId = order.Id,
                Note = $"Paymos invoice {existing.InvoiceId} was already settled ({existing.Status}); reconciled during payment retry.",
                DisplayToCustomer = false,
                CreatedOnUtc = DateTime.UtcNow,
            });
        }
        else if (order.PaymentStatus != PaymentStatus.Paid)
        {
            // LOW-4: Surface manual review when Paymos invoice is paid but nopCommerce cannot mark order paid (e.g. cancelled order).
            await _logger.WarningAsync(
                $"Paymos invoice {existing.InvoiceId} is settled ({existing.Status}) for order #{order.Id}, but CanMarkOrderAsPaid returned false (OrderStatus={order.OrderStatus}, PaymentStatus={order.PaymentStatus}).");
            await _orderService.InsertOrderNoteAsync(new OrderNote
            {
                OrderId = order.Id,
                Note = $"Paymos invoice {existing.InvoiceId} is already settled ({existing.Status}), but nopCommerce could not mark order #{order.Id} as Paid (OrderStatus={order.OrderStatus}, PaymentStatus={order.PaymentStatus}). Manual review required.",
                DisplayToCustomer = false,
                CreatedOnUtc = DateTime.UtcNow,
            });
        }
    }

    private static bool IsConfigured(PaymosPaymentSettings? settings)
    {
        if (settings is null)
            return false;

        try
        {
            PaymosValidation.ValidatePaymentApiKeyFormat(settings.ApiKey?.Trim());
            PaymosValidation.ValidateApiSecretFormat(settings.ApiSecret?.Trim(), settings.ApiKey?.Trim());
            PaymosValidation.ValidateProjectIdFormat(settings.ProjectId?.Trim());
        }
        catch (ArgumentException)
        {
            return false;
        }

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? PaymosConstants.DefaultBaseUrl
            : settings.BaseUrl.Trim();

        return PaymosValidation.IsValidBaseUrl(baseUrl);
    }

    private async Task<List<PaymosInvoiceProduct>> BuildInvoiceProductsAsync(Order order, string currencyCode)
    {
        var items = await _orderService.GetOrderItemsAsync(order.Id);
        var products = new List<PaymosInvoiceProduct>();

        if (items is null || items.Count == 0 || items.Count > PaymosConstants.MaxInvoiceProducts)
            return products;

        foreach (var item in items)
        {
            if (item.Quantity < 1 || item.UnitPriceInclTax < 0m)
                continue;

            var product = await _orderService.GetProductByOrderItemIdAsync(item.Id);

            // M5: Sanitize HTML, entities, controls, template markers, and truncate on Rune boundaries.
            var title = PaymosValidation.SanitizeAndTruncateText(product?.Name, PaymosConstants.MaxProductTitleScalars)
                ?? $"Item #{item.ProductId}";

            var description = PaymosValidation.SanitizeAndTruncateText(
                item.AttributeDescription,
                PaymosConstants.MaxProductDescriptionScalars);

            products.Add(new PaymosInvoiceProduct
            {
                Title = title,
                Description = description,
                Quantity = item.Quantity,
                UnitAmount = PaymosValidation.FormatCurrencyAmount(item.UnitPriceInclTax, currencyCode, allowZero: true),
            });
        }

        return products;
    }
}
