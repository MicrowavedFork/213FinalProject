using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Integrations;
using WonderfulCompany.Lsms.Web.Security;

namespace WonderfulCompany.Lsms.Web.Services;

public record FinancialSummaryDto(
    decimal TotalRevenue,
    decimal TotalRefunds,
    decimal TotalPayrollDisbursed,
    decimal TotalBillsPaid,
    decimal NetBalance,
    int PendingRefundCount,
    int TotalTransactionCount);

public record EmployeePayrollStatusDto(
    Guid UserId,
    string FullName,
    string Email,
    UserRole Role,
    string JobTitle,
    decimal HourlyRate,
    bool IsActive,
    bool UsWorkEligible,
    bool HasValidBankInfo,
    string? BankName,
    string? AccountLast4,
    bool IsPayrollEligible,
    string EligibilityNotes);

public record PayBillRequest(string VendorName, decimal Amount, string Description);

public record ProcessPayrollRequest(string PayPeriod, decimal DefaultHoursPerEmployee = 40m);

public record PayrollBatchResultDto(
    string PayPeriod,
    int PaidCount,
    int ExcludedCount,
    decimal TotalNetDisbursed,
    List<string> ExcludedEmployees,
    string AchExportText);

public record AdjustmentRequest(Guid OriginalTransactionId, decimal AdjustmentAmount, string Justification);

