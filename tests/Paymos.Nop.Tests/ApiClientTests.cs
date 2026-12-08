using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Paymos.Nop.Core;
using Xunit;

namespace Paymos.Nop.Tests;

public sealed class ApiClientTests
{
    private const string SampleInvoiceJson =
        """{"invoice_id":"inv_prod_1","project_id":"prj_1","status":"awaiting_client","is_final":false,"is_test":true,"payment_url":"https://checkout.paymos.io/i/inv_prod_1","order":{"external_id":"nop-order-1","amount":"47.00","currency":"USD","products":[{"title":"Studio Pro","description":"One-month access","quantity":2,"unit_amount":"24.50"}]},"created_at":1700000000,"updated_at":1700000000}""";

    private const string SampleRefundJson =
        """{"type":"refund","project_id":"prj_1","withdrawal_id":"wdr_1","invoice_id":"inv_prod_1","mode":"full","external_order_id":"nop-refund-1","status":"created","is_final":false,"is_test":true,"amount":"47.00","currency":"USDT","network":"TRC20","destination_address":"TAddr1","first_sender":"TAddr1","created_at":1700000000}""";

    [Fact]
    public void CreateDefaultHandler_DisablesAutoRedirectAndRequiresTls12Plus()
    {
        using var handler = PaymosApiClient.CreateDefaultHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
    }

