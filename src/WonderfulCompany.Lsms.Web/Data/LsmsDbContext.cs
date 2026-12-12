using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;

namespace WonderfulCompany.Lsms.Web.Data;

public class LsmsDbContext(DbContextOptions<LsmsDbContext> options) : DbContext(options)
{
    public DbSet<UserAccount> Users => Set<UserAccount>();
    public DbSet<CustomerProfile> CustomerProfiles => Set<CustomerProfile>();
    public DbSet<EmployeeProfile> EmployeeProfiles => Set<EmployeeProfile>();
    public DbSet<SupportedZipCode> SupportedZipCodes => Set<SupportedZipCode>();
    public DbSet<ServiceCatalogItem> ServiceCatalog => Set<ServiceCatalogItem>();
    public DbSet<DiscountOffer> DiscountOffers => Set<DiscountOffer>();
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<FinancialTransaction> FinancialTransactions => Set<FinancialTransaction>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<NotificationRecord> Notifications => Set<NotificationRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<UserAccount>(entity =>
        {
            entity.HasIndex(u => u.NormalizedEmail).IsUnique();
            entity.Property(u => u.Role).HasConversion<string>().HasMaxLength(32);

            entity.HasOne(u => u.CustomerProfile)
                .WithOne(c => c.User)
                .HasForeignKey<CustomerProfile>(c => c.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(u => u.EmployeeProfile)
                .WithOne(e => e.User)
                .HasForeignKey<EmployeeProfile>(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CustomerProfile>(entity =>
        {
            entity.HasIndex(c => c.NormalizedAddressHash).IsUnique();
            entity.HasIndex(c => c.ZipCode);
        });

        modelBuilder.Entity<ServiceCatalogItem>(entity =>
        {
            entity.Property(s => s.Season).HasConversion<string>().HasMaxLength(16);
            entity.Property(s => s.BasePrice).HasPrecision(10, 2);
            entity.Property(s => s.ActiveDiscountPercent).HasPrecision(5, 2);
        });

        modelBuilder.Entity<DiscountOffer>(entity =>
        {
            entity.HasIndex(d => d.Code).IsUnique();
            entity.Property(d => d.PercentOff).HasPrecision(5, 2);
        });

        modelBuilder.Entity<Appointment>(entity =>
        {
            entity.HasIndex(a => a.ConfirmationCode).IsUnique();
            entity.HasIndex(a => new { a.StartTimeUtc, a.EndTimeUtc });
            entity.HasIndex(a => new { a.CustomerId, a.StartTimeUtc });
            entity.HasIndex(a => a.AssignedEmployeeId);

            entity.Property(a => a.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(a => a.RecurrenceFrequency).HasConversion<string>().HasMaxLength(16);
            entity.Property(a => a.BasePrice).HasPrecision(10, 2);
            entity.Property(a => a.DiscountAmount).HasPrecision(10, 2);
            entity.Property(a => a.TotalAmount).HasPrecision(10, 2);

            entity.HasOne(a => a.Customer)
                .WithMany()
                .HasForeignKey(a => a.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(a => a.AssignedEmployee)
                .WithMany()
                .HasForeignKey(a => a.AssignedEmployeeId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(a => a.Service)
                .WithMany()
                .HasForeignKey(a => a.ServiceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialTransaction>(entity =>
        {
            entity.HasIndex(t => t.ReferenceCode).IsUnique();
            entity.HasIndex(t => t.IdempotencyKey).IsUnique();
            entity.Property(t => t.Type).HasConversion<string>().HasMaxLength(24);
            entity.Property(t => t.Status).HasConversion<string>().HasMaxLength(24);
            entity.Property(t => t.Amount).HasPrecision(12, 2);
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasIndex(l => l.TimestampUtc);
            entity.HasIndex(l => l.ActorRole);
            entity.HasIndex(l => l.Action);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceAppendOnlyRules();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceAppendOnlyRules();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Enforces DC-04, BR-34, INV-10, NFR-S4: AuditLogs are strictly append-only and completed FinancialTransactions are immutable.
    /// </summary>
    private void EnforceAppendOnlyRules()
    {
        foreach (var entry in ChangeTracker.Entries<AuditLog>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new InvalidOperationException("AuditLog entries are strictly append-only and cannot be modified or deleted (DC-04, NFR-S4).");
            }
        }

        foreach (var entry in ChangeTracker.Entries<FinancialTransaction>())
        {
            if (entry.State == EntityState.Deleted)
            {
                throw new InvalidOperationException("FinancialTransaction records cannot be deleted. Record a compensating Adjustment entry instead (BR-34, INV-10).");
            }

            if (entry.State == EntityState.Modified)
            {
                var originalStatus = entry.OriginalValues.GetValue<TransactionStatus>(nameof(FinancialTransaction.Status));
                if (originalStatus == TransactionStatus.Completed)
                {
                    throw new InvalidOperationException("Completed FinancialTransaction records are immutable and cannot be altered. Record a compensating Adjustment entry linked to the original transaction ID (BR-34, INV-10).");
                }
            }
        }
    }
}
