using System;
using System.Collections.Generic;

namespace Rejoin.Data;

public partial class Certification
{
    public string SalesforceId { get; set; } = null!;

    public string Name { get; set; } = null!;

    public string MemberId { get; set; } = null!;

    public string CertificateType { get; set; } = null!;

    public DateOnly IssuedOn { get; set; }

    public string? Status { get; set; }

    public decimal? CreditHours { get; set; }

    public DateOnly? ExpiresOn { get; set; }

    public DateTime SalesforceModifiedAt { get; set; }

    public bool IsDeleted { get; set; }

    public virtual Member Member { get; set; } = null!;

    public virtual ICollection<Outbox> Outboxes { get; set; } = new List<Outbox>();
}
