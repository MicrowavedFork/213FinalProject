using System.Text;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain.Entities;

namespace WonderfulCompany.Lsms.Web.Integrations;

public interface INotificationService
{
    Task SendAsync(Guid? recipientUserId, string recipientEmail, string subject, string body, string channel = "Email", CancellationToken ct = default);
}

/// <summary>
/// Persists simulated Email/SMS notifications in the database for live inspection in the UI (SW-03).
/// </summary>
public sealed class DatabaseNotificationService(LsmsDbContext db) : INotificationService
{
    public async Task SendAsync(Guid? recipientUserId, string recipientEmail, string subject, string body, string channel = "Email", CancellationToken ct = default)
    {
        db.Notifications.Add(new NotificationRecord
        {
            RecipientUserId = recipientUserId,
            RecipientEmail = recipientEmail,
            Channel = channel,
            Subject = subject,
            Body = body,
            SentAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
    }
}

public record PayrollAchEntry(
    Guid EmployeeId,
    string EmployeeName,
    string BankName,
    string RoutingNumber,
    string AccountLast4,
    decimal GrossPay,
    decimal NetPay);

public interface IPayrollDisbursementService
{
    string GenerateAchBatchSummary(string payPeriod, IReadOnlyList<PayrollAchEntry> entries);
}

/// <summary>
/// Generates a structured NACHA-style ACH disbursement export for Finance Staff payroll batches (SW-05).
/// </summary>
public sealed class AchPayrollExportService : IPayrollDisbursementService
{
    public string GenerateAchBatchSummary(string payPeriod, IReadOnlyList<PayrollAchEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("WONDERFUL COMPANY LSMS - ACH PAYROLL DISBURSEMENT BATCH");
        sb.AppendLine($"Pay Period : {payPeriod}");
        sb.AppendLine($"Generated  : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Batch Count: {entries.Count}");
        sb.AppendLine(new string('-', 88));
        sb.AppendLine($"{"Employee",-24} {"Bank",-22} {"Routing",-11} {"Acct",-8} {"Gross",10} {"Net",10}");
        sb.AppendLine(new string('-', 88));

        decimal totalGross = 0m;
        decimal totalNet = 0m;
        foreach (var e in entries)
        {
            var maskedRouting = e.RoutingNumber.Length >= 4
                ? "*****" + e.RoutingNumber[^4..]
                : "****";
            sb.AppendLine($"{e.EmployeeName,-24} {e.BankName,-22} {maskedRouting,-11} {"****" + e.AccountLast4,-8} {e.GrossPay,10:C} {e.NetPay,10:C}");
            totalGross += e.GrossPay;
            totalNet += e.NetPay;
        }

        sb.AppendLine(new string('-', 88));
        sb.AppendLine($"TOTAL GROSS: {totalGross:C} | TOTAL NET DISBURSED: {totalNet:C}");
        return sb.ToString();
    }
}
