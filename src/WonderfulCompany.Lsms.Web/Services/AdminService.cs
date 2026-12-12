using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Security;

namespace WonderfulCompany.Lsms.Web.Services;

public record UserSummaryDto(
    Guid UserId,
    string Email,
    string FullName,
    string PhoneNumber,
    UserRole Role,
    bool IsActive,
    bool IsLockedOut,
    string? ZipCode,
    bool? UsWorkEligible,
    bool HasBankInfo,
    DateTime CreatedAtUtc);

public record CreateStaffUserRequest(
    string FullName,
    string Email,
    string PhoneNumber,
    string Password,
    UserRole Role,
    string JobTitle,
    decimal HourlyRate,
    bool UsWorkEligible,
    string? BankName,
    string? RoutingNumber,
    string? AccountNumber);

public sealed class AdminService(
    LsmsDbContext db,
    IEncryptionService encryption,
    IPasswordHasherService passwordHasher,
    AuditService audit)
{
    public async Task<List<UserSummaryDto>> GetAllUsersAsync(CancellationToken ct = default)
    {
        var users = await db.Users
            .AsNoTracking()
            .Include(u => u.CustomerProfile)
            .Include(u => u.EmployeeProfile)
            .OrderBy(u => u.Role)
            .ThenBy(u => u.Email)
            .ToListAsync(ct);

        return users.Select(u => new UserSummaryDto(
            u.UserId,
            u.Email,
            encryption.Decrypt(u.FullNameEncrypted),
            encryption.Decrypt(u.PhoneEncrypted),
            u.Role,
            u.IsActive,
            u.LockoutEndUtc.HasValue && u.LockoutEndUtc.Value > DateTime.UtcNow,
            u.CustomerProfile?.ZipCode,
            u.EmployeeProfile?.UsWorkEligible,
            u.EmployeeProfile is not null
                && !string.IsNullOrWhiteSpace(u.EmployeeProfile.RoutingNumberEncrypted)
                && !string.IsNullOrWhiteSpace(u.EmployeeProfile.AccountNumberEncrypted),
            u.CreatedAtUtc)).ToList();
    }

    public async Task<List<UserSummaryDto>> GetCustomersAsync(CancellationToken ct = default)
    {
        var customers = await db.Users
            .AsNoTracking()
            .Include(u => u.CustomerProfile)
            .Where(u => u.Role == UserRole.Customer && u.IsActive)
            .OrderBy(u => u.Email)
            .ToListAsync(ct);

        return customers.Select(u => new UserSummaryDto(
            u.UserId,
            u.Email,
            encryption.Decrypt(u.FullNameEncrypted),
            encryption.Decrypt(u.PhoneEncrypted),
            u.Role,
            u.IsActive,
            false,
            u.CustomerProfile?.ZipCode,
            null,
            false,
            u.CreatedAtUtc)).ToList();
    }

    /// <summary>
    /// FR-08 / UC-07 / BR-29: System Admin creates internal staff accounts with encrypted PII & payroll banking info.
    /// </summary>
    public async Task<ServiceResult<Guid>> CreateStaffUserAsync(CreateStaffUserRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.SystemAdmin))
        {
            await audit.LogAsync(actor, "ADMIN_USER_CREATE_DENIED", "UserAccount", request.Email, "Denied", "Only System Admins can create staff accounts (BR-29).", ct);
            return ServiceResult<Guid>.Fail("Only System Administrators can create staff accounts (BR-29, BR-35).");
        }

        if (request.Role == UserRole.Customer)
        {
            return ServiceResult<Guid>.Fail("Customer accounts must be created through Customer registration with date of birth and residential address.");
        }

        var email = (request.Email ?? string.Empty).Trim();
        var normalizedEmail = email.ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(request.FullName) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 8)
        {
            return ServiceResult<Guid>.Fail("Full name, valid email, and password (8+ characters) are required.");
        }

        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct))
        {
            return ServiceResult<Guid>.Fail("A user account with this email already exists (BR-35).");
        }

        var userId = Guid.NewGuid();
        var hasBank = !string.IsNullOrWhiteSpace(request.RoutingNumber) && !string.IsNullOrWhiteSpace(request.AccountNumber);
        var acctClean = (request.AccountNumber ?? string.Empty).Trim();

        var user = new UserAccount
        {
            UserId = userId,
            Email = email,
            NormalizedEmail = normalizedEmail,
            PasswordHash = passwordHasher.HashPassword(request.Password),
            Role = request.Role,
            IsActive = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            FullNameEncrypted = encryption.Encrypt(request.FullName.Trim()),
            PhoneEncrypted = encryption.Encrypt((request.PhoneNumber ?? "701-555-0100").Trim()),
            CreatedAtUtc = DateTime.UtcNow,
            EmployeeProfile = new EmployeeProfile
            {
                UserId = userId,
                UsWorkEligible = request.UsWorkEligible,
                JobTitle = string.IsNullOrWhiteSpace(request.JobTitle) ? request.Role.ToString() : request.JobTitle.Trim(),
                HourlyRate = request.HourlyRate > 0 ? request.HourlyRate : 25.00m,
                BankName = string.IsNullOrWhiteSpace(request.BankName) ? null : request.BankName.Trim(),
                RoutingNumberEncrypted = hasBank ? encryption.Encrypt(request.RoutingNumber!.Trim()) : null,
                AccountNumberEncrypted = hasBank ? encryption.Encrypt(acctClean) : null,
                AccountLast4 = hasBank && acctClean.Length >= 4 ? acctClean[^4..] : null
            }
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "USER_CREATED", "UserAccount", userId.ToString(), "Success", $"Created {request.Role} account for {email} (US Eligible: {request.UsWorkEligible}).", ct);
        return ServiceResult<Guid>.Ok(userId, $"Created {request.Role} account for {email}.");
    }

    /// <summary>
    /// FR-08 / UC-07: Updates user RBAC role and rotates SecurityStamp for immediate session revocation.
    /// </summary>
    public async Task<ServiceResult> UpdateUserRoleAsync(Guid targetUserId, UserRole newRole, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.SystemAdmin))
        {
            await audit.LogAsync(actor, "RBAC_UPDATE_DENIED", "UserAccount", targetUserId.ToString(), "Denied", "Only System Admins can modify RBAC roles (BR-35).", ct);
            return ServiceResult.Fail("Only System Administrators can modify RBAC role assignments (BR-35).");
        }

        var user = await db.Users.Include(u => u.EmployeeProfile).FirstOrDefaultAsync(u => u.UserId == targetUserId, ct);
        if (user is null)
        {
            return ServiceResult.Fail("User account not found.");
        }

        if (user.Role == UserRole.SystemAdmin && newRole != UserRole.SystemAdmin)
        {
            var activeAdminCount = await db.Users.CountAsync(u => u.Role == UserRole.SystemAdmin && u.IsActive, ct);
            if (activeAdminCount <= 1)
            {
                return ServiceResult.Fail("Cannot downgrade the sole remaining active System Admin account (FR-08).");
            }
        }

        var previousRole = user.Role;
        user.Role = newRole;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // Immediate session revocation!

        // BUG-04 fix: ensure staff roles always have an EmployeeProfile ready for onboarding & payroll compliance
        if (newRole != UserRole.Customer && user.EmployeeProfile is null)
        {
            db.EmployeeProfiles.Add(new EmployeeProfile
            {
                UserId = user.UserId,
                UsWorkEligible = false,
                JobTitle = newRole.ToString(),
                HourlyRate = 24.00m
            });
        }

        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "USER_ROLE_CHANGED", "UserAccount", user.UserId.ToString(), "Success", $"Changed {user.Email} role from {previousRole} to {newRole}; revoked active sessions.", ct);
        return ServiceResult.Ok($"Updated {user.Email} role to {newRole} and revoked existing sessions.");
    }

    /// <summary>
    /// FR-08 / UC-07: Activates or deactivates an account, preventing lockout of the sole active System Admin and revoking active sessions immediately.
    /// </summary>
    public async Task<ServiceResult> SetUserActiveStatusAsync(Guid targetUserId, bool isActive, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.SystemAdmin))
        {
            await audit.LogAsync(actor, "ACCOUNT_STATUS_DENIED", "UserAccount", targetUserId.ToString(), "Denied", "Only System Admins can activate/deactivate accounts (BR-29).", ct);
            return ServiceResult.Fail("Only System Administrators can activate or deactivate user accounts (BR-29).");
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.UserId == targetUserId, ct);
        if (user is null)
        {
            return ServiceResult.Fail("User account not found.");
        }

        if (!isActive && user.Role == UserRole.SystemAdmin)
        {
            var activeAdminCount = await db.Users.CountAsync(u => u.Role == UserRole.SystemAdmin && u.IsActive, ct);
            if (activeAdminCount <= 1)
            {
                await audit.LogAsync(actor, "ADMIN_LOCKOUT_PREVENTED", "UserAccount", user.UserId.ToString(), "Blocked", "Prevented deactivation of sole remaining active System Admin (FR-08).", ct);
                return ServiceResult.Fail("Cannot deactivate the sole remaining active System Administrator account (FR-08).");
            }
        }

        user.IsActive = isActive;
        user.DeactivatedAtUtc = isActive ? null : DateTime.UtcNow;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // Immediate session revocation!
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, isActive ? "USER_REACTIVATED" : "USER_DEACTIVATED", "UserAccount", user.UserId.ToString(), "Success", $"Set {user.Email} IsActive={isActive}; rotated security stamp.", ct);
        return ServiceResult.Ok($"Account {user.Email} has been {(isActive ? "activated" : "deactivated and active sessions revoked")}.");
    }

    public async Task<ServiceResult> UpdateEmployeePayrollComplianceAsync(
        Guid employeeUserId,
        bool usWorkEligible,
        string? bankName,
        string? routingNumber,
        string? accountNumber,
        ActorContext actor,
        CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.SystemAdmin))
        {
            return ServiceResult.Fail("Only System Administrators can update employee HR/onboarding compliance records.");
        }

        var ep = await db.EmployeeProfiles.FirstOrDefaultAsync(e => e.UserId == employeeUserId, ct);
        if (ep is null)
        {
            return ServiceResult.Fail("Employee profile not found.");
        }

        ep.UsWorkEligible = usWorkEligible;
        if (!string.IsNullOrWhiteSpace(bankName))
        {
            ep.BankName = bankName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(routingNumber) && !string.IsNullOrWhiteSpace(accountNumber))
        {
            var acct = accountNumber.Trim();
            ep.RoutingNumberEncrypted = encryption.Encrypt(routingNumber.Trim());
            ep.AccountNumberEncrypted = encryption.Encrypt(acct);
            ep.AccountLast4 = acct.Length >= 4 ? acct[^4..] : acct;
        }

        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "EMPLOYEE_COMPLIANCE_UPDATED", "EmployeeProfile", employeeUserId.ToString(), "Success", $"Updated US work eligibility ({usWorkEligible}) and encrypted banking metadata.", ct);
        return ServiceResult.Ok("Employee onboarding & encrypted payroll banking details updated.");
    }
}
