using Nop.Core.Configuration;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos;

/// <summary>
/// Persisted configuration settings for the Paymos payment plugin.
/// </summary>
public class PaymosPaymentSettings : ISettings
{
    public string ApiKey { get; set; } = string.Empty;

    public string ApiSecret { get; set; } = string.Empty;

    public string WebhookSecret { get; set; } = string.Empty;

    public string ProjectId { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = PaymosConstants.DefaultBaseUrl;

    public int WebhookToleranceSeconds { get; set; } = PaymosConstants.DefaultWebhookToleranceSeconds;

    public decimal AdditionalFee { get; set; }

    public bool AdditionalFeePercentage { get; set; }
}
