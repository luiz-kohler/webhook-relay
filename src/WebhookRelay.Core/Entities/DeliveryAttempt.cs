namespace WebhookRelay.Core.Entities;

public class DeliveryAttempt
{
    public long Id { get; set; }
    public Guid DeliveryId { get; set; }
    public int AttemptNo { get; set; }
    public int? ResponseCode { get; set; }
    public string? Error { get; set; }
    public int LatencyMs { get; set; }
    public DateTimeOffset AttemptedAt { get; set; }

    public Delivery Delivery { get; set; } = null!;
}
