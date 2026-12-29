using System;
using System.Collections.Generic;

namespace Rejoin.Data;

public partial class ChangeLog
{
    public long Id { get; set; }

    public byte[] ReplayId { get; set; } = null!;

    public string RecordId { get; set; } = null!;

    public string Entity { get; set; } = null!;

    public string ChangeType { get; set; } = null!;

    public string ChangedFields { get; set; } = null!;

    public DateTime CommittedAt { get; set; }

    public DateTime AppliedAt { get; set; }
}