    [Fact]
    public void Constructor_CapsMaxRetriesAt10()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PaymosApiClient("pk_test_key", "sk_test_secret", maxRetries: 11));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PaymosApiClient("pk_test_key", "sk_test_secret", maxRetries: -1));

        using var valid = new PaymosApiClient("pk_test_key", "sk_test_secret", maxRetries: 10);
        Assert.NotNull(valid);
    }

    [Fact]
    public async Task SendAsync_NeverFollowsRedirectsAndThrowsApiException()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.Found, "", headers => headers.Location = new Uri("https://evil.example/steal"));

        using var client = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<PaymosApiException>(() => client.GetBalancesAsync());

        Assert.Equal(302, ex.StatusCode);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task SendAsync_EnforcesBoundedResponseSize()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, new string('x', 2048));

        using var client = new PaymosApiClient(
            "pk_test_key",
            "sk_test_secret",
            handler: handler,
            timeProvider: new FixedTimeProvider(),
            maxRetries: 0,
            maxResponseBytes: 1024);

        var ex = await Assert.ThrowsAsync<PaymosException>(() => client.GetBalancesAsync());
        Assert.Contains("1024", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateInvoiceAsync_SendsSignedCanonicalRequestWithProductsAndOmitsNetworkForFiat()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.Created, SampleInvoiceJson);

        using var client = CreateClient(handler);
        var invoice = await client.CreateInvoiceAsync(new PaymosCreateInvoiceRequest
        {
            ProjectId = "prj_1",
            Amount = "47.00",
            Currency = "USD",
            ExternalOrderId = "nop-order-1",
            Products =
            [
                new PaymosInvoiceProduct
                {
                    Title = "Studio Pro",
                    Description = "One-month access",
                    Quantity = 2,
                    UnitAmount = "24.50",
                },
                new PaymosInvoiceProduct
                {
                    Title = "Free Addon",
                    Quantity = 1,
                    UnitAmount = "0.00",
                },
            ],
        });

        Assert.Equal("inv_prod_1", invoice.InvoiceId);
        Assert.Equal("POST /v1/invoices", handler.Requests[0]);
        Assert.Equal("1700000000", handler.Timestamps[0]);
        Assert.StartsWith("HMAC-SHA256 pk_test_key:", handler.Authorizations[0], StringComparison.Ordinal);
        Assert.StartsWith("paymos-nopcommerce/", handler.UserAgents[0], StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(handler.Bodies[0]);
        var root = doc.RootElement;
        Assert.Equal("prj_1", root.GetProperty("project_id").GetString());
        Assert.Equal("47.00", root.GetProperty("amount").GetString());
        Assert.Equal("USD", root.GetProperty("currency").GetString());
        Assert.Equal("nop-order-1", root.GetProperty("external_order_id").GetString());
        Assert.False(root.TryGetProperty("network", out _));
        Assert.Equal(2, root.GetProperty("products").GetArrayLength());
        Assert.False(root.GetProperty("products")[1].TryGetProperty("description", out _));
    }

    [Fact]
    public async Task GetCancelRefundGetRefundBalancesAndTime_HitExactV1Endpoints()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(HttpStatusCode.OK, SampleInvoiceJson);
        handler.Enqueue(HttpStatusCode.OK, SampleInvoiceJson);
        handler.Enqueue(HttpStatusCode.Created, SampleRefundJson);
        handler.Enqueue(HttpStatusCode.OK, SampleRefundJson);
        handler.Enqueue(HttpStatusCode.OK, """[{"currency":"USDT","available":"125.50"}]""");
        handler.Enqueue(HttpStatusCode.OK, """{"server_time":1700000000}""");

        using var client = CreateClient(handler);
        _ = await client.GetInvoiceAsync("inv/1");
        _ = await client.CancelInvoiceAsync("inv_prod_1", "Customer cancelled");
        var refund = await client.CreateRefundAsync("inv_prod_1", PaymosRefundMode.Full, "nop-refund-1");
        var fetchedRefund = await client.GetRefundAsync("wdr/1");
        var balances = await client.GetBalancesAsync();
        var serverTime = await client.GetServerTimeAsync();

        Assert.Equal("GET /v1/invoices/inv%2F1", handler.Requests[0]);
        Assert.Equal("POST /v1/invoices/inv_prod_1/cancel", handler.Requests[1]);
        Assert.Equal("POST /v1/refunds", handler.Requests[2]);
        Assert.Equal("GET /v1/refunds/wdr%2F1", handler.Requests[3]);
        Assert.Equal("GET /v1/balances", handler.Requests[4]);
        Assert.Equal("GET /v1/time", handler.Requests[5]);

        using var refundBody = JsonDocument.Parse(handler.Bodies[2]);
        Assert.Equal(3, refundBody.RootElement.EnumerateObject().Count());
        Assert.Equal("inv_prod_1", refundBody.RootElement.GetProperty("invoice_id").GetString());
        Assert.Equal("full", refundBody.RootElement.GetProperty("mode").GetString());
        Assert.Equal("nop-refund-1", refundBody.RootElement.GetProperty("external_order_id").GetString());

        Assert.Equal("wdr_1", refund.WithdrawalId);
        Assert.Equal("wdr_1", fetchedRefund.WithdrawalId);
        Assert.Single(balances);
        Assert.Equal("125.50", balances[0].Available);
        Assert.Equal(1700000000L, serverTime.ServerTimeSeconds);
    }

    [Fact]
    public async Task Retries_GetRetriesOn5xxTransportAndAttemptTimeout_PostRetriesOnlyOn429()
    {
        // GET retries on 503 and succeeds.
        var get503Handler = new ScriptedHandler();
        get503Handler.Enqueue(HttpStatusCode.ServiceUnavailable, """{"type":"about:blank","title":"Unavailable","status":503,"detail":"Try later","code":"unavailable"}""");
        get503Handler.Enqueue(HttpStatusCode.OK, """{"server_time":1700000000}""");
        using var getClient = CreateClient(get503Handler, maxRetries: 2);
        var time = await getClient.GetServerTimeAsync();
        Assert.Equal(1700000000L, time.ServerTimeSeconds);
        Assert.Equal(2, get503Handler.CallCount);

        // GET retries on transport exception and succeeds.
        var transportHandler = new ScriptedHandler();
        transportHandler.EnqueueException(new HttpRequestException("transient network drop"));
        transportHandler.Enqueue(HttpStatusCode.OK, """[]""");
        using var transportClient = CreateClient(transportHandler, maxRetries: 2);
        var balances = await transportClient.GetBalancesAsync();
        Assert.Empty(balances);
        Assert.Equal(2, transportHandler.CallCount);

        // M4 & LOW-1: GET retries on per-attempt timeout (TaskCanceledException AND raw OperationCanceledException during stream read).
        var timeoutHandler = new ScriptedHandler();
        timeoutHandler.EnqueueException(new TaskCanceledException("per-attempt timeout"));
        timeoutHandler.EnqueueResponse(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ThrowingReadStreamContent(new OperationCanceledException("stream read timed out")),
        });
        timeoutHandler.Enqueue(HttpStatusCode.OK, """{"server_time":1700000000}""");
        using var timeoutClient = CreateClient(timeoutHandler, maxRetries: 2);
        var afterTimeout = await timeoutClient.GetServerTimeAsync();
        Assert.Equal(1700000000L, afterTimeout.ServerTimeSeconds);
        Assert.Equal(3, timeoutHandler.CallCount);

        // Caller cancellation must NOT be retried even for GET.
        var callerCancelHandler = new ScriptedHandler();
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        callerCancelHandler.EnqueueException(new TaskCanceledException("caller cancelled", null, callerCts.Token));
        using var callerCancelClient = CreateClient(callerCancelHandler, maxRetries: 2);
        await Assert.ThrowsAsync<TaskCanceledException>(() => callerCancelClient.GetServerTimeAsync(callerCts.Token));
        Assert.Equal(1, callerCancelHandler.CallCount);

        // POST does NOT retry on 503 or timeout.
        var post503Handler = new ScriptedHandler();
        post503Handler.Enqueue(HttpStatusCode.ServiceUnavailable, """{"type":"about:blank","title":"Unavailable","status":503,"detail":"Try later","code":"unavailable"}""");
        using var post503Client = CreateClient(post503Handler, maxRetries: 2);
        var apiEx = await Assert.ThrowsAsync<PaymosApiException>(() => post503Client.CancelInvoiceAsync("inv_1", "reason"));
        Assert.Equal("unavailable", apiEx.Kind);
        Assert.Equal(1, post503Handler.CallCount);

        var postTimeoutHandler = new ScriptedHandler();
        postTimeoutHandler.EnqueueException(new TaskCanceledException("per-attempt timeout"));
        using var postTimeoutClient = CreateClient(postTimeoutHandler, maxRetries: 2);
        await Assert.ThrowsAsync<TaskCanceledException>(() => postTimeoutClient.CancelInvoiceAsync("inv_1", "reason"));
        Assert.Equal(1, postTimeoutHandler.CallCount);

        // POST DOES retry on 429 honoring Retry-After.
        var post429Handler = new ScriptedHandler();
        post429Handler.Enqueue(
            HttpStatusCode.TooManyRequests,
            """{"type":"about:blank","title":"Too Many Requests","status":429,"detail":"Slow down","code":"rate_limited"}""",
            h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero));
        post429Handler.Enqueue(HttpStatusCode.OK, SampleInvoiceJson);
        using var post429Client = CreateClient(post429Handler, maxRetries: 2);
        var cancelled = await post429Client.CancelInvoiceAsync("inv_prod_1", "reason");
        Assert.Equal("inv_prod_1", cancelled.InvoiceId);
        Assert.Equal(2, post429Handler.CallCount);
    }

    [Fact]
    public async Task ProblemDetailsAndErrorSummaryTruncation_Respects512CharLimit()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(
            HttpStatusCode.BadRequest,
            """{"type":"about:blank","title":"Bad Request","status":400,"detail":"Validation failed.","code":"validation_failed","errors":[{"code":"field_required","field":"address","message":"Required."}]}""");
        handler.Enqueue(HttpStatusCode.BadGateway, "<html>" + new string('A', 2000) + "</html>");

        using var client = CreateClient(handler, maxRetries: 0);
        var ex = await Assert.ThrowsAsync<PaymosApiException>(() => client.GetBalancesAsync());

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("validation", ex.Kind);
        Assert.Equal("validation_failed", ex.Code);
        Assert.Single(ex.Errors);
        Assert.Equal("field_required", ex.Errors[0].Code);
        Assert.Equal("address", ex.Errors[0].Field);

        var hugeEx = await Assert.ThrowsAsync<PaymosApiException>(() => client.GetBalancesAsync());
        Assert.Equal(502, hugeEx.StatusCode);
        Assert.True(hugeEx.Message.Length <= 512 + 30);
        Assert.EndsWith("...", hugeEx.Message, StringComparison.Ordinal);
    }

    private static PaymosApiClient CreateClient(ScriptedHandler handler, int maxRetries = 0) =>
        new(
            apiKey: "pk_test_key",
            apiSecret: "sk_test_secret",
            baseUrl: "https://api.paymos.io",
            handler: handler,
            timeProvider: new FixedTimeProvider(),
            maxRetries: maxRetries,
            baseDelay: TimeSpan.Zero);

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1700000000);
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _steps = new();
        public int CallCount { get; private set; }
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<string> Timestamps { get; } = [];
        public List<string> Authorizations { get; } = [];
        public List<string> UserAgents { get; } = [];

        public void Enqueue(HttpStatusCode status, string body, Action<HttpResponseHeaders>? configureHeaders = null)
        {
            _steps.Enqueue(() =>
            {
                var response = new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                configureHeaders?.Invoke(response.Headers);
                return response;
            });
        }

        public void EnqueueResponse(Func<HttpResponseMessage> factory)
        {
            _steps.Enqueue(factory);
        }

        public void EnqueueException(Exception ex)
        {
            _steps.Enqueue(() => throw ex);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            Requests.Add($"{request.Method.Method} {request.RequestUri!.PathAndQuery}");
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            Timestamps.Add(request.Headers.GetValues(PaymosConstants.TimestampHeaderName).Single());
            Authorizations.Add(request.Headers.GetValues("Authorization").Single());
            UserAgents.Add(request.Headers.UserAgent.ToString());

            if (_steps.Count == 0)
                throw new InvalidOperationException("No scripted HTTP response configured.");

            return _steps.Dequeue().Invoke();
        }
    }

    private sealed class ThrowingReadStreamContent(Exception exception) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingStream(exception));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw exception;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
