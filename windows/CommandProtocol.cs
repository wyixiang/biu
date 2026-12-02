namespace PersonalTunnel;

internal sealed record SubscriptionQuota(long? RemainingBytes, long? TotalBytes, long? UsedBytes,
    bool Unlimited, DateTimeOffset? ExpiresAt, DateTimeOffset UpdatedAt, DateOnly? NextResetDate = null);

internal sealed record SubscriptionInfo(string Name, string SourceKind, int? NodeCount, DateTimeOffset UpdatedAt,
    string? BillingPeriod = null, string? QuotaPeriod = null);
