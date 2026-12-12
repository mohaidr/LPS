using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Apis.Models;

public enum MetricsHistoryKind { Windowed, Cumulative }

/// <summary>Requests a bounded page of one iteration or host metric stream.</summary>
public sealed record MetricsHistoryRequest : IValidatableObject
{
    public Guid? IterationId { get; init; }
    public string? Host { get; init; }
    [EnumDataType(typeof(MetricsHistoryKind))]
    public MetricsHistoryKind Kind { get; init; }
    [Range(0, long.MaxValue)]
    public long AfterSequence { get; init; }
    [Range(1, long.MaxValue)]
    public long? FromSequence { get; init; }
    [Range(0, long.MaxValue)]
    public long? ThroughSequence { get; init; }
    public Guid? HistoryId { get; init; }
    [Range(1, 100)]
    public int Limit { get; init; } = 100;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (IterationId.HasValue == (Host is not null))
            yield return new("Specify exactly one iterationId or host.", [nameof(IterationId), nameof(Host)]);
        if (IterationId == Guid.Empty)
            yield return new("IterationId must not be empty.", [nameof(IterationId)]);
        if (Host is not null && (!Uri.TryCreate(Host, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)))
            yield return new("Host must be an HTTP(S) origin, such as https://example.com:443.", [nameof(Host)]);
        if (FromSequence.HasValue && ThroughSequence.HasValue && FromSequence > ThroughSequence)
            yield return new("FromSequence must not exceed ThroughSequence.", [nameof(FromSequence)]);
    }
}

/// <summary>Retained snapshots with stable replay bounds and pagination progress.</summary>
public sealed record MetricsHistoryResponse(
    Guid HistoryId,
    IReadOnlyList<JsonElement> Items,
    long FromSequence,
    long ThroughSequence,
    long NextSequence,
    bool HasMore,
    bool Truncated);
