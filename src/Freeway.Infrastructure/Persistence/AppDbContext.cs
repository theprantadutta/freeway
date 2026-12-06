using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Freeway.Infrastructure.Persistence;

public class AppDbContext : DbContext, IAppDbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Project> Projects => Set<Project>();
    public DbSet<UsageLog> UsageLogs => Set<UsageLog>();
    public DbSet<ProviderBenchmark> ProviderBenchmarks => Set<ProviderBenchmark>();
    public DbSet<User> Users => Set<User>();
    public DbSet<CreditGrant> CreditGrants => Set<CreditGrant>();
    public DbSet<ProviderKey> ProviderKeys => Set<ProviderKey>();
    public DbSet<CreditBalance> CreditBalances => Set<CreditBalance>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Apply all configurations from this assembly
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
