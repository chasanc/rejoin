using System;
using System.Collections.Generic;

namespace Rejoin.Data;

public partial class Outbox
{
    public long Id { get; set; }

    public string CertificationId { get; set; } = null!;

    public string State { get; set; } = null!;

    public int Attempts { get; set; }

    public DateTime NextAttemptAt { get; set; }

    public string? LastError { get; set; }

    public DateTime CreatedAt { get; set; }

    public virtual Certification Certification { get; set; } = null!;
}
