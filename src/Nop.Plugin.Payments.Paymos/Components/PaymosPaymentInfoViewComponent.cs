using Microsoft.AspNetCore.Mvc;
using Nop.Plugin.Payments.Paymos.Models;
using Nop.Services.Localization;
using Nop.Web.Framework.Components;

namespace Nop.Plugin.Payments.Paymos.Components;

/// <summary>
/// Renders payment information during the checkout payment step for Paymos hosted checkout.
/// </summary>
public class PaymosPaymentInfoViewComponent : NopViewComponent
{
    private readonly ILocalizationService _localizationService;

    public PaymosPaymentInfoViewComponent(ILocalizationService localizationService)
    {
        _localizationService = localizationService;
    }

    public async Task<IViewComponentResult> InvokeAsync()
    {
        var description = await _localizationService.GetResourceAsync("Plugins.Payments.Paymos.PaymentInfo.Description");
        var model = new PaymentInfoModel
        {
            DescriptionText = description,
        };

        return View(PaymosDefaults.PaymentInfoViewPath, model);
    }
}
