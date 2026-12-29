using System;
using System.Collections.Generic;

namespace Rejoin.Data;

public partial class StreamState
{
    public string Topic { get; set; } = null!;

    public byte[]? ReplayId { get; set; }
}
