namespace HealthFlow.Api.Data;

/// <summary>
/// A message waiting to be published to the queue. Saved in the same transaction as its Operation,
/// so the operation and its message exist together or not at all (transactional outbox).
/// The relay publishes rows with no SentAtUtc and then sets it.
/// </summary>
public class OutboxMessage
{
    /// <summary>Same value as the Operation id; used as the Service Bus MessageId.</summary>
    public Guid Id { get; set; }

    /// <summary>hospitalId:patientId — one patient's messages are processed in order, one at a time.</summary>
    public string SessionId { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
}
