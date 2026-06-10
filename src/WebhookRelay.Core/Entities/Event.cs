namespace WebhookRelay.Core.Entities;

public class Event
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string EventType { get; set; } = null!;
    public string Payload { get; set; } = "{}";
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Tenant Tenant { get; set; } = null!;
    public ICollection<Delivery> Deliveries { get; set; } = new List<Delivery>();
}
