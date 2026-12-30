using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nop.Core;
using Nop.Core.Caching;
using Nop.Core.Domain.Common;
using Nop.Core.Domain.Directory;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Data;
using Nop.Plugin.Payments.Paymos.Services;
using Nop.Services.Common;
using Nop.Services.Configuration;
using Nop.Services.Directory;
using Nop.Services.Logging;
using Nop.Services.Orders;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos.Controllers;

/// <summary>
/// Anonymous webhook endpoint for Paymos Merchant API v1 callbacks.
/// Enforces raw-byte size limits, strict single X-Webhook-Signature verification prior to JSON decode,
/// per-order locking, event_id deduplication, live Merchant API reverse verification, and idempotent transitions.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class PaymosWebhookController : Controller
{
    private static readonly TimeSpan OrderLockExpiration = TimeSpan.FromSeconds(60);

    private readonly CurrencySettings _currencySettings;
    private readonly ICurrencyService _currencyService;
    private readonly IRepository<GenericAttribute> _genericAttributeRepository;
    private readonly IGenericAttributeService _genericAttributeService;
    private readonly ILocker _locker;
    private readonly ILogger _logger;
    private readonly IOrderProcessingService _orderProcessingService;
    private readonly IRepository<Order> _orderRepository;
    private readonly IOrderService _orderService;
    private readonly IPaymosClientFactory _clientFactory;
    private readonly ISettingService _settingService;
    private readonly IStoreContext _storeContext;

    public PaymosWebhookController(
        CurrencySettings currencySettings,
        ICurrencyService currencyService,
        IRepository<GenericAttribute> genericAttributeRepository,
        IGenericAttributeService genericAttributeService,
        ILocker locker,
        ILogger logger,
        IOrderProcessingService orderProcessingService,
        IRepository<Order> orderRepository,
        IOrderService orderService,
        IPaymosClientFactory clientFactory,
        ISettingService settingService,
        IStoreContext storeContext)
    {
        _currencySettings = currencySettings;
        _currencyService = currencyService;
        _genericAttributeRepository = genericAttributeRepository;
        _genericAttributeService = genericAttributeService;
        _locker = locker;
        _logger = logger;
        _orderProcessingService = orderProcessingService;
        _orderRepository = orderRepository;
        _orderService = orderService;
        _clientFactory = clientFactory;
        _settingService = settingService;
        _storeContext = storeContext;
    }

    [HttpPost]
    [RequestSizeLimit(PaymosConstants.MaxWebhookBodyBytes)]
    public async Task<IActionResult> WebhookHandler(CancellationToken cancellationToken)
    {
        if (Request.ContentLength is { } contentLength && contentLength > PaymosConstants.MaxWebhookBodyBytes)
            return ProblemResult(StatusCodes.Status413PayloadTooLarge, "Payload Too Large", "Webhook payload exceeds the maximum allowed size.", "payload_too_large");

        byte[] rawBody;
        try
        {
            rawBody = await ReadBoundedRawBodyAsync(Request.Body, PaymosConstants.MaxWebhookBodyBytes, cancellationToken);
        }
        catch (PayloadTooLargeException)
        {
            return ProblemResult(StatusCodes.Status413PayloadTooLarge, "Payload Too Large", "Webhook payload exceeds the maximum allowed size.", "payload_too_large");
        }

        // M3: Accept ONLY a single canonical X-Webhook-Signature header; reject missing or duplicate headers.
        if (!Request.Headers.TryGetValue(PaymosConstants.WebhookSignatureHeaderName, out var sigValues)
            || sigValues.Count != 1)
        {
            await _logger.WarningAsync("Paymos webhook rejected: missing or duplicate X-Webhook-Signature header.");
            return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
        }

        var currentStore = await _storeContext.GetCurrentStoreAsync();
        var settings = await _settingService.LoadSettingAsync<PaymosPaymentSettings>(currentStore?.Id ?? 0);

        if (string.IsNullOrWhiteSpace(settings.WebhookSecret)
            || PaymosValidation.ContainsNullOrControl(settings.WebhookSecret)
            || !PaymosValidation.IsWebhookSecretCompatibleWithApiKey(settings.WebhookSecret, settings.ApiKey)
            || settings.WebhookToleranceSeconds < 0
            || settings.WebhookToleranceSeconds > PaymosConstants.MaxWebhookToleranceSeconds)
        {
            await _logger.ErrorAsync("Paymos webhook received but webhook secret or tolerance is not configured or mismatches API key environment.");
            return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
        }

        var signatureHeader = sigValues[0];

        PaymosWebhookEvent webhookEvent;
        try
        {
            var verifier = new PaymosWebhookVerifier(settings.WebhookSecret.Trim(), settings.WebhookToleranceSeconds);
            webhookEvent = verifier.VerifyAndParseEvent(signatureHeader, rawBody);
        }
        catch (PaymosWebhookSignatureException ex)
        {
            await _logger.WarningAsync($"Paymos webhook signature rejected: {ex.Message}");
            return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
        }
        catch (PaymosWebhookTimestampException ex)
        {
            await _logger.WarningAsync($"Paymos webhook timestamp rejected: {ex.Message}");
            return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
        }
        catch (PaymosWebhookPayloadException ex)
        {
            await _logger.WarningAsync($"Paymos webhook payload rejected: {ex.Message}");
            return ProblemResult(StatusCodes.Status400BadRequest, "Bad Request", "Invalid Paymos webhook payload.", "invalid_payload");
        }

        var eventType = webhookEvent.EventType.Trim().ToLowerInvariant();
        var isOrderTargeted = eventType.StartsWith("invoice.", StringComparison.Ordinal)
            || PaymosOrderStateMapper.IsRefundWithdrawalEvent(eventType, webhookEvent.Data);

        if (!isOrderTargeted)
            return Ok(new { received = true, ignored = true });

        var (order, isNopOrderFormat) = await ResolveOrderAsync(webhookEvent);
        if (order is null)
        {
            // H1: If external_order_id belongs to nopCommerce (nop-* / nop-refund-*), return 409 so Paymos retries.
            if (isNopOrderFormat)
            {
                await _logger.WarningAsync($"Paymos webhook {webhookEvent.EventId} ({webhookEvent.EventType}) arrived before matching nopCommerce order was available; returning 409 for retry.");
                return ProblemResult(StatusCodes.Status409Conflict, "Conflict", "Matching order is not yet ready; retry later.", "order_not_ready");
            }

            await _logger.InformationAsync($"Paymos webhook {webhookEvent.EventId} ({webhookEvent.EventType}) did not match any nopCommerce order.");
            return Ok(new { received = true, matched = false });
        }

        if (!string.Equals(order.PaymentMethodSystemName, PaymosDefaults.SystemName, StringComparison.OrdinalIgnoreCase))
        {
            await _logger.WarningAsync($"Paymos webhook {webhookEvent.EventId} ignored: order #{order.Id} does not use Payments.Paymos.");
            return Ok(new { received = true, matched = false });
        }

        // M3: Multi-store verification — validate store tolerance and re-verify if EITHER secret OR tolerance differs.
        var orderStoreSettings = currentStore is not null && order.StoreId == currentStore.Id
            ? settings
            : await _settingService.LoadSettingAsync<PaymosPaymentSettings>(order.StoreId);

        if (string.IsNullOrWhiteSpace(orderStoreSettings.WebhookSecret)
            || PaymosValidation.ContainsNullOrControl(orderStoreSettings.WebhookSecret)
            || !PaymosValidation.IsWebhookSecretCompatibleWithApiKey(orderStoreSettings.WebhookSecret, orderStoreSettings.ApiKey)
            || orderStoreSettings.WebhookToleranceSeconds < 0
            || orderStoreSettings.WebhookToleranceSeconds > PaymosConstants.MaxWebhookToleranceSeconds)
        {
            await _logger.ErrorAsync($"Paymos webhook secret or tolerance is invalid or mismatches API key environment for order #{order.Id} store {order.StoreId}.");
            return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
        }

        if (!string.Equals(orderStoreSettings.WebhookSecret.Trim(), settings.WebhookSecret.Trim(), StringComparison.Ordinal)
            || orderStoreSettings.WebhookToleranceSeconds != settings.WebhookToleranceSeconds)
        {
            var orderStoreVerifier = new PaymosWebhookVerifier(
                orderStoreSettings.WebhookSecret.Trim(),
                orderStoreSettings.WebhookToleranceSeconds);
            if (!orderStoreVerifier.Verify(signatureHeader, rawBody))
            {
                await _logger.WarningAsync($"Paymos webhook signature/timestamp rejected under store {order.StoreId} policy for order #{order.Id}.");
                return ProblemResult(StatusCodes.Status401Unauthorized, "Unauthorized", "Invalid Paymos webhook signature.", "invalid_signature");
            }
        }

        // H1: Guard read -> reverse verify -> evaluate -> persist under a per-order exclusive lock.
        IActionResult? lockedResult = null;
        var lockKey = PaymosDefaults.OrderLockPrefix + order.Id;
        var acquired = await _locker.PerformActionWithLockAsync(lockKey, OrderLockExpiration, async () =>
        {
            // GetOrderByIdAsync would return the copy this request loaded before it got the lock.
            var freshOrder = await _orderService.GetOrderByGuidAsync(order.OrderGuid);
            if (freshOrder is null)
            {
                lockedResult = ProblemResult(StatusCodes.Status409Conflict, "Conflict", "Matching order is not yet ready; retry later.", "order_not_ready");
                return;
            }

            // H1: Check processed event_id deduplication list BEFORE any side effects.
            var processedRaw = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderProcessedEventIdsAttribute);
            var processedSet = PaymosOrderHelpers.ParseBoundedTokenList(processedRaw);
            if (processedSet.Contains(webhookEvent.EventId))
            {
                lockedResult = Ok(new { received = true, duplicate = true });
                return;
            }

            var storedInvoiceId = await _genericAttributeService.GetAttributeAsync<string>(freshOrder, PaymosDefaults.OrderInvoiceIdAttribute);
            if (string.IsNullOrWhiteSpace(storedInvoiceId))
            {
                // H1: Invoice binding not yet saved on order; ask Paymos to retry.
                await _logger.WarningAsync($"Paymos webhook {webhookEvent.EventId} arrived before OrderInvoiceIdAttribute was saved on order #{freshOrder.Id}; returning 409.");
                lockedResult = ProblemResult(StatusCodes.Status409Conflict, "Conflict", "Order invoice binding is not yet saved; retry later.", "invoice_binding_pending");
                return;
            }

            var hasActiveEnv = TryGetActiveEnvironmentIsTest(orderStoreSettings.ApiKey, out var activeIsTest);
            var storedIsTest = await _genericAttributeService.GetAttributeAsync<bool?>(freshOrder, PaymosDefaults.OrderIsTestAttribute);
            var webhookIsTest = ExtractWebhookIsTest(webhookEvent.Data);

            string? envMismatchReason = null;
            if (!hasActiveEnv)
            {
                envMismatchReason = $"store #{freshOrder.StoreId} Paymos API key is missing or does not have an explicit pk_test_/pk_live_ prefix";
            }
            else if (storedIsTest.HasValue && storedIsTest.Value != activeIsTest)
            {
                envMismatchReason = $"active store environment (is_test={activeIsTest}) does not match order environment (is_test={storedIsTest.Value})";
            }
            else if (!webhookIsTest.HasValue || webhookIsTest.Value != activeIsTest)
            {
                envMismatchReason = $"webhook environment (is_test={webhookIsTest?.ToString() ?? "<missing>"}) does not match active store environment (is_test={activeIsTest})";
            }

            if (envMismatchReason is not null)
            {
                var reviewNote = $"Paymos webhook {webhookEvent.EventType} blocked due to environment mismatch ({envMismatchReason}). Manual review required.";
                await _logger.WarningAsync($"Paymos webhook {webhookEvent.EventId} blocked for order #{freshOrder.Id}: {envMismatchReason}.");
                await InsertOrderNoteIfMissingAsync(freshOrder.Id, reviewNote);
                await CommitProcessedEventIdAsync(freshOrder, processedRaw, webhookEvent.EventId);
                lockedResult = Ok(new { received = true, action = PaymosOrderTransitionAction.FlagManualReview.ToString() });
                return;
            }

            var snapshot = await BuildOrderSnapshotAsync(freshOrder, storedInvoiceId, orderStoreSettings, activeIsTest);
            var transition = PaymosOrderStateMapper.Evaluate(webhookEvent, snapshot);

            // C1: Perform live Merchant API reverse verification before any terminal/mutating action.
            if (PaymosReverseVerifier.RequiresReverseVerification(webhookEvent, transition))
            {
                PaymosApiClient client;
                try
                {
                    client = _clientFactory.CreateClient(orderStoreSettings);
                }
                catch (Exception ex)
                {
                    await _logger.ErrorAsync($"Paymos API client configuration is invalid for store {order.StoreId} while verifying event {webhookEvent.EventId}: {ex.Message}", ex);
                    lockedResult = ProblemResult(StatusCodes.Status500InternalServerError, "Internal Server Error", "Paymos API client is not configured for this store.", "client_not_configured");
                    return;
                }

                PaymosReverseVerificationResult reverseResult;
                using (client)
                {
                    try
                    {
                        reverseResult = await PaymosReverseVerifier.VerifyAsync(
                            client,
                            webhookEvent,
                            snapshot,
                            transition,
                            freshOrder.OrderGuid,
                            cancellationToken);
                    }
                    catch (PaymosApiException ex) when (IsNonTransientClientError(ex))
                    {
                        var reviewNote = $"Paymos reverse verification failed permanently (HTTP {ex.StatusCode}) for {webhookEvent.EventType}. Manual review required.";
                        await _logger.WarningAsync(
                            $"Paymos reverse verification failed with non-transient HTTP {ex.StatusCode} for order #{freshOrder.Id} event {webhookEvent.EventId}: {ex.Message}");
                        await InsertOrderNoteIfMissingAsync(freshOrder.Id, reviewNote);
                        await CommitProcessedEventIdAsync(freshOrder, processedRaw, webhookEvent.EventId);
                        lockedResult = Ok(new { received = true, action = PaymosOrderTransitionAction.FlagManualReview.ToString() });
                        return;
                    }
                    catch (Exception ex) when (ex is PaymosException or HttpRequestException or OperationCanceledException)
                    {
                        await _logger.ErrorAsync($"Paymos reverse verification temporarily failed for order #{freshOrder.Id} event {webhookEvent.EventId}: {ex.Message}", ex);
                        lockedResult = ProblemResult(StatusCodes.Status503ServiceUnavailable, "Service Unavailable", "Paymos verification is temporarily unavailable; retry later.", "reverse_verification_unavailable");
                        return;
                    }
                }

                if (!reverseResult.Verified)
                {
                    await _logger.WarningAsync(
                        $"Paymos reverse verification rejected event {webhookEvent.EventId} for order #{freshOrder.Id}: {reverseResult.MismatchReason}");
                    lockedResult = Ok(new { received = true, action = "ReverseVerificationMismatch" });
                    return;
                }
            }

            await ApplyTransitionAsync(freshOrder, webhookEvent, transition);

            // H1: Persist processed event_id ONLY AFTER transition & order note succeed.
            if (transition.Action != PaymosOrderTransitionAction.RejectMismatch)
            {
                await CommitProcessedEventIdAsync(freshOrder, processedRaw, webhookEvent.EventId);
            }

            lockedResult = Ok(new { received = true, action = transition.Action.ToString() });
        });

        if (!acquired)
        {
            await _logger.InformationAsync($"Paymos webhook {webhookEvent.EventId} deferred: order #{order.Id} lock busy.");
            return ProblemResult(StatusCodes.Status409Conflict, "Conflict", "Order is currently being processed; retry later.", "order_busy");
        }

        // The nopCommerce locker swallows OperationCanceledException: no result means the event was not processed to the end.
        return lockedResult
            ?? ProblemResult(StatusCodes.Status503ServiceUnavailable, "Service Unavailable", "Webhook processing was interrupted; retry later.", "processing_interrupted");
    }

    private IActionResult ProblemResult(int statusCode, string title, string detail, string code)
    {
        if (HttpContext?.Response is { } response)
        {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Cache-Control"] = "no-store";
        }

        var result = new ObjectResult(new
        {
            type = $"{PaymosConstants.ErrorDocsBaseUrl}#{code}",
            title,
            status = statusCode,
            detail,
            code,
        })
        {
            StatusCode = statusCode,
        };
        result.ContentTypes.Add(PaymosConstants.ProblemJsonMediaType);
        return result;
    }

    private async Task<(Order? Order, bool IsNopOrderFormat)> ResolveOrderAsync(PaymosWebhookEvent webhookEvent)
    {
        var externalOrderId = PaymosOrderStateMapper.ExtractExternalOrderId(webhookEvent.Data);
        var parsedGuid = PaymosOrderHelpers.TryExtractOrderGuid(externalOrderId, out var orderGuid, out var isNopOrderFormat);
        if (parsedGuid)
        {
            var byGuid = await _orderService.GetOrderByGuidAsync(orderGuid);
            if (byGuid is not null)
                return (byGuid, isNopOrderFormat);
        }

        // C2 & C3: Fallback lookup by data.invoice_id for Dashboard-initiated refunds & historical invoice events.
        var invoiceId = PaymosOrderStateMapper.ExtractInvoiceId(webhookEvent.Data);
        if (!string.IsNullOrWhiteSpace(invoiceId))
        {
            var trimmedId = invoiceId.Trim();

            var directAttrs = await _genericAttributeRepository.GetAllAsync(
                query => query.Where(a =>
                    a.KeyGroup == nameof(Order)
                    && a.Key == PaymosDefaults.OrderInvoiceIdAttribute
                    && a.Value == trimmedId));

            if (directAttrs.Count > 0)
            {
                var matched = await _orderService.GetOrderByIdAsync(directAttrs[0].EntityId);
                if (matched is not null)
                    return (matched, isNopOrderFormat);
            }

            var historyAttrs = await _genericAttributeRepository.GetAllAsync(
                query => query.Where(a =>
                    a.KeyGroup == nameof(Order)
                    && a.Key == PaymosDefaults.OrderInvoiceHistoryAttribute
                    && a.Value.Contains(trimmedId)));

            foreach (var attr in historyAttrs)
            {
                var tokens = PaymosOrderHelpers.ParseBoundedTokenList(attr.Value);
                if (tokens.Contains(trimmedId))
                {
                    var matched = await _orderService.GetOrderByIdAsync(attr.EntityId);
                    if (matched is not null)
                        return (matched, isNopOrderFormat);
                }
            }

            var byTx = await _orderRepository.GetAllAsync(
                query => query.Where(o =>
                    !o.Deleted
                    && o.PaymentMethodSystemName == PaymosDefaults.SystemName
                    && (o.AuthorizationTransactionId == trimmedId || o.CaptureTransactionId == trimmedId)));

            if (byTx.Count > 0)
                return (byTx[0], isNopOrderFormat);
        }

        return (null, isNopOrderFormat);
    }

    private async Task<PaymosOrderSnapshot> BuildOrderSnapshotAsync(
        Order order,
        string storedInvoiceId,
        PaymosPaymentSettings storeSettings,
        bool expectedIsTest)
    {
        var storedExternalOrderId = await _genericAttributeService.GetAttributeAsync<string>(order, PaymosDefaults.OrderExternalOrderIdAttribute);
        if (string.IsNullOrWhiteSpace(storedExternalOrderId))
            storedExternalOrderId = PaymosOrderHelpers.BuildExternalOrderId(order.OrderGuid);

        var storedCurrency = await _genericAttributeService.GetAttributeAsync<string>(order, PaymosDefaults.OrderInvoiceCurrencyAttribute);
        if (string.IsNullOrWhiteSpace(storedCurrency))
        {
            var primaryCurrency = await _currencyService.GetCurrencyByIdAsync(_currencySettings.PrimaryStoreCurrencyId);
            if (primaryCurrency is null || !PaymosConstants.IsSupportedCurrency(primaryCurrency.CurrencyCode))
                throw new NopException("Primary store currency is missing or unsupported for Paymos order verification.");

            storedCurrency = primaryCurrency.CurrencyCode.Trim().ToUpperInvariant();
        }

        // D8-01: Always verify against live order.OrderTotal; never overwrite from stale OrderInvoiceAmountAttribute.
        var expectedAmount = PaymosValidation.RoundCurrencyAmount(order.OrderTotal, storedCurrency);

        var storedProjectId = await _genericAttributeService.GetAttributeAsync<string>(order, PaymosDefaults.OrderProjectIdAttribute);
        if (string.IsNullOrWhiteSpace(storedProjectId))
            storedProjectId = storeSettings.ProjectId?.Trim() ?? string.Empty;

        var historyRaw = await _genericAttributeService.GetAttributeAsync<string>(order, PaymosDefaults.OrderInvoiceHistoryAttribute);
        var historySet = PaymosOrderHelpers.ParseBoundedTokenList(historyRaw);

        return new PaymosOrderSnapshot
        {
            OrderId = order.Id,
            CurrentPaymentStatus = MapPaymentStatus(order.PaymentStatus),
            ExpectedAmount = expectedAmount,
            ExpectedCurrency = storedCurrency,
            ExpectedInvoiceId = storedInvoiceId.Trim(),
            ExpectedExternalOrderId = storedExternalOrderId.Trim(),
            ExpectedProjectId = storedProjectId.Trim(),
            ExpectedIsTest = expectedIsTest,
            IsOrderCancelled = order.OrderStatus == OrderStatus.Cancelled,
            HistoricalInvoiceIds = historySet,
        };
    }

    private async Task ApplyTransitionAsync(
        Order order,
        PaymosWebhookEvent webhookEvent,
        PaymosOrderTransitionResult transition)
    {
        switch (transition.Action)
        {
            case PaymosOrderTransitionAction.MarkPaid:
                // M3: Check CanMarkOrderAsPaid BEFORE mutating or persisting transaction fields.
                if (_orderProcessingService.CanMarkOrderAsPaid(order))
                {
                    if (!string.IsNullOrWhiteSpace(transition.TxHash))
                        order.CaptureTransactionId = transition.TxHash;
                    else if (!string.IsNullOrWhiteSpace(transition.InvoiceId))
                        order.CaptureTransactionId = transition.InvoiceId;

                    order.CaptureTransactionResult = webhookEvent.EventType;
                    await _orderService.UpdateOrderAsync(order);
                    await _orderProcessingService.MarkOrderAsPaidAsync(order);
                    await InsertOrderNoteAsync(order.Id, transition.Note);
                }
                else
                {
                    await _logger.WarningAsync($"Paymos MarkPaid skipped: CanMarkOrderAsPaid returned false for order #{order.Id}.");
                }
                break;

            case PaymosOrderTransitionAction.MarkRefunded:
                if (_orderProcessingService.CanRefundOffline(order))
                    await _orderProcessingService.RefundOfflineAsync(order);

                await _genericAttributeService.SaveAttributeAsync(order, PaymosDefaults.OrderRefundWithdrawalIdAttribute, transition.WithdrawalId ?? string.Empty);
                await InsertOrderNoteAsync(order.Id, transition.Note);
                break;

            case PaymosOrderTransitionAction.FlagManualReview:
                if (transition.IsRefundFailure)
                {
                    // C2 & MEDIUM-1: Only advance attempt & clear pending withdrawal ID when the failed withdrawal
                    // matches the currently tracked pending withdrawal ID (prevents a late failure from clobbering a newer refund).
                    var storedWithdrawalId = await _genericAttributeService.GetAttributeAsync<string>(order, PaymosDefaults.OrderRefundWithdrawalIdAttribute);
                    if (!string.IsNullOrWhiteSpace(storedWithdrawalId)
                        && !string.IsNullOrWhiteSpace(transition.WithdrawalId)
                        && string.Equals(storedWithdrawalId.Trim(), transition.WithdrawalId.Trim(), StringComparison.Ordinal))
                    {
                        var currentAttempt = await _genericAttributeService.GetAttributeAsync<int>(order, PaymosDefaults.OrderRefundAttemptAttribute);
                        await _genericAttributeService.SaveAttributeAsync(order, PaymosDefaults.OrderRefundAttemptAttribute, currentAttempt + 1);
                        await _genericAttributeService.SaveAttributeAsync(order, PaymosDefaults.OrderRefundWithdrawalIdAttribute, string.Empty);
                    }
                }

                await InsertOrderNoteAsync(order.Id, transition.Note);
                break;

            case PaymosOrderTransitionAction.AddNoteOnly:
                await InsertOrderNoteAsync(order.Id, transition.Note);
                break;

            case PaymosOrderTransitionAction.RejectMismatch:
                await _logger.WarningAsync($"Paymos webhook mismatch for order #{order.Id}: {transition.Note}");
                break;

            case PaymosOrderTransitionAction.NoOp:
            default:
                await _logger.InformationAsync($"Paymos webhook {webhookEvent.EventId} no-op for order #{order.Id}: {transition.Note}");
                break;
        }
    }

    private async Task InsertOrderNoteAsync(int orderId, string note)
    {
        await _orderService.InsertOrderNoteAsync(new OrderNote
        {
            OrderId = orderId,
            Note = note,
            DisplayToCustomer = false,
            CreatedOnUtc = DateTime.UtcNow,
        });
    }

    private async Task InsertOrderNoteIfMissingAsync(int orderId, string note)
    {
        var existingNotes = await _orderService.GetOrderNotesByOrderIdAsync(orderId);
        if (existingNotes.Any(n => string.Equals(n.Note, note, StringComparison.Ordinal)))
            return;

        await InsertOrderNoteAsync(orderId, note);
    }

    private async Task CommitProcessedEventIdAsync(Order order, string? processedRaw, string eventId)
    {
        var updatedProcessed = PaymosOrderHelpers.AppendBoundedToken(
            processedRaw,
            eventId,
            PaymosConstants.MaxProcessedEventIds);
        await _genericAttributeService.SaveAttributeAsync(
            order,
            PaymosDefaults.OrderProcessedEventIdsAttribute,
            updatedProcessed);
    }

    private static bool TryGetActiveEnvironmentIsTest(string? apiKey, out bool isTest)
    {
        isTest = false;
        if (string.IsNullOrWhiteSpace(apiKey) || PaymosValidation.ContainsNullOrControl(apiKey))
            return false;

        var trimmed = apiKey.Trim();
        if (trimmed.StartsWith("pk_test_", StringComparison.Ordinal))
        {
            isTest = true;
            return true;
        }

        if (trimmed.StartsWith("pk_live_", StringComparison.Ordinal))
        {
            isTest = false;
            return true;
        }

        return false;
    }

    private static bool? ExtractWebhookIsTest(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        if (!data.TryGetProperty("is_test", out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static bool IsNonTransientClientError(PaymosApiException ex) =>
        ex.StatusCode is >= 400 and < 500 and not (408 or 429);

    private static PaymosNopPaymentStatus MapPaymentStatus(PaymentStatus status) => status switch
    {
        PaymentStatus.Pending => PaymosNopPaymentStatus.Pending,
        PaymentStatus.Authorized => PaymosNopPaymentStatus.Authorized,
        PaymentStatus.Paid => PaymosNopPaymentStatus.Paid,
        PaymentStatus.PartiallyRefunded => PaymosNopPaymentStatus.PartiallyRefunded,
        PaymentStatus.Refunded => PaymosNopPaymentStatus.Refunded,
        PaymentStatus.Voided => PaymosNopPaymentStatus.Voided,
        _ => PaymosNopPaymentStatus.Pending,
    };

    private static async Task<byte[]> ReadBoundedRawBodyAsync(
        Stream bodyStream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await bodyStream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                throw new PayloadTooLargeException();

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    private sealed class PayloadTooLargeException : Exception;
}
