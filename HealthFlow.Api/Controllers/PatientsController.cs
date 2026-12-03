using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using HealthFlow.Api.Contracts;
using HealthFlow.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Controllers;

/// <summary>
/// HTTP entry point for patient records. Routing (from the attributes below) picks a method;
/// DI supplies the DbContext; DTOs in Contracts define the JSON in and out.
/// </summary>
[ApiController]
[Route("api/hospitals/{hospitalId}/patients/{patientId}")]
public class PatientsController(HealthFlowDbContext db) : ControllerBase
{
    /// <summary>
    /// GET: 200 with the record, or 404 when this hospital has no such patient.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<PatientResponse>> Get(
        [StringLength(50)] string hospitalId,
        [StringLength(50)] string patientId,
        CancellationToken cancellationToken)
    {
        var record = await db.PatientRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(
                p => p.HospitalId == hospitalId && p.HospitalPatientId == patientId,
                cancellationToken);

        return record is null ? NotFound() : PatientResponse.From(record);
    }

    /// <summary>
    /// GET: all patients of one hospital. 200 with a JSON array (empty when none).
    /// The leading "/" in the route replaces the class route, which ends in {patientId}.
    /// </summary>
    [HttpGet("/api/hospitals/{hospitalId}/patients")]
    public async Task<ActionResult<IEnumerable<PatientResponse>>> List(
        [StringLength(50)] string hospitalId,
        CancellationToken cancellationToken)
    {
        // Read-only: AsNoTracking skips the change tracker. The query runs as SQL only at ToListAsync.
        var records = await db.PatientRecords
            .AsNoTracking()
            .Where(p => p.HospitalId == hospitalId)
            .ToListAsync(cancellationToken);

        return records.Select(PatientResponse.From).ToList();
    }

    /// <summary>
    /// PUT (intake): fast checks only, then saves the Operation (Pending) and an Outbox message in ONE transaction
    /// and returns 202 with the operation id. The slow processing happens later in the worker.
    /// It never calls the queue directly (that would be a dual write).
    /// </summary>
    [HttpPut]
    public async Task<ActionResult<OperationResponse>> Put(
        [StringLength(50)] string hospitalId,
        [StringLength(50)] string patientId,
        UpsertPatientRequest request,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var operation = new Operation
        {
            Id = Guid.NewGuid(),
            HospitalId = hospitalId,
            HospitalPatientId = patientId,
            Status = OperationStatus.Pending,
            CreatedAtUtc = now,
        };

        var submission = new PatientSubmission(
            operation.Id,
            hospitalId,
            patientId,
            request.Version!.Value,
            request.FirstName!,
            request.LastName!,
            request.DateOfBirth!.Value);

        db.Operations.Add(operation);
        db.OutboxMessages.Add(new OutboxMessage
        {
            // Same id as the operation: it becomes the Service Bus MessageId, used to recognise duplicates.
            Id = operation.Id,
            // Groups one patient's messages so Service Bus delivers them in order, one at a time.
            SessionId = $"{hospitalId}:{patientId}",
            // The full submission travels in the message, so the worker needs nothing else from the API.
            Payload = JsonSerializer.Serialize(submission),
            CreatedAtUtc = now,
        });

        // ONE transaction: both rows are saved, or neither.
        await db.SaveChangesAsync(cancellationToken);

        // 202 Accepted + Location: /api/operations/{id}. The hospital polls that URL for the result.
        return AcceptedAtAction(
            nameof(OperationsController.Get),
            "Operations",
            new { operationId = operation.Id },
            OperationResponse.From(operation));
    }
}