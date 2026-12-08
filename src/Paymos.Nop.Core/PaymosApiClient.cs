using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Paymos.Nop.Core;

/// <summary>
/// Hardened HTTP client for the Paymos Merchant API v1.
/// Enforces TLS 1.2+, disables automatic redirects (preventing Authorization header leakage),
/// bounds response reads to 10 MiB, signs requests with canonical HMAC-SHA256, and applies
/// safe idempotent retry semantics per the Paymos conformance contract.
/// </summary>
public sealed class PaymosApiClient : IDisposable
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _apiKey;
    private readonly string _apiSecret;
    private readonly Uri _baseUri;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _time;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly int _maxResponseBytes;

    public PaymosApiClient(
        string apiKey,
        string apiSecret,
        string? baseUrl = null,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        TimeProvider? timeProvider = null,
        int maxRetries = PaymosConstants.DefaultMaxRetries,
        TimeSpan? baseDelay = null,
        int maxResponseBytes = PaymosConstants.MaxResponseBodyBytes)
    {
        PaymosCrypto.ValidateApiKey(apiKey);
        PaymosCrypto.ValidateApiSecret(apiSecret);

        if (maxRetries < 0 || maxRetries > PaymosConstants.MaxRetriesCap)
            throw new ArgumentOutOfRangeException(
                nameof(maxRetries),
                $"maxRetries must be between 0 and {PaymosConstants.MaxRetriesCap}.");
        if (baseDelay is { } configuredDelay && configuredDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "baseDelay cannot be negative.");
        if (maxResponseBytes <= 0 || maxResponseBytes > PaymosConstants.MaxResponseBodyBytes)
            throw new ArgumentOutOfRangeException(
                nameof(maxResponseBytes),
                $"maxResponseBytes must be between 1 and {PaymosConstants.MaxResponseBodyBytes}.");

        var effectiveBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? PaymosConstants.DefaultBaseUrl : baseUrl.Trim();
        _baseUri = PaymosValidation.ValidateAndNormalizeBaseUrl(effectiveBaseUrl);

        _apiKey = apiKey;
        _apiSecret = apiSecret;
        _time = timeProvider ?? TimeProvider.System;
        _maxRetries = maxRetries;
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(PaymosConstants.DefaultBaseRetryDelayMs);
        _maxResponseBytes = maxResponseBytes;

        var effectiveHandler = handler ?? CreateDefaultHandler();
        _http = new HttpClient(effectiveHandler, disposeHandler: handler is null)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(PaymosConstants.DefaultTimeoutSeconds),
        };
        _ownsHttpClient = true;
    }

    public static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        },
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };

    public Task<PaymosInvoice> CreateInvoiceAsync(
        PaymosCreateInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        PaymosValidation.ValidateCreateInvoiceRequest(request);
        var normalized = request with
        {
            Currency = request.Currency.ToUpperInvariant(),
            Network = request.Network?.ToUpperInvariant(),
        };
        return SendAsync<PaymosInvoice>("POST", "/v1/invoices", normalized, cancellationToken: cancellationToken);
    }

    public Task<PaymosInvoice> GetInvoiceAsync(
        string invoiceId,
        CancellationToken cancellationToken = default)
    {
        var encodedId = PaymosCrypto.EncodePathSegment(invoiceId);
        return SendAsync<PaymosInvoice>("GET", $"/v1/invoices/{encodedId}", cancellationToken: cancellationToken);
    }

    public Task<PaymosInvoice> CancelInvoiceAsync(
        string invoiceId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var encodedId = PaymosCrypto.EncodePathSegment(invoiceId);
        PaymosValidation.ValidateCancelReason(reason);
        return SendAsync<PaymosInvoice>(
            "POST",
            $"/v1/invoices/{encodedId}/cancel",
            new { reason },
            cancellationToken: cancellationToken);
    }

    public Task<PaymosRefund> CreateRefundAsync(
        string invoiceId,
        PaymosRefundMode mode,
        string externalOrderId,
        CancellationToken cancellationToken = default)
    {
        var request = new PaymosCreateRefundRequest
        {
            InvoiceId = invoiceId,
            Mode = mode,
            ExternalOrderId = externalOrderId,
        };
        PaymosValidation.ValidateCreateRefundRequest(request);
        return SendAsync<PaymosRefund>("POST", "/v1/refunds", request, cancellationToken: cancellationToken);
    }

    public Task<PaymosRefund> GetRefundAsync(
        string withdrawalId,
        CancellationToken cancellationToken = default)
    {
        var encodedId = PaymosCrypto.EncodePathSegment(withdrawalId);
        return SendAsync<PaymosRefund>("GET", $"/v1/refunds/{encodedId}", cancellationToken: cancellationToken);
    }

    public Task<IReadOnlyList<PaymosBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<PaymosBalance>>("GET", "/v1/balances", cancellationToken: cancellationToken);

    public Task<PaymosServerTime> GetServerTimeAsync(CancellationToken cancellationToken = default) =>
        SendAsync<PaymosServerTime>("GET", "/v1/time", cancellationToken: cancellationToken);

    internal async Task<T> SendAsync<T>(
        string method,
        string path,
        object? payload = null,
        string query = "",
        CancellationToken cancellationToken = default)
    {
        PaymosCrypto.ValidatePath(path);
        var bodyBytes = payload is null
            ? Array.Empty<byte>()
            : JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

        var requestUri = BuildRequestUri(path, query);

        for (var attempt = 0; attempt <= _maxRetries; attempt++)
        {
            var timestamp = _time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(new HttpMethod(method), requestUri);
            if (bodyBytes.Length > 0)
            {
                request.Content = new ByteArrayContent(bodyBytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8",
                };
            }

            request.Headers.TryAddWithoutValidation(
                "Authorization",
                PaymosCrypto.BuildAuthorizationHeader(_apiKey, _apiSecret, timestamp, method, path, query, bodyBytes));
            request.Headers.TryAddWithoutValidation(PaymosConstants.TimestampHeaderName, timestamp);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd(PaymosConstants.UserAgent);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_http.Timeout != Timeout.InfiniteTimeSpan)
                attemptCts.CancelAfter(_http.Timeout);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    attemptCts.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < _maxRetries && IsSafeMethod(method))
            {
                await DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < _maxRetries && IsSafeMethod(method))
            {
                // M4/L1: Retry safe idempotent methods on per-attempt timeout when caller did not cancel.
                await DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;

                // Never follow redirects automatically; surface 3xx as an explicit error.
                if (statusCode is >= 300 and < 400)
                    throw new PaymosApiException(statusCode, "Unexpected HTTP redirect from Paymos API.", response.Headers);

                string responseBody;
                try
                {
                    responseBody = await ReadBoundedResponseStringAsync(response.Content, attemptCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < _maxRetries && IsSafeMethod(method))
                {
                    await DelayAsync(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (attempt < _maxRetries && ShouldRetryResponse(method, response.StatusCode))
                {
                    var delay = ComputeRetryDelay(response, attempt);
                    await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new PaymosApiException(statusCode, responseBody, response.Headers);

                if (responseBody.Length == 0)
                    throw new PaymosException("Paymos API returned an empty response.");

                try
                {
                    return JsonSerializer.Deserialize<T>(responseBody, JsonOptions)
                        ?? throw new PaymosException("Paymos API returned a null JSON response.");
                }
                catch (JsonException error)
                {
                    throw new PaymosException("Paymos API returned invalid JSON.", error);
                }
            }
        }

        throw new InvalidOperationException("Unreachable retry loop termination.");
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    private Uri BuildRequestUri(string path, string query)
    {
        var baseText = _baseUri.AbsoluteUri.TrimEnd('/');
        return new Uri(baseText + path + query, UriKind.Absolute);
    }

    private async Task<string> ReadBoundedResponseStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declaredLength && declaredLength > _maxResponseBytes)
            throw new PaymosException($"Paymos API response exceeded the maximum allowed size of {_maxResponseBytes} bytes.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        long totalRead = 0;

        while (true)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
                break;

            totalRead += bytesRead;
            if (totalRead > _maxResponseBytes)
                throw new PaymosException($"Paymos API response exceeded the maximum allowed size of {_maxResponseBytes} bytes.");

            memory.Write(buffer, 0, bytesRead);
        }

        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    private static bool IsSafeMethod(string method) =>
        method is "GET" or "HEAD" or "OPTIONS";

    private static bool ShouldRetryResponse(string method, HttpStatusCode statusCode)
    {
        if (statusCode == HttpStatusCode.TooManyRequests)
            return method is "GET" or "HEAD" or "OPTIONS" or "POST";

        return (int)statusCode >= 500 && IsSafeMethod(method);
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        var capMs = PaymosConstants.MaxRetryAfterSeconds * 1000.0;
        var scaledMs = _baseDelay.TotalMilliseconds * Math.Pow(2, attempt);
        if (double.IsNaN(scaledMs) || double.IsInfinity(scaledMs) || scaledMs < 0)
            return TimeSpan.FromMilliseconds(capMs);

        var clampedMs = Math.Min(scaledMs, capMs);
        return TimeSpan.FromMilliseconds(clampedMs);
    }

    private TimeSpan ComputeRetryDelay(HttpResponseMessage response, int attempt)
    {
        var cap = TimeSpan.FromSeconds(PaymosConstants.MaxRetryAfterSeconds);
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta)
        {
            if (delta < TimeSpan.Zero) return TimeSpan.Zero;
            return delta > cap ? cap : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - _time.GetUtcNow();
            if (delay < TimeSpan.Zero) return TimeSpan.Zero;
            return delay > cap ? cap : delay;
        }

        return ComputeBackoff(attempt);
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, _time, cancellationToken);
}
