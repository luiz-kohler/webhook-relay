namespace WebhookRelay.Core.Entities;

public class OutboxMessage
{
    public long Id { get; set; }
    public Guid DeliveryId { get; set; }
    public string Message { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
}
