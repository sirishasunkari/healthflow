using Azure.Messaging.ServiceBus;
using HealthFlow.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Messaging;

/// <summary>
/// Background loop started with the app (nobody calls it). Publishes unsent outbox rows to Service Bus and marks them sent.
/// A crash after sending but before marking means the row is sent again: delivery is at-least-once.
/// </summary>
public class OutboxRelay(
    IServiceScopeFactory scopeFactory,
    ServiceBusClient client,
    ServiceBusSettings settings,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sender = client.CreateSender(settings.QueueName);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<HealthFlowDbContext>();

                // Unsent rows, oldest first, in small batches.
                var unsent = await db.OutboxMessages
                    .Where(m => m.SentAtUtc == null)
                    .OrderBy(m => m.CreatedAtUtc)
                    .Take(50)
                    .ToListAsync(stoppingToken);

                foreach (var row in unsent)
                {
                    await sender.SendMessageAsync(
                        new ServiceBusMessage(row.Payload)
                        {
                            // Operation id: lets duplicates be recognised.
                            MessageId = row.Id.ToString(),
                            // hospital:patient: Service Bus keeps this patient's messages in order.
                            SessionId = row.SessionId,
                            ContentType = "application/json",
                        },
                        stoppingToken);

                    // A crash between the send above and this save means the row is sent again next loop.
                    row.SentAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(stoppingToken);
                    logger.LogInformation("Relayed outbox message {MessageId} (session {SessionId})", row.Id, row.SessionId);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Rows stay unsent and are retried on the next loop.
                logger.LogWarning(ex, "Outbox relay pass failed; will retry");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }
}
