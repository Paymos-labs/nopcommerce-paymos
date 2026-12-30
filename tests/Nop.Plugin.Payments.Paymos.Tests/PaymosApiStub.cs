using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Nop.Plugin.Payments.Paymos.Services;
using Paymos.Nop.Core;

namespace Nop.Plugin.Payments.Paymos.Tests;

/// <summary>
/// The part of the Paymos Merchant API the plugin talks to, kept in memory. Like the real one it is idempotent by
/// external_order_id, so a test can count how many invoices and refunds exist on the Paymos side, not how many calls were made.
/// </summary>
public sealed class PaymosApiStub : HttpMessageHandler, IPaymosClientFactory
{
    public Dictionary<string, JsonObject> Invoices { get; } = [];

    public Dictionary<string, JsonObject> Refunds { get; } = [];

    public List<string> Calls { get; } = [];

    /// <summary>The status a newly created refund gets.</summary>
    public string NewRefundStatus { get; set; } = "created";

    /// <summary>Whether newly created invoices report <c>is_test=true</c> (Sandbox) or <c>false</c> (Live).</summary>
    public bool NextInvoiceIsTest { get; set; } = true;

    /// <summary>Optional forced HTTP status error returned for calls to simulate <see cref="PaymosApiException"/>.</summary>
    public HttpStatusCode? ForcedErrorStatus { get; set; }

    /// <summary>Optional RFC 9457 error code paired with <see cref="ForcedErrorStatus"/>.</summary>
    public string ForcedErrorCode { get; set; } = "api_error";

    /// <summary>Runs after the API has done its work; may throw or return another response, as a broken network would.</summary>
    public Func<string, CancellationToken, Task<HttpResponseMessage?>>? BreakResponse { get; set; }

    public TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public void SimulateHttpError(HttpStatusCode statusCode, string code = "api_error")
    {
        ForcedErrorStatus = statusCode;
        ForcedErrorCode = code;
    }

    public void ClearHttpError()
    {
        ForcedErrorStatus = null;
        ForcedErrorCode = "api_error";
    }

    public PaymosApiClient CreateClient(PaymosPaymentSettings settings) =>
        new(settings.ApiKey, settings.ApiSecret, settings.BaseUrl, handler: this, timeout: ClientTimeout, maxRetries: 0);

    public void SetInvoiceStatus(string invoiceId, string status) => Invoices[invoiceId]["status"] = status;

    public void SetRefundStatus(string withdrawalId, string status)
    {
        Refunds[withdrawalId]["status"] = status;
        Refunds[withdrawalId]["is_final"] = status is "completed" or "failed" or "cancelled";
    }

    public string AddRefund(string invoiceId, string externalOrderId, string status, string mode = "full")
    {
        var withdrawalId = $"wdr_{Guid.NewGuid():N}";
        Refunds[withdrawalId] = new JsonObject
        {
            ["type"] = "refund",
            ["project_id"] = Invoices[invoiceId]["project_id"]!.GetValue<string>(),
            ["withdrawal_id"] = withdrawalId,
            ["invoice_id"] = invoiceId,
            ["mode"] = mode,
            ["external_order_id"] = externalOrderId,
            ["is_test"] = Invoices[invoiceId]["is_test"]!.GetValue<bool>(),
            ["amount"] = "99.50",
            ["currency"] = "USDT",
            ["network"] = "TRC20",
            ["destination_address"] = "TDestination",
            ["first_sender"] = "TDestination",
            ["created_at"] = 1_700_000_000,
        };
        SetRefundStatus(withdrawalId, status);
        return withdrawalId;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var call = $"{request.Method.Method} {path}";
        Calls.Add(call);

        var body = request.Content is null
            ? new JsonObject()
            : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();

        if (ForcedErrorStatus is { } forcedStatus)
            return ErrorResponse(forcedStatus, ForcedErrorCode);

        var response = Handle(request.Method.Method, path.Split('/', StringSplitOptions.RemoveEmptyEntries), body);

        return BreakResponse is not null && await BreakResponse(call, cancellationToken) is { } broken ? broken : response;
    }

    private HttpResponseMessage Handle(string method, string[] path, JsonObject body) => (method, path) switch
    {
        ("POST", ["v1", "invoices"]) => Json(CreateInvoice(body)),
        ("GET", ["v1", "invoices", var id]) when Invoices.TryGetValue(id, out var invoice) => Json(invoice),
        ("POST", ["v1", "invoices", var id, "cancel"]) when Invoices.TryGetValue(id, out var invoice) => Json(Cancel(invoice)),
        ("POST", ["v1", "refunds"]) => Json(CreateRefund(body)),
        ("GET", ["v1", "refunds", var id]) when Refunds.TryGetValue(id, out var refund) => Json(refund),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"code\":\"not_found\"}") },
    };

    private JsonObject CreateInvoice(JsonObject body)
    {
        var externalId = body["external_order_id"]!.GetValue<string>();
        var existing = Invoices.Values.SingleOrDefault(i => i["order"]!["external_id"]!.GetValue<string>() == externalId);
        if (existing is not null)
            return existing;

        var invoiceId = $"inv_{Guid.NewGuid():N}";
        return Invoices[invoiceId] = new JsonObject
        {
            ["invoice_id"] = invoiceId,
            ["project_id"] = body["project_id"]!.GetValue<string>(),
            ["status"] = "awaiting_client",
            ["is_final"] = false,
            ["is_test"] = NextInvoiceIsTest,
            ["payment_url"] = $"https://checkout.paymos.io/i/{invoiceId}",
            ["order"] = new JsonObject
            {
                ["external_id"] = externalId,
                ["amount"] = body["amount"]!.GetValue<string>(),
                ["currency"] = body["currency"]!.GetValue<string>(),
            },
            ["created_at"] = 1_700_000_000,
            ["updated_at"] = 1_700_000_000,
        };
    }

    private static JsonObject Cancel(JsonObject invoice)
    {
        invoice["status"] = "cancelled";
        return invoice;
    }

    private JsonObject CreateRefund(JsonObject body)
    {
        var externalId = body["external_order_id"]!.GetValue<string>();
        var existing = Refunds.Values.SingleOrDefault(r => r["external_order_id"]!.GetValue<string>() == externalId);
        return existing ?? Refunds[AddRefund(
            body["invoice_id"]!.GetValue<string>(),
            externalId,
            NewRefundStatus,
            body["mode"]!.GetValue<string>())];
    }

    private static HttpResponseMessage Json(JsonObject value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage ErrorResponse(HttpStatusCode statusCode, string code)
    {
        var problem = new JsonObject
        {
            ["type"] = $"{PaymosConstants.ErrorDocsBaseUrl}#{code}",
            ["title"] = statusCode.ToString(),
            ["status"] = (int)statusCode,
            ["detail"] = $"Simulated Paymos API {(int)statusCode} error ({code}).",
            ["code"] = code,
        };
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(problem.ToJsonString(), Encoding.UTF8, PaymosConstants.ProblemJsonMediaType),
        };
    }
}
