namespace WonderfulCompany.Lsms.Web.Domain;

public enum UserRole
{
    Customer = 1,
    Employee = 2,
    Manager = 3,
    FinanceStaff = 4,
    SystemAdmin = 5
}

public enum Season
{
    Spring = 1, // Mar - May
    Summer = 2, // Jun - Aug
    Fall = 3,   // Sep - Nov
    Winter = 4  // Dec - Feb
}

public enum AppointmentStatus
{
    Draft = 0,
    PendingPayment = 1,
    Scheduled = 2,
    InProgress = 3,
    Completed = 4,
    CancellationRequested = 5,
    RefundPending = 6,
    Refunded = 7,
    Cancelled = 8,
    Rejected = 9
}

public enum RecurrenceFrequency
{
    None = 0,
    Weekly = 1,
    BiWeekly = 2,
    Monthly = 3
}

public enum TransactionType
{
    Payment = 1,
    Refund = 2,
    Payroll = 3,
    BillPayment = 4,
    Invoice = 5,
    Adjustment = 6
}

public enum TransactionStatus
{
    Pending = 0,
    Completed = 1,
    Failed = 2
}

public static class SeasonHelper
{
    public static Season GetSeasonForDate(DateOnly date) => date.Month switch
    {
        3 or 4 or 5 => Season.Spring,
        6 or 7 or 8 => Season.Summer,
        9 or 10 or 11 => Season.Fall,
        _ => Season.Winter
    };

    public static Season GetSeasonForDate(DateTime dateTime) => GetSeasonForDate(DateOnly.FromDateTime(dateTime));

    public static string GetMonthsLabel(Season season) => season switch
    {
        Season.Spring => "March – May",
        Season.Summer => "June – August",
        Season.Fall => "September – November",
        Season.Winter => "December – February",
        _ => "Year-Round"
    };
}
