using Microsoft.EntityFrameworkCore;
using WebhookRelay.Core.Entities;

namespace WebhookRelay.Infrastructure.Persistence;

public class WebhookRelayDbContext(DbContextOptions<WebhookRelayDbContext> options)
    : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Endpoint> Endpoints => Set<Endpoint>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Tenant>(e =>
        {
            e.Property(x => x.Name).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        });

        b.Entity<Endpoint>(e =>
        {
            e.Property(x => x.Url).IsRequired();
            e.Property(x => x.EventTypes).HasColumnType("text[]");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => x.TenantId);
            e.HasOne(x => x.Tenant).WithMany(x => x.Endpoints).HasForeignKey(x => x.TenantId);
        });

        b.Entity<Event>(e =>
        {
            e.Property(x => x.EventType).IsRequired();
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne(x => x.Tenant).WithMany(x => x.Events).HasForeignKey(x => x.TenantId);
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey })
                .IsUnique()
                .HasFilter("idempotency_key IS NOT NULL")
                .HasDatabaseName("ux_events_idempotency");
        });

        b.Entity<Delivery>(e =>
        {
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.NextAttemptAt).HasDefaultValueSql("now()");
            e.HasOne(x => x.Event).WithMany(x => x.Deliveries).HasForeignKey(x => x.EventId);
            e.HasOne(x => x.Endpoint).WithMany().HasForeignKey(x => x.EndpointId);
            e.HasIndex(x => x.NextAttemptAt)
                .HasFilter("status = 'Pending'")
                .HasDatabaseName("ix_deliveries_due");
        });

        b.Entity<DeliveryAttempt>(e =>
        {
            e.Property(x => x.AttemptedAt).HasDefaultValueSql("now()");
            e.HasOne(x => x.Delivery).WithMany(x => x.Attempts).HasForeignKey(x => x.DeliveryId);
            e.HasIndex(x => x.DeliveryId);
        });

        b.Entity<OutboxMessage>(e =>
        {
            e.Property(x => x.Message).HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => x.Id)
                .HasFilter("published_at IS NULL")
                .HasDatabaseName("ix_outbox_unpublished");
        });
    }
}
