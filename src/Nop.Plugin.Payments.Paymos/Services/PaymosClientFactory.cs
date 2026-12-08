using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos.Services;

public interface IPaymosClientFactory
{
    PaymosApiClient CreateClient(PaymosPaymentSettings settings);
}

public sealed class PaymosClientFactory : IPaymosClientFactory
{
    public PaymosApiClient CreateClient(PaymosPaymentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new PaymosApiClient(
            apiKey: settings.ApiKey?.Trim() ?? string.Empty,
            apiSecret: settings.ApiSecret?.Trim() ?? string.Empty,
            baseUrl: string.IsNullOrWhiteSpace(settings.BaseUrl)
                ? PaymosConstants.DefaultBaseUrl
                : settings.BaseUrl.Trim());
    }
}
