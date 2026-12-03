namespace HealthFlow.Api.Messaging;

/// <summary>
/// "ServiceBus" configuration section. FullyQualifiedNamespace is e.g. "my-namespace.servicebus.windows.net";
/// when it is empty, the relay and worker are not started and submissions stay Pending in the outbox.
/// Authentication uses the az CLI login in Development and managed identity in Azure; no keys.
/// </summary>
public class ServiceBusSettings
{
    public string? FullyQualifiedNamespace { get; set; }
    public string QueueName { get; set; } = "patient-submissions";
}
