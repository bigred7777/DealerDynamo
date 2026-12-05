namespace DealerPlatform.Data.Auditing;

/// <summary>Facts about the current request that the audit trail records. Null outside HTTP.</summary>
public interface IRequestInfo
{
    string? IpAddress { get; }
}