public sealed class FinanceService(
    LsmsDbContext db,
    IEncryptionService encryption,
    IPaymentGateway paymentGateway,
    INotificationService notifications,
    IPayrollDisbursementService payrollExporter,
    AuditService audit)
{
    public async Task<FinancialSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        var txns = await db.FinancialTransactions.AsNoTracking()
            .Where(t => t.Status == TransactionStatus.Completed)
            .ToListAsync(ct);

        var revenue = txns.Where(t => t.Type == TransactionType.Payment).Sum(t => t.Amount);
        var refunds = txns.Where(t => t.Type == TransactionType.Refund).Sum(t => t.Amount);
        var payroll = txns.Where(t => t.Type == TransactionType.Payroll).Sum(t => t.Amount);
        var bills = txns.Where(t => t.Type == TransactionType.BillPayment).Sum(t => t.Amount);
        var adjustments = txns.Where(t => t.Type == TransactionType.Adjustment).Sum(t => t.Amount);
        var pendingRefunds = await db.Appointments.CountAsync(a => a.Status == AppointmentStatus.RefundPending, ct);

        return new FinancialSummaryDto(
            revenue,
            refunds,
            payroll,
            bills,
            revenue - refunds - payroll - bills + adjustments,
            pendingRefunds,
            txns.Count);
    }

    public async Task<List<FinancialTransaction>> GetLedgerAsync(Guid? customerIdFilter = null, CancellationToken ct = default)
    {
        var query = db.FinancialTransactions.AsNoTracking().AsQueryable();
        if (customerIdFilter.HasValue)
        {
            query = query.Where(t => t.CustomerId == customerIdFilter.Value);
        }

        return await query.OrderByDescending(t => t.CreatedAtUtc).ToListAsync(ct);
    }

    public async Task<List<EmployeePayrollStatusDto>> GetEmployeePayrollStatusesAsync(CancellationToken ct = default)
    {
        var staff = await db.Users
            .AsNoTracking()
            .Include(u => u.EmployeeProfile)
            .Where(u => u.EmployeeProfile != null)
            .OrderBy(u => u.Role)
            .ThenBy(u => u.Email)
            .ToListAsync(ct);

        var list = new List<EmployeePayrollStatusDto>();
        foreach (var u in staff)
        {
            var ep = u.EmployeeProfile!;
            var hasBank = !string.IsNullOrWhiteSpace(ep.RoutingNumberEncrypted) && !string.IsNullOrWhiteSpace(ep.AccountNumberEncrypted);
            var eligible = u.IsActive && ep.UsWorkEligible && hasBank;
            var reasons = new List<string>();
            if (!u.IsActive) reasons.Add("Account inactive");
            if (!ep.UsWorkEligible) reasons.Add("Not verified US work-eligible (PR-02)");
            if (!hasBank) reasons.Add("Missing bank/routing number (BR-16)");

            list.Add(new EmployeePayrollStatusDto(
                u.UserId,
                encryption.Decrypt(u.FullNameEncrypted),
                u.Email,
                u.Role,
                ep.JobTitle,
                ep.HourlyRate,
                u.IsActive,
                ep.UsWorkEligible,
                hasBank,
                ep.BankName,
                ep.AccountLast4,
                eligible,
                reasons.Count == 0 ? "Verified & Ready for Payroll" : string.Join("; ", reasons)));
        }

        return list;
    }

    /// <summary>
    /// FR-07 / UC-03 / BR-25: Finance Staff executes a Manager-approved refund via Payment Gateway API.
    /// </summary>
    public async Task<ServiceResult<FinancialTransaction>> ExecuteApprovedRefundAsync(Guid appointmentId, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.FinanceStaff))
        {
            await audit.LogAsync(actor, "FINANCIAL_WRITE_DENIED", "FinancialTransaction", appointmentId.ToString(), "Denied", $"Role {actor.Role} attempted to process refund (INV-07/INV-09).", ct);
            return ServiceResult<FinancialTransaction>.Fail("Only authorized Finance Staff can execute refunds (BR-25, INV-07, INV-09).");
        }

        var appt = await db.Appointments
            .Include(a => a.Customer)
            .Include(a => a.Service)
            .FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);

        if (appt is null)
        {
            return ServiceResult<FinancialTransaction>.Fail("Appointment not found.");
        }

        if (appt.Status == AppointmentStatus.Rejected)
        {
            return ServiceResult<FinancialTransaction>.Fail("Cannot generate an invoice for a rejected appointment.");
        }

        if (appt.Status != AppointmentStatus.RefundPending || appt.RefundReviewedByManagerId is null)
        {
            await audit.LogAsync(actor, "REFUND_BLOCKED_NO_APPROVAL", "Appointment", appt.ConfirmationCode, "Blocked", "Finance Staff attempted to process refund lacking Manager approval (BR-33).", ct);
            return ServiceResult<FinancialTransaction>.Fail("Refund blocked: Manager approval is required before Finance Staff can execute a refund (BR-33, FR-07).");
        }

        var originalPayment = await db.FinancialTransactions
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.AppointmentId == appointmentId && t.Type == TransactionType.Payment && t.Status == TransactionStatus.Completed, ct);

        // BUG-03 fix: for multi-visit recurring appointments, resolve the payment recorded on the recurrence group's first visit
        if (originalPayment is null && appt.RecurrenceGroupId.HasValue)
        {
            var groupApptIds = await db.Appointments
                .AsNoTracking()
                .Where(a => a.RecurrenceGroupId == appt.RecurrenceGroupId.Value)
                .Select(a => a.AppointmentId)
                .ToListAsync(ct);

            originalPayment = await db.FinancialTransactions
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.AppointmentId.HasValue
                                          && groupApptIds.Contains(t.AppointmentId.Value)
                                          && t.Type == TransactionType.Payment
                                          && t.Status == TransactionStatus.Completed, ct);
        }

        var gwOriginalRef = originalPayment?.GatewayReferenceId ?? "gw_original_ref";
        var idempotencyKey = $"refund:{appt.AppointmentId:N}";
        var gwResult = await paymentGateway.RefundAsync(gwOriginalRef, appt.TotalAmount, idempotencyKey, ct);

        if (!gwResult.Succeeded)
        {
            return ServiceResult<FinancialTransaction>.Fail($"Payment gateway refund failed: {gwResult.Message}");
        }

        var refundTx = new FinancialTransaction
        {
            ReferenceCode = $"REF-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}",
            Type = TransactionType.Refund,
            Status = TransactionStatus.Completed,
            Amount = appt.TotalAmount,
            CustomerId = appt.CustomerId,
            AppointmentId = appt.AppointmentId,
            Description = $"Manager-approved refund for {appt.Service.Name} ({appt.ConfirmationCode})",
            GatewayReferenceId = gwResult.GatewayReferenceId,
            IdempotencyKey = idempotencyKey,
            OriginalTransactionId = originalPayment?.TransactionId,
            CreatedByUserId = actor.UserId,
            CreatedAtUtc = DateTime.UtcNow
        };

        appt.Status = AppointmentStatus.Refunded;
        appt.UpdatedAtUtc = DateTime.UtcNow;

        db.FinancialTransactions.Add(refundTx);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "REFUND_EXECUTED", "FinancialTransaction", refundTx.ReferenceCode, "Success", $"Executed refund of {refundTx.Amount:C} for {appt.ConfirmationCode} (Gateway: {gwResult.GatewayReferenceId}).", ct);

        await notifications.SendAsync(
            appt.CustomerId,
            appt.Customer.Email,
            $"Refund Processed ({refundTx.ReferenceCode})",
            $"Your refund of {refundTx.Amount:C} for appointment {appt.ConfirmationCode} has been processed (Ref: {refundTx.ReferenceCode}).",
            "Email",
            ct);

        return ServiceResult<FinancialTransaction>.Ok(refundTx, $"Refund of {refundTx.Amount:C} processed successfully ({refundTx.ReferenceCode}).");
    }

    /// <summary>
    /// FR-07 / US-11: Finance Staff generates and delivers a customer invoice.
    /// </summary>
    public async Task<ServiceResult<FinancialTransaction>> GenerateCustomerInvoiceAsync(Guid appointmentId, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.FinanceStaff))
        {
            await audit.LogAsync(actor, "INVOICE_DENIED", "FinancialTransaction", appointmentId.ToString(), "Denied", $"Role {actor.Role} attempted to generate invoice.", ct);
            return ServiceResult<FinancialTransaction>.Fail("Only Finance Staff can generate customer invoices (FR-07).");
        }

        var appt = await db.Appointments
            .Include(a => a.Customer)
            .Include(a => a.Service)
            .FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);

        if (appt is null)
        {
            return ServiceResult<FinancialTransaction>.Fail("Appointment not found.");
        }

        if (appt.Status == AppointmentStatus.Rejected)
        {
            return ServiceResult<FinancialTransaction>.Fail("Cannot generate an invoice for a rejected appointment.");
        }

        var invoice = new FinancialTransaction
        {
            ReferenceCode = $"INV-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}",
            Type = TransactionType.Invoice,
            Status = TransactionStatus.Completed,
            Amount = appt.TotalAmount,
            CustomerId = appt.CustomerId,
            AppointmentId = appt.AppointmentId,
            Description = $"Customer invoice for {appt.Service.Name} ({appt.ConfirmationCode}) — Base {appt.BasePrice:C}, Discount -{appt.DiscountAmount:C}, Total {appt.TotalAmount:C}",
            CreatedByUserId = actor.UserId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.FinancialTransactions.Add(invoice);
        await db.SaveChangesAsync(ct);

        var customerName = encryption.Decrypt(appt.Customer.FullNameEncrypted);
        await notifications.SendAsync(
            appt.CustomerId,
            appt.Customer.Email,
            $"Invoice {invoice.ReferenceCode} — Wonderful Company Lawn Service",
            $"Hello {customerName}, attached is your official invoice {invoice.ReferenceCode} for {appt.Service.Name} ({appt.ConfirmationCode}) totaling {appt.TotalAmount:C}.",
            "Email",
            ct);

        await audit.LogAsync(actor, "INVOICE_GENERATED", "FinancialTransaction", invoice.ReferenceCode, "Success", $"Generated invoice {invoice.ReferenceCode} for appointment {appt.ConfirmationCode}.", ct);
        return ServiceResult<FinancialTransaction>.Ok(invoice, $"Invoice {invoice.ReferenceCode} generated and sent to customer.");
    }

    /// <summary>
    /// FR-07 / UC-06 / BR-24: Finance Staff pays company bills and records immutable ledger transactions.
    /// </summary>
    public async Task<ServiceResult<FinancialTransaction>> PayCompanyBillAsync(PayBillRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.FinanceStaff))
        {
            await audit.LogAsync(actor, "BILL_PAYMENT_DENIED", "FinancialTransaction", request.VendorName, "Denied", $"Role {actor.Role} attempted to pay company bill (INV-07/INV-09).", ct);
            return ServiceResult<FinancialTransaction>.Fail("Only Finance Staff can pay company bills (BR-24, INV-07, INV-09).");
        }

        if (string.IsNullOrWhiteSpace(request.VendorName) || request.Amount <= 0)
        {
            return ServiceResult<FinancialTransaction>.Fail("Vendor name and a positive payment amount are required.");
        }

        var billTx = new FinancialTransaction
        {
            ReferenceCode = $"BILL-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}",
            Type = TransactionType.BillPayment,
            Status = TransactionStatus.Completed,
            Amount = decimal.Round(request.Amount, 2),
            VendorName = request.VendorName.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? $"Vendor bill payment to {request.VendorName.Trim()}" : request.Description.Trim(),
            CreatedByUserId = actor.UserId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.FinancialTransactions.Add(billTx);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "BILL_PAID", "FinancialTransaction", billTx.ReferenceCode, "Success", $"Paid {billTx.Amount:C} to vendor {billTx.VendorName}.", ct);
        return ServiceResult<FinancialTransaction>.Ok(billTx, $"Bill payment of {billTx.Amount:C} to {billTx.VendorName} recorded ({billTx.ReferenceCode}).");
    }

    /// <summary>
    /// FR-07 / UC-06 / BR-16 / BR-26 / PR-02: Finance Staff processes payroll batch for eligible US-work-verified employees with encrypted banking details.
    /// Flags and excludes ineligible employees (UC-06 Alt Flow 2a).
    /// </summary>
    public async Task<ServiceResult<PayrollBatchResultDto>> ProcessPayrollBatchAsync(ProcessPayrollRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.FinanceStaff))
        {
            await audit.LogAsync(actor, "PAYROLL_DENIED", "FinancialTransaction", request.PayPeriod, "Denied", $"Role {actor.Role} attempted to disburse payroll (INV-07/INV-09).", ct);
            return ServiceResult<PayrollBatchResultDto>.Fail("Only Finance Staff can process employee payroll (BR-26, INV-07, INV-09).");
        }

        if (string.IsNullOrWhiteSpace(request.PayPeriod) || request.DefaultHoursPerEmployee <= 0)
        {
            return ServiceResult<PayrollBatchResultDto>.Fail("Pay period and positive hours worked are required.");
        }

        var cleanPeriod = request.PayPeriod.Trim();

        // BUG-02 fix: prevent duplicate payroll disbursement for the same pay period
        var alreadyPaidIds = await db.FinancialTransactions
            .AsNoTracking()
            .Where(t => t.Type == TransactionType.Payroll
                        && t.Status == TransactionStatus.Completed
                        && t.PayPeriod == cleanPeriod
                        && t.EmployeeId.HasValue)
            .Select(t => t.EmployeeId!.Value)
            .ToHashSetAsync(ct);

        var staff = await db.Users
            .Include(u => u.EmployeeProfile)
            .Where(u => u.EmployeeProfile != null)
            .ToListAsync(ct);

        var achEntries = new List<PayrollAchEntry>();
        var excluded = new List<string>();
        int skippedAlreadyPaid = 0;
        decimal totalNet = 0m;

        foreach (var emp in staff)
        {
            var ep = emp.EmployeeProfile!;
            var name = encryption.Decrypt(emp.FullNameEncrypted);
            var hasBank = !string.IsNullOrWhiteSpace(ep.RoutingNumberEncrypted) && !string.IsNullOrWhiteSpace(ep.AccountNumberEncrypted);

            if (alreadyPaidIds.Contains(emp.UserId))
            {
                skippedAlreadyPaid++;
                excluded.Add($"{name} ({emp.Email}) — Already paid for {cleanPeriod}");
                continue;
            }

            if (!emp.IsActive || !ep.UsWorkEligible || !hasBank)
            {
                var why = !emp.IsActive ? "Inactive account"
                    : !ep.UsWorkEligible ? "Missing US work eligibility (PR-02)"
                    : "Missing valid bank/routing number (BR-16)";
                excluded.Add($"{name} ({emp.Email}) — {why}");
                continue;
            }

            var routing = encryption.Decrypt(ep.RoutingNumberEncrypted!);
            var gross = decimal.Round(ep.HourlyRate * request.DefaultHoursPerEmployee, 2);
            var net = decimal.Round(gross * 0.78m, 2); // 22% estimated tax/FICA withholding
            totalNet += net;

            achEntries.Add(new PayrollAchEntry(
                emp.UserId,
                name,
                ep.BankName ?? "Direct Deposit Bank",
                routing,
                ep.AccountLast4 ?? "0000",
                gross,
                net));

            db.FinancialTransactions.Add(new FinancialTransaction
            {
                ReferenceCode = $"PAY-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}",
                Type = TransactionType.Payroll,
                Status = TransactionStatus.Completed,
                Amount = net,
                EmployeeId = emp.UserId,
                PayPeriod = cleanPeriod,
                Description = $"Payroll disbursement for {name} ({cleanPeriod}) — {request.DefaultHoursPerEmployee}h @ {ep.HourlyRate:C}/hr (Gross {gross:C}, Net {net:C})",
                CreatedByUserId = actor.UserId,
                CreatedAtUtc = DateTime.UtcNow
            });
        }

        if (achEntries.Count == 0)
        {
            return ServiceResult<PayrollBatchResultDto>.Fail(skippedAlreadyPaid > 0
                ? $"Payroll has already been disbursed for all eligible employees in '{cleanPeriod}'."
                : "No payroll-eligible employees found in this batch.");
        }

        await db.SaveChangesAsync(ct);

        var achExport = payrollExporter.GenerateAchBatchSummary(request.PayPeriod.Trim(), achEntries);

        await audit.LogAsync(
            actor,
            "PAYROLL_DISBURSED",
            "FinancialTransaction",
            request.PayPeriod.Trim(),
            "Success",
            $"Disbursed payroll for {achEntries.Count} eligible employee(s) totaling {totalNet:C} net; excluded {excluded.Count} employee(s).",
            ct);

        return ServiceResult<PayrollBatchResultDto>.Ok(
            new PayrollBatchResultDto(request.PayPeriod.Trim(), achEntries.Count, excluded.Count, totalNet, excluded, achExport),
            $"Payroll disbursed for {achEntries.Count} eligible employee(s) ({totalNet:C} net). {excluded.Count} ineligible record(s) flagged & excluded.");
    }

    /// <summary>
    /// BR-34 / INV-10 / DC-04: Auditable compensating adjustment entry linked to an immutable completed transaction.
    /// </summary>
    public async Task<ServiceResult<FinancialTransaction>> RecordAdjustmentAsync(AdjustmentRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.FinanceStaff))
        {
            await audit.LogAsync(actor, "ADJUSTMENT_DENIED", "FinancialTransaction", request.OriginalTransactionId.ToString(), "Denied", $"Role {actor.Role} attempted financial adjustment.", ct);
            return ServiceResult<FinancialTransaction>.Fail("Only Finance Staff can record compensating financial adjustments (BR-34).");
        }

        if (request.AdjustmentAmount == 0 || string.IsNullOrWhiteSpace(request.Justification))
        {
            return ServiceResult<FinancialTransaction>.Fail("A non-zero adjustment amount and auditable justification are required (BR-34).");
        }

        var original = await db.FinancialTransactions.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TransactionId == request.OriginalTransactionId, ct);

        if (original is null)
        {
            return ServiceResult<FinancialTransaction>.Fail("Original financial transaction not found.");
        }

        var adjustment = new FinancialTransaction
        {
            ReferenceCode = $"ADJ-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}",
            Type = TransactionType.Adjustment,
            Status = TransactionStatus.Completed,
            Amount = decimal.Round(request.AdjustmentAmount, 2),
            CustomerId = original.CustomerId,
            EmployeeId = original.EmployeeId,
            AppointmentId = original.AppointmentId,
            OriginalTransactionId = original.TransactionId,
            Description = $"Compensating adjustment for {original.ReferenceCode}: {request.Justification.Trim()}",
            CreatedByUserId = actor.UserId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.FinancialTransactions.Add(adjustment);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "FINANCIAL_ADJUSTMENT_RECORDED", "FinancialTransaction", adjustment.ReferenceCode, "Success", $"Linked adjustment {adjustment.ReferenceCode} ({adjustment.Amount:C}) to {original.ReferenceCode}.", ct);
        return ServiceResult<FinancialTransaction>.Ok(adjustment, $"Compensating adjustment {adjustment.ReferenceCode} recorded (original transaction preserved immutably).");
    }
}
