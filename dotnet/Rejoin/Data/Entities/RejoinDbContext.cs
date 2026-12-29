using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;

namespace Rejoin.Data;

public partial class RejoinDbContext : DbContext
{
    public RejoinDbContext(DbContextOptions<RejoinDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<Certification> Certifications { get; set; }

    public virtual DbSet<ChangeLog> ChangeLogs { get; set; }

    public virtual DbSet<Member> Members { get; set; }

    public virtual DbSet<Outbox> Outboxes { get; set; }

    public virtual DbSet<StreamState> StreamStates { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Certification>(entity =>
        {
            entity.HasKey(e => e.SalesforceId);

            entity.ToTable(tb => tb.HasTrigger("TR_Certifications_Outbox"));

            entity.HasIndex(e => e.MemberId, "IX_Certifications_MemberId");

            entity.Property(e => e.SalesforceId)
                .HasMaxLength(18)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.CertificateType).HasMaxLength(255);
            entity.Property(e => e.CreditHours).HasColumnType("decimal(5, 1)");
            entity.Property(e => e.MemberId)
                .HasMaxLength(18)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.Name).HasMaxLength(80);
            entity.Property(e => e.SalesforceModifiedAt).HasPrecision(3);
            entity.Property(e => e.Status).HasMaxLength(255);

            entity.HasOne(d => d.Member).WithMany(p => p.Certifications)
                .HasForeignKey(d => d.MemberId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Certifications_Members");
        });

        modelBuilder.Entity<ChangeLog>(entity =>
        {
            entity.ToTable("ChangeLog");

            entity.HasIndex(e => new { e.ReplayId, e.RecordId }, "IX_ChangeLog_ReplayId_RecordId").IsUnique();

            entity.Property(e => e.AppliedAt).HasPrecision(3);
            entity.Property(e => e.ChangeType).HasMaxLength(20);
            entity.Property(e => e.CommittedAt).HasPrecision(3);
            entity.Property(e => e.Entity).HasMaxLength(80);
            entity.Property(e => e.RecordId)
                .HasMaxLength(18)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.ReplayId).HasMaxLength(128);
        });

        modelBuilder.Entity<Member>(entity =>
        {
            entity.HasKey(e => e.SalesforceId);

            entity.Property(e => e.SalesforceId)
                .HasMaxLength(18)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.Country).HasMaxLength(80);
            entity.Property(e => e.Email).HasMaxLength(80);
            entity.Property(e => e.FirstName).HasMaxLength(40);
            entity.Property(e => e.LastName).HasMaxLength(80);
            entity.Property(e => e.SalesforceModifiedAt).HasPrecision(3);
        });

        modelBuilder.Entity<Outbox>(entity =>
        {
            entity.ToTable("Outbox");

            entity.HasIndex(e => new { e.State, e.CertificationId }, "IX_Outbox_State_CertificationId");

            entity.Property(e => e.CertificationId)
                .HasMaxLength(18)
                .IsUnicode(false)
                .IsFixedLength();
            entity.Property(e => e.CreatedAt)
                .HasPrecision(3)
                .HasDefaultValueSql("(sysutcdatetime())", "DF_Outbox_CreatedAt");
            entity.Property(e => e.NextAttemptAt)
                .HasPrecision(3)
                .HasDefaultValueSql("(sysutcdatetime())", "DF_Outbox_NextAttemptAt");
            entity.Property(e => e.State)
                .HasMaxLength(10)
                .HasDefaultValue("Pending", "DF_Outbox_State");

            entity.HasOne(d => d.Certification).WithMany(p => p.Outboxes)
                .HasForeignKey(d => d.CertificationId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Outbox_Certifications");
        });

        modelBuilder.Entity<StreamState>(entity =>
        {
            entity.HasKey(e => e.Topic);

            entity.ToTable("StreamState");

            entity.Property(e => e.Topic).HasMaxLength(255);
            entity.Property(e => e.ReplayId).HasMaxLength(128);
        });

        OnModelCreatingPartial(modelBuilder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}
