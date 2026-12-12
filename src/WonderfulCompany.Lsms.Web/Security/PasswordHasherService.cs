namespace WonderfulCompany.Lsms.Web.Security;

public interface IPasswordHasherService
{
    string HashPassword(string password);
    bool VerifyPassword(string password, string passwordHash);
}

/// <summary>
/// BCrypt password hashing with work factor 12 (NFR-S2).
/// </summary>
public sealed class PasswordHasherService : IPasswordHasherService
{
    private const int WorkFactor = 12;

    public string HashPassword(string password)
        => BCrypt.Net.BCrypt.HashPassword(password, workFactor: WorkFactor);

    public bool VerifyPassword(string password, string passwordHash)
        => !string.IsNullOrEmpty(passwordHash) && BCrypt.Net.BCrypt.Verify(password, passwordHash);
}

public static class LsmsRoles
{
    public const string Customer = "Customer";
    public const string Employee = "Employee";
    public const string Manager = "Manager";
    public const string FinanceStaff = "FinanceStaff";
    public const string SystemAdmin = "SystemAdmin";

    public const string CustomerOrStaffScheduler = $"{Customer},{Employee},{Manager}";
    public const string EmployeeOrManager = $"{Employee},{Manager}";
    public const string FinancialReaders = $"{Manager},{FinanceStaff},{SystemAdmin}";
    public const string AppointmentReaders = $"{Customer},{Employee},{Manager},{FinanceStaff},{SystemAdmin}";
    public const string EmployeeStatusReaders = $"{Employee},{Manager},{FinanceStaff},{SystemAdmin}";
}
