namespace WebhookRelay.Core.Entities;

public class Tenant
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public byte[] ApiKeyHash { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }

    public ICollection<Endpoint> Endpoints { get; set; } = new List<Endpoint>();
    public ICollection<Event> Events { get; set; } = new List<Event>();
}
