using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Rejoin.Data;

public class RejoinDbContext(DbContextOptions<RejoinDbContext> options) : DbContext(options)
{
    public DbSet<Member> Members => Set<Member>();
    public DbSet<Certification> Certifications => Set<Certification>();
    public DbSet<ChangeLogEntry> ChangeLog => Set<ChangeLogEntry>();
    public DbSet<StreamState> StreamState => Set<StreamState>();

    // All times are UTC, with the milliseconds that Salesforce sends.
    protected override void ConfigureConventions(ModelConfigurationBuilder configuration) =>
        configuration.Properties<DateTime>().HavePrecision(3).HaveConversion<UtcConverter>();

    protected override void OnModelCreating(ModelBuilder model) =>
        model.Entity<Certification>()
            .HasOne<Member>()
            .WithMany()
            .HasForeignKey(c => c.MemberId)
            .OnDelete(DeleteBehavior.NoAction);
}

// SQL Server does not store the Kind, so it is set again on reading.
public class UtcConverter() : ValueConverter<DateTime, DateTime>(
    time => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time,
    time => DateTime.SpecifyKind(time, DateTimeKind.Utc));
