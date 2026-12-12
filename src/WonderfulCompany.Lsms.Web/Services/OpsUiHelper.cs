using WonderfulCompany.Lsms.Web.Domain;

namespace WonderfulCompany.Lsms.Web.Services;

public static class OpsUiHelper
{
    public static string FormatAppointmentStatus(AppointmentStatus status) => status switch
    {
        AppointmentStatus.CancellationRequested => "Cancellation Requested",
        AppointmentStatus.RefundPending => "Refund Approved",
        AppointmentStatus.InProgress => "In Progress",
        _ => status.ToString()
    };

    public static string AppointmentPillClass(AppointmentStatus status) => status switch
    {
        AppointmentStatus.Scheduled => "ops-pill ops-pill-green",
        AppointmentStatus.InProgress => "ops-pill ops-pill-blue",
        AppointmentStatus.Completed => "ops-pill ops-pill-dark",
        AppointmentStatus.CancellationRequested => "ops-pill ops-pill-amber",
        AppointmentStatus.RefundPending => "ops-pill ops-pill-blue",
        AppointmentStatus.Refunded => "ops-pill ops-pill-green",
        AppointmentStatus.Cancelled or AppointmentStatus.Rejected => "ops-pill ops-pill-neutral",
        _ => "ops-pill ops-pill-neutral"
    };

    public static string TransactionPillClass(TransactionType type) => type switch
    {
        TransactionType.Payment => "ops-pill ops-pill-green",
        TransactionType.Refund => "ops-pill ops-pill-amber",
        TransactionType.Payroll => "ops-pill ops-pill-blue",
        TransactionType.BillPayment => "ops-pill ops-pill-neutral",
        TransactionType.Invoice => "ops-pill ops-pill-neutral",
        TransactionType.Adjustment => "ops-pill ops-pill-dark",
        _ => "ops-pill ops-pill-neutral"
    };
}
