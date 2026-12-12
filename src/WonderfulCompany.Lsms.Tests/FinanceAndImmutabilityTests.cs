using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public class FinanceAndImmutabilityTests
{
    [Fact]
    public async Task RefundWorkflow_RequiresManagerApprovalBeforeFinanceExecution_AndProducesImmutableTransaction()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var manager = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.Manager);
        var finance = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.FinanceStaff);
        var managerActor = new ActorContext(manager.UserId, manager.Email, nameof(UserRole.Manager));
        var financeActor = new ActorContext(finance.UserId, finance.Email, nameof(UserRole.FinanceStaff));

        var cancelReq = await ctx.Db.Appointments.FirstAsync(a => a.Status == AppointmentStatus.CancellationRequested);

        // Finance Staff CANNOT execute refund prior to Manager approval (FR-07 / BR-33)
        var premature = await ctx.Finance.ExecuteApprovedRefundAsync(cancelReq.AppointmentId, financeActor);
        Assert.False(premature.Succeeded);
        Assert.Contains("Manager approval", premature.Message);

        // Manager approves -> RefundPending
        var approved = await ctx.Booking.ReviewRefundRequestAsync(cancelReq.AppointmentId, true, "Eligible >24h", managerActor);
        Assert.True(approved.Succeeded, approved.Message);

        // Manager CANNOT execute the financial payout directly (INV-07)
        var mgrPayout = await ctx.Finance.ExecuteApprovedRefundAsync(cancelReq.AppointmentId, managerActor);
        Assert.False(mgrPayout.Succeeded);

        // Finance Staff executes approved refund -> Refunded + immutable Refund transaction
        var executed = await ctx.Finance.ExecuteApprovedRefundAsync(cancelReq.AppointmentId, financeActor);
        Assert.True(executed.Succeeded, executed.Message);
        Assert.Equal(TransactionType.Refund, executed.Data!.Type);

        var finalAppt = await ctx.Db.Appointments.AsNoTracking().FirstAsync(a => a.AppointmentId == cancelReq.AppointmentId);
        Assert.Equal(AppointmentStatus.Refunded, finalAppt.Status);
    }

    [Fact]
    public async Task PayrollBatch_DisbursesEligibleStaff_GeneratesAch_AndExcludesMissingBankInfo()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var finance = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.FinanceStaff);
        var financeActor = new ActorContext(finance.UserId, finance.Email, nameof(UserRole.FinanceStaff));

        var batch = await ctx.Finance.ProcessPayrollBatchAsync(new ProcessPayrollRequest("Dec 2026 Pay Period 1", 40m), financeActor);
        Assert.True(batch.Succeeded, batch.Message);

        // 4 staff have verified US eligibility + bank info; 1 trainee (Taylor Brooks) is intentionally missing bank info (UC-06 Alt 2a)
        Assert.Equal(4, batch.Data!.PaidCount);
        Assert.Equal(1, batch.Data.ExcludedCount);
        Assert.Contains(batch.Data.ExcludedEmployees, e => e.Contains("trainee@wonderfulcompany.com"));
        Assert.Contains("WONDERFUL COMPANY LSMS - ACH PAYROLL DISBURSEMENT BATCH", batch.Data.AchExportText);
    }

    [Fact]
    public async Task Immutability_BlocksModifyAndDeleteOnCompletedTransactionsAndAuditLogs_AtEfAndSqliteLayers()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var finance = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.FinanceStaff);
        var financeActor = new ActorContext(finance.UserId, finance.Email, nameof(UserRole.FinanceStaff));

        var tx = await ctx.Db.FinancialTransactions.FirstAsync(t => t.Status == TransactionStatus.Completed);
        var log = await ctx.Db.AuditLogs.FirstAsync();

        // 1. EF Core layer blocks deleting FinancialTransaction (DC-04, BR-34, INV-10)
        ctx.Db.FinancialTransactions.Remove(tx);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Db.SaveChangesAsync());
        ctx.Db.ChangeTracker.Clear();

        // 2. EF Core layer blocks mutating completed FinancialTransaction
        var txToEdit = await ctx.Db.FinancialTransactions.FirstAsync(t => t.TransactionId == tx.TransactionId);
        txToEdit.Amount = 0.01m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Db.SaveChangesAsync());
        ctx.Db.ChangeTracker.Clear();

        // 3. EF Core layer blocks deleting AuditLog
        var logToDelete = await ctx.Db.AuditLogs.FirstAsync(l => l.LogId == log.LogId);
        ctx.Db.AuditLogs.Remove(logToDelete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Db.SaveChangesAsync());
        ctx.Db.ChangeTracker.Clear();

        // 4. Raw SQLite trigger blocks direct SQL UPDATE/DELETE bypassing EF Core!
        await Assert.ThrowsAsync<SqliteException>(() =>
            ctx.Db.Database.ExecuteSqlRawAsync("DELETE FROM FinancialTransactions WHERE TransactionId = {0}", tx.TransactionId));
        await Assert.ThrowsAsync<SqliteException>(() =>
            ctx.Db.Database.ExecuteSqlRawAsync("UPDATE AuditLogs SET Details = 'Tampered' WHERE LogId = {0}", log.LogId));

        // 5. Auditable compensating adjustment linked to original transaction succeeds (BR-34)
        var adj = await ctx.Finance.RecordAdjustmentAsync(new AdjustmentRequest(tx.TransactionId, -5.00m, "Billing correction per audit"), financeActor);
        Assert.True(adj.Succeeded, adj.Message);
        Assert.Equal(tx.TransactionId, adj.Data!.OriginalTransactionId);
    }
}
