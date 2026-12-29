using System;
using System.Collections.Generic;

namespace Rejoin.Data;

public partial class Member
{
    public string SalesforceId { get; set; } = null!;

    public string? FirstName { get; set; }

    public string LastName { get; set; } = null!;

    public string? Email { get; set; }

    public string? Country { get; set; }

    public DateTime SalesforceModifiedAt { get; set; }

    public bool IsDeleted { get; set; }

    public virtual ICollection<Certification> Certifications { get; set; } = new List<Certification>();
}
