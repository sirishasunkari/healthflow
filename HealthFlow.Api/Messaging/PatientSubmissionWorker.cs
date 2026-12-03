using System.Text.Json;
using Azure.Messaging.ServiceBus;
using HealthFlow.Api.Contracts;
using HealthFlow.Api.Processing;

namespace HealthFlow.Api.Messaging;

/// <summary>
/// Background worker started with the app. Receives messages from the session-enabled queue:
/// one patient's messages in order, one at a time; different patients in parallel.
/// Completes a message only after processing succeeds; otherwise abandons it so Service Bus redelivers it
/// (after MaxDeliveryCount attempts it moves to the dead-letter queue).
/// </summary>
public class PatientSubmissionWorker(
    IServiceScopeFactory scopeFactory,
    ServiceBusClient client,
    ServiceBusSettings settings,
    ILogger<PatientSubmissionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var processor = client.CreateSessionProcessor(settings.QueueName, new ServiceBusSessionProcessorOptions
        {
            // Remove a message only after processing succeeds (we call CompleteMessageAsync ourselves).
            AutoCompleteMessages = false,
            // Up to 8 patients processed in parallel.
            MaxConcurrentSessions = 8,
            // Within one patient, one message at a time, in order.
            MaxConcurrentCallsPerSession = 1,
        });

        // Called by the Service Bus SDK for each received message; errors from the connection go to ProcessErrorAsync.
        processor.ProcessMessageAsync += HandleMessageAsync;
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError(args.Exception, "Service Bus error ({Source})", args.ErrorSource);
            return Task.CompletedTask;
        };

        await processor.StartProcessingAsync(stoppingToken);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }

        await processor.StopProcessingAsync();
    }

    private async Task HandleMessageAsync(ProcessSessionMessageEventArgs args)
    {
        try
        {
            var submission = JsonSerializer.Deserialize<PatientSubmission>(args.Message.Body.ToString())!;
            logger.LogInformation(
                "Processing operation {OperationId} (session {SessionId}, delivery {DeliveryCount})",
                submission.OperationId, args.SessionId, args.Message.DeliveryCount);

            // A new DI scope per message: its own DbContext, like one HTTP request gets.
            using var scope = scopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<PatientProcessor>();
            await processor.ProcessAsync(submission, args.CancellationToken);

            // Success: remove the message from the queue.
            await args.CompleteMessageAsync(args.Message, args.CancellationToken);
        }
        catch (Exception ex)
        {
            // Transient failure (e.g. SQL down): put it back for redelivery; after MaxDeliveryCount it goes to the dead-letter queue.
            logger.LogWarning(ex, "Processing failed for message {MessageId}; abandoning for retry", args.Message.MessageId);
            await args.AbandonMessageAsync(args.Message);
        }
    }
}
