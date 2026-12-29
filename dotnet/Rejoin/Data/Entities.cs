using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Rejoin.Data;

public class Member
{
    [Key, Column(TypeName = "char(18)")]
    public required string SalesforceId { get; set; }

    [MaxLength(40)]
    public string? FirstName { get; set; }

    [MaxLength(80)]
    public required string LastName { get; set; }

    [MaxLength(80)]
    public string? Email { get; set; }

    [MaxLength(80)]
    public string? Country { get; set; }

    public DateTime SalesforceModifiedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class Certification
{
    [Key, Column(TypeName = "char(18)")]
    public required string SalesforceId { get; set; }

    [MaxLength(80)]
    public required string Name { get; set; }

    [Column(TypeName = "char(18)")]
    public required string MemberId { get; set; }

    [MaxLength(255)]
    public required string CertificateType { get; set; }

    public DateOnly IssuedOn { get; set; }

    [MaxLength(255)]
    public string? Status { get; set; }

    [Precision(5, 1)]
    public decimal? CreditHours { get; set; }

    public DateOnly? ExpiresOn { get; set; }
    public DateTime SalesforceModifiedAt { get; set; }
    public bool IsDeleted { get; set; }
}

// The unique index is what stops an event from being applied twice.
[Index(nameof(ReplayId), nameof(RecordId), IsUnique = true)]
public class ChangeLogEntry
{
    public long Id { get; set; }

    [MaxLength(128)]
    public required byte[] ReplayId { get; set; }

    [Column(TypeName = "char(18)")]
    public required string RecordId { get; set; }

    [MaxLength(80)]
    public required string Entity { get; set; }

    [MaxLength(20)]
    public required string ChangeType { get; set; }

    // Field names only, never values.
    public required string ChangedFields { get; set; }

    public DateTime CommittedAt { get; set; }
    public DateTime AppliedAt { get; set; }
}

public class StreamState
{
    [Key, MaxLength(255)]
    public required string Topic { get; set; }

    [MaxLength(128)]
    public byte[]? ReplayId { get; set; }
}
