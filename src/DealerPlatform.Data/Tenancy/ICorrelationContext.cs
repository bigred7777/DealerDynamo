namespace DealerPlatform.Data.Tenancy;

/// <summary>The correlation id of the current request or message (header X-Correlation-Id).</summary>
public interface ICorrelationContext
{
    Guid CorrelationId { get; }
}
