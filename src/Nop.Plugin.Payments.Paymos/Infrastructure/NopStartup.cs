using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nop.Core.Infrastructure;
using Nop.Plugin.Payments.Paymos.Services;

namespace Nop.Plugin.Payments.Paymos.Infrastructure;

/// <summary>
/// Registers Paymos plugin services with the nopCommerce dependency container.
/// </summary>
public sealed class NopStartup : INopStartup
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IPaymosClientFactory, PaymosClientFactory>();
    }

    public void Configure(IApplicationBuilder application)
    {
    }

    public int Order => 1;
}
