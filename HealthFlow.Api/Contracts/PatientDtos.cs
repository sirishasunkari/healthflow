using System.ComponentModel.DataAnnotations;
using HealthFlow.Api.Data;

namespace HealthFlow.Api.Contracts;

/// <summary>
/// JSON body of PUT /api/hospitals/{hospitalId}/patients/{patientId}.
/// ASP.NET Core fills it from the request JSON; [ApiController] returns 400 before the controller runs if a rule fails.
/// Properties are nullable so a missing field is detected by [Required] instead of silently becoming a default value.
/// </summary>
public class UpsertPatientRequest
{
    [Required, StringLength(100, MinimumLength = 1)]
    public string? FirstName { get; set; }

    [Required, StringLength(100, MinimumLength = 1)]
    public string? LastName { get; set; }

    [Required]
    public DateOnly? DateOfBirth { get; set; }
}

/// <summary>
/// JSON returned for a patient record. Serialized with camelCase names (hospitalId, patientId, ...).
/// Separate from the entity so the API contract does not change when the table does.
/// </summary>
public record PatientResponse(
    string HospitalId,
    string PatientId,
    string FirstName,
    string LastName,
    DateOnly DateOfBirth,
    DateTime UpdatedAtUtc)
{
    public static PatientResponse From(PatientRecord record) => new(
        record.HospitalId,
        record.HospitalPatientId,
        record.FirstName,
        record.LastName,
        record.DateOfBirth,
        record.UpdatedAtUtc);
}
