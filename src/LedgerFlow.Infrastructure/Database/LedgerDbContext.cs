using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LedgerFlow.Infrastructure.Database;

public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    public const string Schema = "ledger";
    public const string MigrationsTable = "__ef_migrations_history";

    public DbSet<LedgerRow> Ledgers => Set<LedgerRow>();
    public DbSet<AccountRow> Accounts => Set<AccountRow>();
    public DbSet<TransferRow> Transfers => Set<TransferRow>();
    public DbSet<JournalEntryRow> JournalEntries => Set<JournalEntryRow>();
    public DbSet<PostingRow> Postings => Set<PostingRow>();
    public DbSet<IdempotencyRecordRow> IdempotencyRecords => Set<IdempotencyRecordRow>();
    public DbSet<OutboxMessageRow> OutboxMessages => Set<OutboxMessageRow>();
    public DbSet<InboxMessageRow> InboxMessages => Set<InboxMessageRow>();
    public DbSet<ReportingActivityRow> ReportingActivity => Set<ReportingActivityRow>();
    public DbSet<ReconciliationRunRow> ReconciliationRuns => Set<ReconciliationRunRow>();
    public DbSet<AuditEventRow> AuditEvents => Set<AuditEventRow>();
    public DbSet<WorkerHeartbeatRow> WorkerHeartbeats => Set<WorkerHeartbeatRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<LedgerRow>(e =>
        {
            e.ToTable("ledgers", t => t.HasCheckConstraint("ck_ledgers_currency", "currency ~ '^[A-Z]{3}$' AND minor_unit_digits BETWEEN 0 AND 4"));
            e.HasIndex(x => new { x.TenantId, x.Currency }).IsUnique();
        });

        modelBuilder.Entity<AccountRow>(e =>
        {
            e.ToTable("accounts", t =>
            {
                t.HasCheckConstraint("ck_accounts_kind", "kind IN ('customer', 'system_funding')");
                t.HasCheckConstraint("ck_accounts_status", "status IN ('active', 'frozen')");
                t.HasCheckConstraint("ck_accounts_normal_side", "normal_side = CASE kind WHEN 'customer' THEN 'credit' ELSE 'debit' END");
                t.HasCheckConstraint("ck_accounts_name", "char_length(name) BETWEEN 1 AND 80");
            });
            e.HasOne<LedgerRow>().WithMany().HasForeignKey(x => x.LedgerId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.TenantId, x.Id }).IsDescending(false, true);
            e.HasIndex(x => x.LedgerId, "ux_accounts_one_funding_account_per_ledger").IsUnique().HasFilter("kind = 'system_funding'");
        });

        modelBuilder.Entity<AccountBalanceRow>(e =>
        {
            e.ToTable("account_balances", t =>
            {
                t.HasCheckConstraint("ck_account_balances_totals", "posted_debits >= 0 AND posted_credits >= 0 AND version >= 0");
                t.HasCheckConstraint("ck_account_balances_no_overdraft",
                    "allow_negative OR CASE normal_side WHEN 'credit' THEN posted_credits >= posted_debits ELSE posted_debits >= posted_credits END");
            });
            e.HasKey(x => x.AccountId);
            e.HasOne<AccountRow>().WithOne(x => x.Balance).HasForeignKey<AccountBalanceRow>(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TransferRow>(e =>
        {
            e.ToTable("transfers", t =>
            {
                t.HasCheckConstraint("ck_transfers_amount", "amount_minor > 0");
                t.HasCheckConstraint("ck_transfers_distinct_accounts", "source_account_id <> destination_account_id");
                t.HasCheckConstraint("ck_transfers_rejection",
                    "status IN ('posted', 'rejected') AND (status = 'rejected') = (rejection_code IS NOT NULL) AND (status = 'rejected') = (rejection_message IS NOT NULL)");
                t.HasCheckConstraint("ck_transfers_reversal",
                    "kind IN ('transfer', 'reversal') AND (kind = 'reversal') = (reverses_transfer_id IS NOT NULL)");
            });
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.SourceAccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AccountRow>().WithMany().HasForeignKey(x => x.DestinationAccountId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<TransferRow>().WithMany().HasForeignKey(x => x.ReversesTransferId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.TenantId, x.Id }).IsDescending(false, true);
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => x.ReversesTransferId, "ux_transfers_one_posted_reversal").IsUnique().HasFilter("status = 'posted' AND reverses_transfer_id IS NOT NULL");
        });

        modelBuilder.Entity<JournalEntryRow>(e =>
        {
            e.ToTable("journal_entries", t => t.HasCheckConstraint("ck_journal_entries_kind",
                "kind IN ('opening', 'transfer', 'reversal') AND (kind = 'opening') = (transfer_id IS NULL)"));
            e.Property(x => x.PostedXid).HasColumnType("xid8").HasDefaultValueSql("pg_current_xact_id()");
            e.HasOne<TransferRow>().WithOne(x => x.Journal).HasForeignKey<JournalEntryRow>(x => x.TransferId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.TenantId, x.Id }).IsDescending(false, true);
        });

        modelBuilder.Entity<PostingRow>(e =>
        {
            e.ToTable("postings", t =>
            {
                t.HasCheckConstraint("ck_postings_amount", "amount_minor > 0");
                t.HasCheckConstraint("ck_postings_direction", "direction IN ('debit', 'credit')");
            });
            e.HasOne<JournalEntryRow>().WithMany(x => x.Postings).HasForeignKey(x => x.JournalId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Account).WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);

            // Also serves statement pages: newest first for one account, by version.
            e.HasIndex(x => new { x.AccountId, x.AccountVersion }).IsUnique();
        });

        modelBuilder.Entity<IdempotencyRecordRow>(e =>
        {
            e.ToTable("idempotency_records", t => t.HasCheckConstraint("ck_idempotency_records_completed",
                "(completed_at IS NULL) = (status_code IS NULL) AND (completed_at IS NULL) = (response_body IS NULL)"));
            e.HasKey(x => new { x.TenantId, x.Operation, x.Key });
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<OutboxMessageRow>(e =>
        {
            e.ToTable("outbox_messages");
            e.Property(x => x.Attempts).HasDefaultValue(0);
            e.Property(x => x.PublishCount).HasDefaultValue(0);
            e.HasIndex(x => new { x.NextAttemptAt, x.Id }, "ix_outbox_messages_pending").HasFilter("dispatched_at IS NULL AND dead_lettered_at IS NULL");
            e.HasIndex(x => x.AggregateId);
            e.HasIndex(x => x.DispatchedAt);
        });

        modelBuilder.Entity<InboxMessageRow>(e =>
        {
            e.ToTable("inbox_messages");
            e.HasKey(x => new { x.Consumer, x.EventId });
            e.HasIndex(x => x.ProcessedAt);
        });

        modelBuilder.Entity<ReportingActivityRow>(e =>
        {
            e.ToTable("reporting_daily_activity");
            e.HasKey(x => new { x.TenantId, x.Day, x.Currency });
        });

        modelBuilder.Entity<ReconciliationRunRow>(e =>
        {
            e.ToTable("reconciliation_runs", t => t.HasCheckConstraint("ck_reconciliation_runs_status",
                "status IN ('balanced', 'discrepancies') AND (status = 'balanced') = (discrepancy_count = 0)"));
            e.Property(x => x.Checks).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TenantId, x.Id }).IsDescending(false, true);
            e.HasMany(x => x.Discrepancies).WithOne().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ReconciliationDiscrepancyRow>().ToTable("reconciliation_discrepancies");

        modelBuilder.Entity<AuditEventRow>(e =>
        {
            e.ToTable("audit_events");
            e.HasIndex(x => new { x.TenantId, x.EntityId });
        });

        modelBuilder.Entity<WorkerHeartbeatRow>(e =>
        {
            e.ToTable("worker_heartbeats");
            e.HasKey(x => x.WorkerId);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(SnakeCase(property.Name));
                if (property.ClrType == typeof(Guid) && property.IsPrimaryKey())
                {
                    property.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }
        }
    }

    private static string SnakeCase(string name)
    {
        var result = new StringBuilder(name.Length + 8);
        foreach (var c in name)
        {
            if (char.IsUpper(c) && result.Length > 0)
            {
                result.Append('_');
            }

            result.Append(char.ToLowerInvariant(c));
        }

        return result.ToString();
    }
}

/// <summary>Used by <c>dotnet ef migrations add</c>. Generating a migration never connects to a database.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<LedgerDbContext>
{
    public LedgerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LedgerDbContext>()
            .UseNpgsql("Host=design-time-only", o => o.MigrationsHistoryTable(LedgerDbContext.MigrationsTable, LedgerDbContext.Schema)).Options);
}
