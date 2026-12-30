using Microsoft.AspNetCore.Mvc;
using Nop.Core;
using Nop.Plugin.Payments.Paymos.Models;
using Nop.Services.Configuration;
using Nop.Services.Localization;
using Nop.Services.Messages;
using Nop.Services.Security;
using Nop.Services.Stores;
using Nop.Web.Framework;
using Nop.Web.Framework.Controllers;
using Nop.Web.Framework.Mvc.Filters;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos.Controllers;

/// <summary>
/// Admin configuration controller for the Paymos payment plugin.
/// Validates credential prefixes and environment parity, enforces multi-store secret isolation,
/// masks stored secrets in GET responses, preserves existing secrets on empty submits,
/// and uses Post-Redirect-Get (PRG) on successful save.
/// </summary>
[AuthorizeAdmin]
[Area(AreaNames.ADMIN)]
[AutoValidateAntiforgeryToken]
public class PaymosController : BasePaymentController
{
    private readonly ILocalizationService _localizationService;
    private readonly INotificationService _notificationService;
    private readonly ISettingService _settingService;
    private readonly IStoreContext _storeContext;
    private readonly IStoreService _storeService;
    private readonly IWebHelper _webHelper;

    public PaymosController(
        ILocalizationService localizationService,
        INotificationService notificationService,
        ISettingService settingService,
        IStoreContext storeContext,
        IStoreService storeService,
        IWebHelper webHelper)
    {
        _localizationService = localizationService;
        _notificationService = notificationService;
        _settingService = settingService;
        _storeContext = storeContext;
        _storeService = storeService;
        _webHelper = webHelper;
    }

