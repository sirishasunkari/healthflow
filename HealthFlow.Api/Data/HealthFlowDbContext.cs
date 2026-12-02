using Microsoft.EntityFrameworkCore;

namespace HealthFlow.Api.Data;

/// <summary>
/// EF Core session with the HealthFlow database. Maps PatientRecord to the PatientRecords table.
/// Registered in Program.cs (AddDbContext) and injected into PatientsController, one instance per request.
/// </summary>
public class HealthFlowDbContext(DbContextOptions<HealthFlowDbContext> options) : DbContext(options)
{
    // The table. LINQ on this property is translated to SQL.
    public DbSet<PatientRecord> PatientRecords => Set<PatientRecord>();

    // Table rules EF Core cannot infer from the class: column sizes and the unique index.
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var patient = modelBuilder.Entity<PatientRecord>();
        patient.Property(p => p.HospitalId).HasMaxLength(50);
        patient.Property(p => p.HospitalPatientId).HasMaxLength(50);
        patient.Property(p => p.FirstName).HasMaxLength(100);
        patient.Property(p => p.LastName).HasMaxLength(100);

        // Only the database can guarantee uniqueness when two requests race.
        patient.HasIndex(p => new { p.HospitalId, p.HospitalPatientId }).IsUnique();
    }
}
