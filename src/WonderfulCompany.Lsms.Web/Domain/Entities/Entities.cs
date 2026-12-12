using System.ComponentModel.DataAnnotations;

namespace WonderfulCompany.Lsms.Web.Domain.Entities;

public class UserAccount
{
    [Key]
    public Guid UserId { get; set; } = Guid.NewGuid();

    [Required, MaxLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, MaxLength(256)]
    public string NormalizedEmail { get; set; } = string.Empty;

    [Required]
    public string PasswordHash { get; set; } = string.Empty;

    public UserRole Role { get; set; } = UserRole.Customer;

    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Rotated on role change, password change, or deactivation to immediately revoke active sessions (FR-08).
    /// </summary>
    [Required, MaxLength(64)]
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

    public int FailedLoginAttempts { get; set; }
    public DateTime? LockoutEndUtc { get; set; }

    // AES-256 encrypted PII (NFR-S1, BR-35)
    [Required]
    public string FullNameEncrypted { get; set; } = string.Empty;

    [Required]
    public string PhoneEncrypted { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? DeactivatedAtUtc { get; set; }

    public CustomerProfile? CustomerProfile { get; set; }
    public EmployeeProfile? EmployeeProfile { get; set; }
}

public class CustomerProfile
{
    [Key]
    public Guid UserId { get; set; }

    /// <summary>
    /// Deterministic HMAC-SHA256 hash of normalized residential address + ZIP to enforce uniqueness without storing plaintext (BR-06).
    /// </summary>
    [Required, MaxLength(128)]
    public string NormalizedAddressHash { get; set; } = string.Empty;

    // AES-256 encrypted PII (NFR-S1)
    [Required]
    public string StreetAddressEncrypted { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string City { get; set; } = string.Empty;

    [Required, MaxLength(2)]
    public string State { get; set; } = string.Empty;

    [Required, MaxLength(10)]
    public string ZipCode { get; set; } = string.Empty;

    [Required]
    public string DateOfBirthEncrypted { get; set; } = string.Empty;

    // Tokenized payment method only — raw card numbers/CVVs are never persisted (NFR-S5, DC-03)
    public string? PaymentTokenEncrypted { get; set; }

    [MaxLength(40)]
    public string? PaymentMethodBrand { get; set; }

    [MaxLength(4)]
    public string? PaymentMethodLast4 { get; set; }

    public UserAccount User { get; set; } = null!;
}

public class EmployeeProfile
{
    [Key]
    public Guid UserId { get; set; }

    /// <summary>
    /// Verified US work eligibility required for scheduling and payroll (PR-02, OR-03).
    /// </summary>
    public bool UsWorkEligible { get; set; }

    [MaxLength(100)]
    public string JobTitle { get; set; } = "Lawn Care Specialist";

    public decimal HourlyRate { get; set; } = 24.00m;

    [MaxLength(100)]
    public string? BankName { get; set; }

    // AES-256 encrypted payroll banking data (BR-16, NFR-S1)
    public string? RoutingNumberEncrypted { get; set; }
    public string? AccountNumberEncrypted { get; set; }

    [MaxLength(4)]
    public string? AccountLast4 { get; set; }

    public DateTime HireDateUtc { get; set; } = DateTime.UtcNow;

