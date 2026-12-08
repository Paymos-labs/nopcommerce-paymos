using System.ComponentModel.DataAnnotations;
using Nop.Web.Framework.Models;
using Nop.Web.Framework.Mvc.ModelBinding;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos.Models;

public record ConfigurationModel : BaseNopModel
{
    public int ActiveStoreScopeConfiguration { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.ApiKey")]
    public string ApiKey { get; set; } = string.Empty;
    public bool ApiKey_OverrideForStore { get; set; }

    [DataType(DataType.Password)]
    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.ApiSecret")]
    public string ApiSecret { get; set; } = string.Empty;
    public bool ApiSecret_OverrideForStore { get; set; }
    public bool HasApiSecret { get; set; }

    [DataType(DataType.Password)]
    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.WebhookSecret")]
    public string WebhookSecret { get; set; } = string.Empty;
    public bool WebhookSecret_OverrideForStore { get; set; }
    public bool HasWebhookSecret { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.ProjectId")]
    public string ProjectId { get; set; } = string.Empty;
    public bool ProjectId_OverrideForStore { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.BaseUrl")]
    public string BaseUrl { get; set; } = PaymosConstants.DefaultBaseUrl;
    public bool BaseUrl_OverrideForStore { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.WebhookToleranceSeconds")]
    public int WebhookToleranceSeconds { get; set; } = PaymosConstants.DefaultWebhookToleranceSeconds;
    public bool WebhookToleranceSeconds_OverrideForStore { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.AdditionalFee")]
    public decimal AdditionalFee { get; set; }
    public bool AdditionalFee_OverrideForStore { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.AdditionalFeePercentage")]
    public bool AdditionalFeePercentage { get; set; }
    public bool AdditionalFeePercentage_OverrideForStore { get; set; }

    [NopResourceDisplayName("Plugins.Payments.Paymos.Fields.WebhookUrl")]
    public string WebhookUrl { get; set; } = string.Empty;
}
