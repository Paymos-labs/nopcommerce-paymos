using System.Text.Json;
using System.Text.Json.Serialization;

namespace Paymos.Nop.Core;

public sealed record PaymosInvoiceProduct
{
    public required string Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    public required int Quantity { get; init; }

    public required string UnitAmount { get; init; }
}

public sealed record PaymosCreateInvoiceRequest
{
    public required string ProjectId { get; init; }
    public required string Amount { get; init; }
    public required string Currency { get; init; }
    public required string ExternalOrderId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Network { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte? CustomerFeePercent { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PaymosInvoiceProduct>? Products { get; init; }
}

public sealed record PaymosInvoiceOrder
{
    public required string ExternalId { get; init; }
    public string? ClientId { get; init; }
    public required string Amount { get; init; }
    public required string Currency { get; init; }
    public string? Network { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PaymosInvoiceProduct>? Products { get; init; }
}

public sealed record PaymosInvoiceTransfer
{
    public required string TxHash { get; init; }
    public required string Amount { get; init; }
    public required string Status { get; init; }
    public required long CreatedAt { get; init; }
    public long? ConfirmedAt { get; init; }
    public int? RequiredConfirmations { get; init; }
    public long? EstimatedConfirmationAt { get; init; }
    public string? ExplorerUrl { get; init; }
}

public sealed record PaymosInvoicePayment
{
    public required string Currency { get; init; }
    public required string Network { get; init; }
    public long ChainId { get; init; }
    public string? ContractAddress { get; init; }
    public required string Expected { get; init; }
    public string? Address { get; init; }
    public string? ExchangeRate { get; init; }
    public string? Paid { get; init; }
    public string? Remaining { get; init; }
    public string? Fee { get; init; }
    public string? Net { get; init; }
    public IReadOnlyList<PaymosInvoiceTransfer>? Transfers { get; init; }
}

public sealed record PaymosInvoice
{
    public required string InvoiceId { get; init; }
    public required string ProjectId { get; init; }
    public required string Status { get; init; }
    public required bool IsFinal { get; init; }
    public required bool IsTest { get; init; }
    public required string PaymentUrl { get; init; }
    public required PaymosInvoiceOrder Order { get; init; }
    public PaymosInvoicePayment? Payment { get; init; }
    public required long CreatedAt { get; init; }
    public required long UpdatedAt { get; init; }
    public long? ExpiresAt { get; init; }
    public long? CompletedAt { get; init; }
    public long? PaidLateAt { get; init; }
}

[JsonConverter(typeof(PaymosRefundModeJsonConverter))]
public enum PaymosRefundMode
{
    Full,
    Overpayment,
}

public sealed record PaymosCreateRefundRequest
{
    public required string InvoiceId { get; init; }
    public required PaymosRefundMode Mode { get; init; }
    public required string ExternalOrderId { get; init; }
}

public sealed record PaymosRefund
{
    public string? Type { get; init; }
    public string? ProjectId { get; init; }
    public required string WithdrawalId { get; init; }
    public required string InvoiceId { get; init; }
    public required PaymosRefundMode Mode { get; init; }
    public required string ExternalOrderId { get; init; }
    public required string Status { get; init; }
    public required bool IsFinal { get; init; }
    public required bool IsTest { get; init; }
    public required string Amount { get; init; }
    public string? Fee { get; init; }
    public required string Currency { get; init; }
    public required string Network { get; init; }
    public required string DestinationAddress { get; init; }
    public required string FirstSender { get; init; }
    public string? TxHash { get; init; }
    public string? ExplorerUrl { get; init; }
    public required long CreatedAt { get; init; }
    public long? CompletedAt { get; init; }
    public long? FailedAt { get; init; }
    public long? CancelledAt { get; init; }
}

public sealed record PaymosBalance
{
    public required string Currency { get; init; }
    public required string Available { get; init; }
}

public sealed record PaymosServerTime
{
    [JsonPropertyName("server_time")]
    public required long ServerTimeSeconds { get; init; }
}

public sealed record PaymosWebhookEvent
{
    public required string EventId { get; init; }
    public required string EventType { get; init; }
    public required int Version { get; init; }
    public required long OccurredAt { get; init; }
    public required JsonElement Data { get; init; }
}

internal sealed class PaymosRefundModeJsonConverter : JsonConverter<PaymosRefundMode>
{
    public override PaymosRefundMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetString() switch
        {
            "full" => PaymosRefundMode.Full,
            "overpayment" => PaymosRefundMode.Overpayment,
            var other => throw new JsonException($"Unknown refund mode: {other}."),
        };

    public override void Write(Utf8JsonWriter writer, PaymosRefundMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            PaymosRefundMode.Full => "full",
            PaymosRefundMode.Overpayment => "overpayment",
            _ => throw new JsonException($"Unknown refund mode: {value}."),
        });
}
