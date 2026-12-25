using Ledger.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Infrastructure.Persistence;

public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : IdentityDbContext<IdentityUser>(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Transfer> Transfers => Set<Transfer>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Account>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.OwnerId).HasMaxLength(450);
            e.Property(a => a.Name).HasMaxLength(80);
            e.Property(a => a.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false);
            e.Property(a => a.RowVersion).IsRowVersion();
            e.HasIndex(a => a.OwnerId);
            // Last line of defence: even a bug in every code path cannot overdraw a customer account.
            e.ToTable(t => t.HasCheckConstraint("CK_Accounts_Balance_NonNegative", "[IsSystem] = 1 OR [Balance] >= 0"));
            e.HasData(TreasuryAccounts.ByCurrency.Select(kv => new
            {
                Id = kv.Value,
                TreasuryAccounts.OwnerId,
                Name = $"Treasury {kv.Key}",
                Currency = kv.Key,
                Balance = 0m,
                IsSystem = true,
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            }));
        });

        builder.Entity<Transfer>(e =>
        {
            // Random GUIDs make a poor clustered key on SQL Server; cluster on time instead.
            e.HasKey(t => t.Id).IsClustered(false);
            e.HasIndex(t => new { t.CreatedAt, t.Id }).IsUnique().IsClustered();
            e.Property(t => t.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false);
            e.Property(t => t.InitiatedBy).HasMaxLength(450);
            e.Property(t => t.IdempotencyKey).HasMaxLength(100);
            e.Property(t => t.Reference).HasMaxLength(140);
            // Exactly-once: a second write of the same request is rejected by the database itself.
            e.HasIndex(t => new { t.InitiatedBy, t.IdempotencyKey }).IsUnique();
            e.HasOne<Account>().WithMany().HasForeignKey(t => t.FromAccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Account>().WithMany().HasForeignKey(t => t.ToAccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(t => t.Entries).WithOne().HasForeignKey(x => x.TransferId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("CK_Transfers_Amount_Positive", "[Amount] > 0"));
        });

        builder.Entity<LedgerEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne<Account>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            // Serves the statement query (newest first, keyset pagination) without a sort.
            e.HasIndex(x => new { x.AccountId, x.Id }).IsDescending(false, true);
            e.ToTable(t => t.HasCheckConstraint("CK_LedgerEntries_Amount_NonZero", "[Amount] <> 0"));
        });
    }
}
