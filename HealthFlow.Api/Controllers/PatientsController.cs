using System.ComponentModel.DataAnnotations;
using HealthFlow.Api.Contracts;
using HealthFlow.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Controllers;

/// <summary>
/// HTTP entry point for patient records. Routing (from the attributes below) picks a method;
/// DI supplies the DbContext; DTOs in Contracts define the JSON in and out.
/// </summary>
[ApiController]
[Route("api/hospitals/{hospitalId}/patients/{patientId}")]
public class PatientsController(HealthFlowDbContext db, IConfiguration configuration) : ControllerBase
{
    // SQL Server error numbers for a duplicate key: the unique index on (HospitalId, HospitalPatientId) rejected an insert.
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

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
    /// PUT (idempotent upsert): 201 when created, 200 when updated, 409 when a concurrent create won the race.
    /// </summary>
    [HttpPut]
    public async Task<ActionResult<PatientResponse>> Put(
        [StringLength(50)] string hospitalId,
        [StringLength(50)] string patientId,
        UpsertPatientRequest request,
        CancellationToken cancellationToken)
    {
        var record = await db.PatientRecords.SingleOrDefaultAsync(
            p => p.HospitalId == hospitalId && p.HospitalPatientId == patientId,
            cancellationToken);

        var isNew = record is null;
        // Not found: create a tracked entity (INSERT). Found: the loaded entity is tracked, so field changes become an UPDATE.
        if (record is null)
        {
            record = new PatientRecord { HospitalId = hospitalId, HospitalPatientId = patientId };
            db.PatientRecords.Add(record);
        }

        record.FirstName = request.FirstName!;
        record.LastName = request.LastName!;
        record.DateOfBirth = request.DateOfBirth!.Value;
        record.UpdatedAtUtc = DateTime.UtcNow;

        // Milestone 2.1 experiment: stands in for 5–30 s of real validation and enrichment, done while the caller waits.
        var processingDelaySeconds = configuration.GetValue("Processing:DelaySeconds", 0);
        await Task.Delay(TimeSpan.FromSeconds(processingDelaySeconds), cancellationToken);

        try
        {
            // EF Core sends the INSERT or UPDATE in one transaction.
            await db.SaveChangesAsync(cancellationToken);
        }
        // Two requests created the same new patient at once; the database kept one row and rejected this one.
        catch (DbUpdateException ex) when (isNew && ex.InnerException is SqlException
        {
            Number: UniqueIndexViolation or UniqueConstraintViolation
        })
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The record was created by a concurrent request. Retry the PUT to update it.");
        }

        var response = PatientResponse.From(record);
        // 201 adds a Location header pointing at the GET URL for the new record.
        return isNew
            ? CreatedAtAction(nameof(Get), new { hospitalId, patientId }, response)
            : Ok(response);
    }
}
