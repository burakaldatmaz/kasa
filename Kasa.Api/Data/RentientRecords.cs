namespace Kasa.Api.Data;

// Only imported rows have ownership records. Existing cash and fleet rows stay untouched.
public sealed class RentientReceipt
{
    public required string Key { get; set; }
    public required string Digest { get; set; }
    public required string Payload { get; set; }
    public DateTime ReceivedUtc { get; set; }
}

public sealed class RentientLine
{
    public int TransactionId { get; set; }
    public Transaction Transaction { get; set; } = null!;
    public int TenantId { get; set; }
    public int BranchId { get; set; }
    public required string SourceKey { get; set; }
    public int LineNumber { get; set; }
    public DateTime OccurredUtc { get; set; }
}

public sealed class RentientFleet
{
    public int FleetSnapshotId { get; set; }
    public int TenantId { get; set; }
    public int BranchId { get; set; }
    public long Revision { get; set; }
}