    [CheckPermission(StandardPermission.Configuration.MANAGE_PAYMENT_METHODS)]
    public async Task<IActionResult> Configure()
    {
        var storeScope = await _storeContext.GetActiveStoreScopeConfigurationAsync();
        var settings = await _settingService.LoadSettingAsync<PaymosPaymentSettings>(storeScope);

        var hasStoreApiSecretOverride = storeScope > 0
            && await _settingService.SettingExistsAsync(settings, x => x.ApiSecret, storeScope);
        var hasStoreWebhookSecretOverride = storeScope > 0
            && await _settingService.SettingExistsAsync(settings, x => x.WebhookSecret, storeScope);

        var storeBaseUrl = await ResolveStoreBaseUrlAsync(storeScope);

        var model = new ConfigurationModel
        {
            ActiveStoreScopeConfiguration = storeScope,
            ApiKey = settings.ApiKey,
            // Never render saved secrets back into HTML inputs.
            ApiSecret = string.Empty,
            HasApiSecret = storeScope > 0
                ? hasStoreApiSecretOverride && !string.IsNullOrWhiteSpace(settings.ApiSecret)
                : !string.IsNullOrWhiteSpace(settings.ApiSecret),
            WebhookSecret = string.Empty,
            HasWebhookSecret = storeScope > 0
                ? hasStoreWebhookSecretOverride && !string.IsNullOrWhiteSpace(settings.WebhookSecret)
                : !string.IsNullOrWhiteSpace(settings.WebhookSecret),
            ProjectId = settings.ProjectId,
            BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? PaymosConstants.DefaultBaseUrl : settings.BaseUrl,
            WebhookToleranceSeconds = settings.WebhookToleranceSeconds,
            AdditionalFee = settings.AdditionalFee,
            AdditionalFeePercentage = settings.AdditionalFeePercentage,
            WebhookUrl = $"{storeBaseUrl}{PaymosDefaults.WebhookRoutePattern}",
        };

        if (storeScope > 0)
        {
            model.ApiKey_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.ApiKey, storeScope);
            model.ApiSecret_OverrideForStore = hasStoreApiSecretOverride;
            model.WebhookSecret_OverrideForStore = hasStoreWebhookSecretOverride;
            model.ProjectId_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.ProjectId, storeScope);
            model.BaseUrl_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.BaseUrl, storeScope);
            model.WebhookToleranceSeconds_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.WebhookToleranceSeconds, storeScope);
            model.AdditionalFee_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.AdditionalFee, storeScope);
            model.AdditionalFeePercentage_OverrideForStore = await _settingService.SettingExistsAsync(settings, x => x.AdditionalFeePercentage, storeScope);
        }

        return View(PaymosDefaults.ConfigureViewPath, model);
    }

    [HttpPost]
    [CheckPermission(StandardPermission.Configuration.MANAGE_PAYMENT_METHODS)]
    public async Task<IActionResult> Configure(ConfigurationModel model)
    {
        if (!ModelState.IsValid)
            return await Configure();

        var baseUrl = string.IsNullOrWhiteSpace(model.BaseUrl)
            ? PaymosConstants.DefaultBaseUrl
            : model.BaseUrl.Trim().TrimEnd('/');

        if (!PaymosValidation.IsValidBaseUrl(baseUrl))
        {
            _notificationService.ErrorNotification("API Base URL must be a valid public root HTTPS URL (e.g. https://api.paymos.io).");
            return await Configure();
        }

        if (model.WebhookToleranceSeconds < 0 || model.WebhookToleranceSeconds > PaymosConstants.MaxWebhookToleranceSeconds)
        {
            _notificationService.ErrorNotification($"Webhook tolerance must be between 0 and {PaymosConstants.MaxWebhookToleranceSeconds} seconds.");
            return await Configure();
        }

        if (model.AdditionalFee < 0m)
        {
            _notificationService.ErrorNotification("Additional fee cannot be negative.");
            return await Configure();
        }

        var trimmedApiKey = model.ApiKey?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmedApiKey))
        {
            try
            {
                PaymosValidation.ValidatePaymentApiKeyFormat(trimmedApiKey);
            }
            catch (ArgumentException ex)
            {
                _notificationService.ErrorNotification(ex.Message);
                return await Configure();
            }
        }

        var trimmedProjectId = model.ProjectId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmedProjectId))
        {
            try
            {
                PaymosValidation.ValidateProjectIdFormat(trimmedProjectId);
            }
            catch (ArgumentException ex)
            {
                _notificationService.ErrorNotification(ex.Message);
                return await Configure();
            }
        }

        var storeScope = await _storeContext.GetActiveStoreScopeConfigurationAsync();
        var settings = await _settingService.LoadSettingAsync<PaymosPaymentSettings>(storeScope);

        // H4: Prevent silently copying Store 0's secrets when enabling a new per-store override with blank input.
        if (storeScope > 0)
        {
            if (model.ApiSecret_OverrideForStore && string.IsNullOrWhiteSpace(model.ApiSecret))
            {
                var hasExistingStoreApiSecret = await _settingService.SettingExistsAsync(settings, x => x.ApiSecret, storeScope);
                if (!hasExistingStoreApiSecret)
                {
                    _notificationService.ErrorNotification("Enter a store-specific API Secret when enabling the API Secret store override.");
                    return await Configure();
                }
            }

            if (model.WebhookSecret_OverrideForStore && string.IsNullOrWhiteSpace(model.WebhookSecret))
            {
                var hasExistingStoreWebhookSecret = await _settingService.SettingExistsAsync(settings, x => x.WebhookSecret, storeScope);
                if (!hasExistingStoreWebhookSecret)
                {
                    _notificationService.ErrorNotification("Enter a store-specific Webhook Secret when enabling the Webhook Secret store override.");
                    return await Configure();
                }
            }
        }

        // MEDIUM-3: Resolve effective ApiKey and ApiSecret against Store 0 when storeScope > 0
        // and either setting is inherited (OverrideForStore == false), so environment parity is always enforced.
        var defaultSettings = storeScope > 0
            ? await _settingService.LoadSettingAsync<PaymosPaymentSettings>(0)
            : settings;

        var effectiveApiKey = storeScope > 0 && !model.ApiKey_OverrideForStore
            ? (defaultSettings.ApiKey?.Trim() ?? string.Empty)
            : trimmedApiKey;

        var effectiveApiSecret = storeScope > 0 && !model.ApiSecret_OverrideForStore
            ? (defaultSettings.ApiSecret?.Trim() ?? string.Empty)
            : (string.IsNullOrWhiteSpace(model.ApiSecret)
                ? (settings.ApiSecret?.Trim() ?? string.Empty)
                : model.ApiSecret.Trim());

        if (!string.IsNullOrWhiteSpace(model.ApiSecret)
            || (!string.IsNullOrEmpty(effectiveApiKey) && !string.IsNullOrEmpty(effectiveApiSecret)))
        {
            try
            {
                PaymosValidation.ValidateApiSecretFormat(effectiveApiSecret, string.IsNullOrEmpty(effectiveApiKey) ? null : effectiveApiKey);
            }
            catch (ArgumentException ex)
            {
                _notificationService.ErrorNotification(ex.Message);
                return await Configure();
            }
        }

        var effectiveWebhookSecret = storeScope > 0 && !model.WebhookSecret_OverrideForStore
            ? (defaultSettings.WebhookSecret?.Trim() ?? string.Empty)
            : (string.IsNullOrWhiteSpace(model.WebhookSecret)
                ? (settings.WebhookSecret?.Trim() ?? string.Empty)
                : model.WebhookSecret.Trim());

        if (!string.IsNullOrWhiteSpace(model.WebhookSecret)
            || (!string.IsNullOrEmpty(effectiveApiKey) && !string.IsNullOrEmpty(effectiveWebhookSecret)))
        {
            try
            {
                PaymosValidation.ValidateWebhookSecretFormat(
                    effectiveWebhookSecret,
                    string.IsNullOrEmpty(effectiveApiKey) ? null : effectiveApiKey);
            }
            catch (ArgumentException ex)
            {
                _notificationService.ErrorNotification(ex.Message);
                return await Configure();
            }
        }

        settings.ApiKey = trimmedApiKey;
        settings.ProjectId = trimmedProjectId;
        settings.BaseUrl = baseUrl;
        settings.WebhookToleranceSeconds = model.WebhookToleranceSeconds;
        settings.AdditionalFee = model.AdditionalFee;
        settings.AdditionalFeePercentage = model.AdditionalFeePercentage;

        if (!string.IsNullOrWhiteSpace(model.ApiSecret))
            settings.ApiSecret = model.ApiSecret.Trim();

        if (!string.IsNullOrWhiteSpace(model.WebhookSecret))
            settings.WebhookSecret = model.WebhookSecret.Trim();

        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.ApiKey, model.ApiKey_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.ApiSecret, model.ApiSecret_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.WebhookSecret, model.WebhookSecret_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.ProjectId, model.ProjectId_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.BaseUrl, model.BaseUrl_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.WebhookToleranceSeconds, model.WebhookToleranceSeconds_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.AdditionalFee, model.AdditionalFee_OverrideForStore, storeScope, false);
        await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.AdditionalFeePercentage, model.AdditionalFeePercentage_OverrideForStore, storeScope, false);

        await _settingService.ClearCacheAsync();

        _notificationService.SuccessNotification(await _localizationService.GetResourceAsync("Admin.Plugins.Saved"));

        // L2: Post-Redirect-Get prevents duplicate form resubmission on browser reload.
        return RedirectToAction(nameof(Configure));
    }

    private async Task<string> ResolveStoreBaseUrlAsync(int storeScope)
    {
        if (storeScope > 0)
        {
            var store = await _storeService.GetStoreByIdAsync(storeScope);
            if (store is not null && !string.IsNullOrWhiteSpace(store.Url))
            {
                var trimmed = store.Url.Trim();
                return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
            }
        }

        return _webHelper.GetStoreLocation(useSsl: true);
    }
}
