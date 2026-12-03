namespace HealthFlow.Api.Data;

/// <summary>
/// One submitted update and its processing status (the hospital's "ticket").
/// Written as Pending by the intake API; set to Succeeded or Failed by the worker.
/// </summary>
public class Operation
{
    public Guid Id { get; set; }
    public string HospitalId { get; set; } = string.Empty;
    public string HospitalPatientId { get; set; } = string.Empty;
    public OperationStatus Status { get; set; }
    public string? Errors { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}

public enum OperationStatus
{
    Pending,
    Succeeded,
    Failed,
}
