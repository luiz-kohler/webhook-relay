namespace WebhookRelay.Core.Entities;

public class Endpoint
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Url { get; set; } = null!;
    public byte[] Secret { get; set; } = null!;
    public byte[]? OldSecret { get; set; }
    public DateTimeOffset? OldSecretExpiresAt { get; set; }
    public string[] EventTypes { get; set; } = [];
    public int RatePerSec { get; set; } = 5;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }

    public Tenant Tenant { get; set; } = null!;
}
