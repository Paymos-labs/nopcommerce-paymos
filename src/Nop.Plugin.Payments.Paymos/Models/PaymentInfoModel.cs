using Nop.Web.Framework.Models;

namespace Nop.Plugin.Payments.Paymos.Models;

public record PaymentInfoModel : BaseNopModel
{
    public string DescriptionText { get; set; } = string.Empty;
}
