using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace WebhookRelay.Infrastructure.Persistence;

public class WebhookRelayDbContextFactory : IDesignTimeDbContextFactory<WebhookRelayDbContext>
{
    public WebhookRelayDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<WebhookRelayDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=webhookrelay;Username=postgres;Password=postgres")
            .UseSnakeCaseNamingConvention()
            .Options;

        return new WebhookRelayDbContext(options);
    }
}
