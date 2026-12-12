using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WoD.Sdk.Beta.Be.Data.Abstractions;
using WoD.Sdk.Beta.Be.Messaging.Serialization.Serializers;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>Represents an outgoing event staged in the transactional outbox.</summary>
public sealed class OutboxMessageEntity : IEntityWithId<Guid>, IHasTableName
{
    /// <summary>The outbox table name.</summary>
    public static string TableName => "outbox_messages";

    /// <summary>Row id (also the transport message id).</summary>
    public Guid Id { get; set; }

    /// <summary>Logical event type/name used to resolve the CLR type on dispatch.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Serialized event body.</summary>
    public byte[] Payload { get; set; } = [];

    /// <summary>
    /// Format of <see cref="Payload"/> — the staging <c>IMessageSerializer</c>'s content type (e.g. <c>application/json</c>),
    /// mirroring the content type the transport carries on the wire envelope. Dispatch compares it against the registered
    /// serializer so a payload written in another format fails loudly instead of deserializing to garbage. Empty on rows
    /// written before the column existed (comparison is then skipped).
    /// </summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>When the event was produced (UTC).</summary>
    public DateTimeOffset OccurredOnUtc { get; set; }

    /// <summary>Serialized headers (JSON) attached on dispatch.</summary>
    public string HeadersJson { get; set; } = "{}";

    /// <summary>When the row was successfully dispatched; null while pending.</summary>
    public DateTimeOffset? ProcessedOnUtc { get; set; }

    /// <summary>Dispatch attempt count.</summary>
    public int Attempts { get; set; }

    /// <summary>When the row is next due for dispatch (UTC) after a failed attempt (exponential backoff with jitter); null means due now.</summary>
    public DateTimeOffset? NextAttemptOnUtc { get; set; }

    /// <summary>Last dispatch error, if any.</summary>
    public string? Error { get; set; }
}
