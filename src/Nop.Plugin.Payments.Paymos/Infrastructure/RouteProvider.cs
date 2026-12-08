using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Nop.Web.Framework;
using Nop.Web.Framework.Mvc.Routing;
using Nop.Web.Infrastructure;

namespace Nop.Plugin.Payments.Paymos.Infrastructure;

/// <summary>
/// Registers admin configuration and anonymous webhook routes for the Paymos payment plugin.
/// </summary>
public sealed class RouteProvider : BaseRouteProvider, IRouteProvider
{
    public void RegisterRoutes(IEndpointRouteBuilder endpointRouteBuilder)
    {
        endpointRouteBuilder.MapControllerRoute(
            name: PaymosDefaults.ConfigureRouteName,
            pattern: PaymosDefaults.ConfigureRoutePattern,
            defaults: new { controller = "Paymos", action = "Configure", area = AreaNames.ADMIN });

        endpointRouteBuilder.MapControllerRoute(
            name: PaymosDefaults.WebhookRouteName,
            pattern: PaymosDefaults.WebhookRoutePattern,
            defaults: new { controller = "PaymosWebhook", action = "WebhookHandler" });
    }

    public int Priority => 0;
}