    public UserAccount User { get; set; } = null!;
}

public class SupportedZipCode
{
    [Key, MaxLength(10)]
    public string ZipCode { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string City { get; set; } = string.Empty;

    [Required, MaxLength(2)]
    public string State { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
}

public class ServiceCatalogItem
{
    [Key]
    public Guid ServiceId { get; set; } = Guid.NewGuid();

    [Required, MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(600)]
    public string Description { get; set; } = string.Empty;

    public Season Season { get; set; }

    public decimal BasePrice { get; set; }

    public decimal ActiveDiscountPercent { get; set; }

    public int DurationMinutes { get; set; } = 60;

    public bool IsActive { get; set; } = true;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class DiscountOffer
{
    [Key]
    public Guid DiscountId { get; set; } = Guid.NewGuid();

    [Required, MaxLength(40)]
    public string Code { get; set; } = string.Empty;

    [Required, MaxLength(250)]
    public string Description { get; set; } = string.Empty;

    public decimal PercentOff { get; set; }

    public Guid? TargetServiceId { get; set; }

    public bool IsActive { get; set; } = true;

    public Guid CreatedByManagerId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class Appointment
{
    [Key]
    public Guid AppointmentId { get; set; } = Guid.NewGuid();

    [Required, MaxLength(32)]
    public string ConfirmationCode { get; set; } = string.Empty;

    public Guid CustomerId { get; set; }
    public Guid? AssignedEmployeeId { get; set; }
    public Guid ServiceId { get; set; }

    public DateTime StartTimeLocal { get; set; }
    public DateTime EndTimeLocal { get; set; }
    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }

    public decimal BasePrice { get; set; }
    public decimal DiscountAmount { get; set; }

    [MaxLength(200)]
    public string? DiscountReason { get; set; }

    public decimal TotalAmount { get; set; }

    public AppointmentStatus Status { get; set; } = AppointmentStatus.Scheduled;

    public Guid? RecurrenceGroupId { get; set; }
    public RecurrenceFrequency RecurrenceFrequency { get; set; } = RecurrenceFrequency.None;

    public Guid? AssistedByUserId { get; set; }

    [MaxLength(400)]
    public string? CancellationReason { get; set; }

    public DateTime? CancellationRequestedAtUtc { get; set; }

    public Guid? RefundReviewedByManagerId { get; set; }

    [MaxLength(400)]
    public string? RefundDecisionReason { get; set; }

    public bool PolicyAcknowledged { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public UserAccount Customer { get; set; } = null!;
    public UserAccount? AssignedEmployee { get; set; }
    public ServiceCatalogItem Service { get; set; } = null!;
}

/// <summary>
/// Append-only / immutable once Completed (BR-34, DC-04, NFR-S4).
/// Corrections must be recorded as a new Adjustment row linked via OriginalTransactionId.
/// </summary>
public class FinancialTransaction
{
    [Key]
    public Guid TransactionId { get; set; } = Guid.NewGuid();

    [Required, MaxLength(40)]
    public string ReferenceCode { get; set; } = string.Empty;

    public TransactionType Type { get; set; }
    public TransactionStatus Status { get; set; } = TransactionStatus.Completed;

    public decimal Amount { get; set; }

    public Guid? CustomerId { get; set; }
    public Guid? EmployeeId { get; set; }
    public Guid? AppointmentId { get; set; }

    [MaxLength(160)]
    public string? VendorName { get; set; }

    [MaxLength(64)]
    public string? PayPeriod { get; set; }

    [Required, MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? GatewayReferenceId { get; set; }

    [MaxLength(128)]
    public string? IdempotencyKey { get; set; }

    public Guid? OriginalTransactionId { get; set; }
    public Guid? CreatedByUserId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Strictly append-only security and operational audit log (BR-35, DC-04, NFR-S4).
/// </summary>
public class AuditLog
{
    [Key]
    public long LogId { get; set; }

    public Guid? ActorUserId { get; set; }

    [Required, MaxLength(256)]
    public string ActorEmail { get; set; } = "Guest";

    [Required, MaxLength(40)]
    public string ActorRole { get; set; } = "Guest";

    [Required, MaxLength(100)]
    public string Action { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string TargetEntity { get; set; } = string.Empty;

    [MaxLength(120)]
    public string? TargetId { get; set; }

    [Required, MaxLength(40)]
    public string Outcome { get; set; } = "Success";

    [MaxLength(1000)]
    public string Details { get; set; } = string.Empty;

    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

public class NotificationRecord
{
    [Key]
    public Guid NotificationId { get; set; } = Guid.NewGuid();

    public Guid? RecipientUserId { get; set; }

    [Required, MaxLength(256)]
    public string RecipientEmail { get; set; } = string.Empty;

    [Required, MaxLength(20)]
    public string Channel { get; set; } = "Email";

    [Required, MaxLength(200)]
    public string Subject { get; set; } = string.Empty;

    [Required, MaxLength(2000)]
    public string Body { get; set; } = string.Empty;

    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
}
