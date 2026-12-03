using HealthFlow.Api.Contracts;
using HealthFlow.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Processing;

/// <summary>
/// The slow part of a submission, run by the worker (never inside the HTTP request):
/// idempotency check, simulated validation/enrichment, business rules, then a versioned upsert
/// and the final operation status in one transaction.
/// </summary>
public class PatientProcessor(HealthFlowDbContext db, IConfiguration configuration, ILogger<PatientProcessor> logger)
{
    public async Task ProcessAsync(PatientSubmission submission, CancellationToken cancellationToken)
    {
        var operation = await db.Operations.SingleOrDefaultAsync(o => o.Id == submission.OperationId, cancellationToken);
        if (operation is null || operation.Status != OperationStatus.Pending)
        {
            // Duplicate delivery (at-least-once): already processed, so do nothing.
            logger.LogInformation("Skipping operation {OperationId}: not pending", submission.OperationId);
            return;
        }

        // Stand-in for 5–30 s of real work (reference-data checks, enrichment). Done before the transaction so no locks are held.
        var delaySeconds = configuration.GetValue("Processing:DelaySeconds", 0);
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);

        // Business rules: a failure here is final (Failed + reasons), not retried.
        var errors = Validate(submission);

        // The record change and the operation status are saved together, or not at all.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        if (errors.Count > 0)
        {
            operation.Status = OperationStatus.Failed;
            operation.Errors = string.Join("; ", errors);
        }
        else
        {
            await UpsertIfNewerAsync(submission, cancellationToken);
            operation.Status = OperationStatus.Succeeded;
        }

        operation.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Business rules that need more than the request shape. Failures are final (not retried).
    /// </summary>
    private static List<string> Validate(PatientSubmission submission)
    {
        var errors = new List<string>();
        if (submission.DateOfBirth > DateOnly.FromDateTime(DateTime.UtcNow))
        {
            errors.Add("dateOfBirth is in the future");
        }

        return errors;
    }

    /// <summary>
    /// Atomic conditional update: only a newer version changes the row, so an older update never overwrites a newer one.
    /// </summary>
    private async Task UpsertIfNewerAsync(PatientSubmission s, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        // Runs: UPDATE PatientRecords SET ... WHERE HospitalId = @h AND HospitalPatientId = @p AND Version < @newVersion
        var updated = await db.PatientRecords
            .Where(p => p.HospitalId == s.HospitalId && p.HospitalPatientId == s.PatientId && p.Version < s.Version)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.FirstName, s.FirstName)
                .SetProperty(p => p.LastName, s.LastName)
                .SetProperty(p => p.DateOfBirth, s.DateOfBirth)
                .SetProperty(p => p.Version, s.Version)
                .SetProperty(p => p.UpdatedAtUtc, now),
                cancellationToken);

        if (updated > 0)
        {
            return;
        }

        var exists = await db.PatientRecords.AnyAsync(
            p => p.HospitalId == s.HospitalId && p.HospitalPatientId == s.PatientId, cancellationToken);
        if (exists)
        {
            logger.LogInformation("Operation {OperationId}: version {Version} is not newer; superseded", s.OperationId, s.Version);
            return;
        }

        // No row yet for this patient: first version, so insert it (saved with the status in the transaction above).
        db.PatientRecords.Add(new PatientRecord
        {
            HospitalId = s.HospitalId,
            HospitalPatientId = s.PatientId,
            FirstName = s.FirstName,
            LastName = s.LastName,
            DateOfBirth = s.DateOfBirth,
            Version = s.Version,
            UpdatedAtUtc = now,
        });
    }
}
