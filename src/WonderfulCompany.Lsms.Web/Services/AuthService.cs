using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Integrations;
using WonderfulCompany.Lsms.Web.Security;

namespace WonderfulCompany.Lsms.Web.Services;

public record RegisterCustomerRequest(
    string FullName,
    DateOnly DateOfBirth,
    string Email,
    string PhoneNumber,
    string StreetAddress,
    string City,
    string State,
    string ZipCode,
    string Password,
    string? PaymentToken = null,
    string? PaymentMethodBrand = null,
    string? PaymentMethodLast4 = null);

public record ServiceResult(bool Succeeded, string Message)
{
    public static ServiceResult Ok(string message = "Success") => new(true, message);
    public static ServiceResult Fail(string message) => new(false, message);
}

public record ServiceResult<T>(bool Succeeded, string Message, T? Data = default)
{
    public static ServiceResult<T> Ok(T data, string message = "Success") => new(true, message, data);
    public static ServiceResult<T> Fail(string message) => new(false, message, default);
}

public record AuthenticatedUserInfo(
    Guid UserId,
    string Email,
    string FullName,
    UserRole Role,
    string SecurityStamp);

public sealed partial class AuthService(
    LsmsDbContext db,
    IEncryptionService encryption,
    IPasswordHasherService passwordHasher,
    IAddressValidationService addressValidator,
    INotificationService notifications,
    AuditService audit)
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"^[\d\-\(\)\s\+]{7,20}$")]
    private static partial Regex PhoneRegex();

    /// <summary>
    /// FR-01 / UC-01 / US-02: Guest registers a unique Customer account.
    /// Enforces required fields (BR-04), age >= 18 (PR-01), supported ZIP (BR-05), and unique email & residential address (BR-06, BR-35).
    /// </summary>
    public async Task<ServiceResult<Guid>> RegisterCustomerAsync(RegisterCustomerRequest request, CancellationToken ct = default)
    {
        var fullName = (request.FullName ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim();
        var normalizedEmail = email.ToUpperInvariant();
        var phone = (request.PhoneNumber ?? string.Empty).Trim();

        if (fullName.Length < 2)
        {
            return ServiceResult<Guid>.Fail("Full legal name is required (BR-04).");
        }

        if (!EmailRegex().IsMatch(email))
        {
            return ServiceResult<Guid>.Fail("A valid email address is required (BR-04).");
        }

        if (!PhoneRegex().IsMatch(phone))
        {
            return ServiceResult<Guid>.Fail("A valid contact phone number is required (BR-04).");
        }

        if (string.IsNullOrEmpty(request.Password) || request.Password.Length < 8)
        {
            return ServiceResult<Guid>.Fail("Password must be at least 8 characters long.");
        }

        // PR-01: Customer must be at least 18 years old
        var today = DateOnly.FromDateTime(DateTime.Today);
        var age = today.Year - request.DateOfBirth.Year;
        if (request.DateOfBirth > today.AddYears(-age))
        {
            age--;
        }

        if (age < 18)
        {
            await audit.LogAsync(ActorContext.Guest, "CUSTOMER_REGISTER", "UserAccount", email, "Rejected", "Applicant under 18 years old (PR-01).", ct);
            return ServiceResult<Guid>.Fail("You must be at least 18 years old to register and schedule appointments (Policy PR-01).");
        }

        // BR-05: Residential address within supported ZIP code boundary
        var addrResult = await addressValidator.ValidateResidentialAddressAsync(
            request.StreetAddress, request.City, request.State, request.ZipCode, ct);

        if (!addrResult.IsValid)
        {
            await audit.LogAsync(ActorContext.Guest, "CUSTOMER_REGISTER", "UserAccount", email, "Rejected", addrResult.ErrorMessage ?? "Invalid address.", ct);
            return ServiceResult<Guid>.Fail(addrResult.ErrorMessage!);
        }

        // BR-06: Unique email check
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct))
        {
            await audit.LogAsync(ActorContext.Guest, "CUSTOMER_REGISTER", "UserAccount", email, "Rejected", "Duplicate email registration attempt (BR-06).", ct);
            return ServiceResult<Guid>.Fail("An account with this email address already exists. Please sign in or recover your password (BR-06).");
        }

        // BR-06: Unique residential address check via deterministic HMAC hash
        var addressHash = encryption.ComputeDeterministicHash(addrResult.NormalizedKey);
        if (await db.CustomerProfiles.AnyAsync(c => c.NormalizedAddressHash == addressHash, ct))
        {
            await audit.LogAsync(ActorContext.Guest, "CUSTOMER_REGISTER", "CustomerProfile", addrResult.CleanZip, "Rejected", "Duplicate residential address registration attempt (BR-06).", ct);
            return ServiceResult<Guid>.Fail("An account already exists for this residential address. Accounts must be unique per residence (BR-06).");
        }

        var userId = Guid.NewGuid();
        var user = new UserAccount
        {
            UserId = userId,
            Email = email,
            NormalizedEmail = normalizedEmail,
            PasswordHash = passwordHasher.HashPassword(request.Password),
            Role = UserRole.Customer,
            IsActive = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            FullNameEncrypted = encryption.Encrypt(fullName),
            PhoneEncrypted = encryption.Encrypt(phone),
            CreatedAtUtc = DateTime.UtcNow,
            CustomerProfile = new CustomerProfile
            {
                UserId = userId,
                NormalizedAddressHash = addressHash,
                StreetAddressEncrypted = encryption.Encrypt(request.StreetAddress.Trim()),
                City = request.City.Trim(),
                State = request.State.Trim().ToUpperInvariant(),
                ZipCode = addrResult.CleanZip,
                DateOfBirthEncrypted = encryption.Encrypt(request.DateOfBirth.ToString("yyyy-MM-dd")),
                PaymentTokenEncrypted = string.IsNullOrWhiteSpace(request.PaymentToken) ? null : encryption.Encrypt(request.PaymentToken.Trim()),
                PaymentMethodBrand = request.PaymentMethodBrand,
                PaymentMethodLast4 = request.PaymentMethodLast4
            }
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(
            new ActorContext(userId, email, nameof(UserRole.Customer)),
            "CUSTOMER_REGISTERED",
            "UserAccount",
            userId.ToString(),
            "Success",
            $"Registered new Customer account in ZIP {addrResult.CleanZip}.",
            ct);

        await notifications.SendAsync(
            userId,
            email,
            "Welcome to Wonderful Company Lawn Service!",
            $"Hello {fullName}, your Customer account has been created and verified for ZIP {addrResult.CleanZip}. You can now log in to schedule seasonal lawn services.",
            "Email",
            ct);

        return ServiceResult<Guid>.Ok(userId, "Account created successfully! You can now sign in to book seasonal lawn care services.");
    }

    /// <summary>
    /// FR-02 / US-03: Authenticates user with 5-attempt / 15-minute lockout and audit logging.
    /// </summary>
    public async Task<ServiceResult<AuthenticatedUserInfo>> AuthenticateAsync(string email, string password, CancellationToken ct = default)
    {
        var normalizedEmail = (email ?? string.Empty).Trim().ToUpperInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);

        if (user is null)
        {
            await audit.LogAsync(ActorContext.Guest, "LOGIN_FAILED", "UserAccount", email, "Failed", "Invalid credentials (unknown email).", ct);
            return ServiceResult<AuthenticatedUserInfo>.Fail("Invalid email or password.");
        }

        if (!user.IsActive)
        {
            await audit.LogAsync(new ActorContext(user.UserId, user.Email, user.Role.ToString()), "LOGIN_DENIED", "UserAccount", user.UserId.ToString(), "Denied", "Deactivated account attempted login.", ct);
            return ServiceResult<AuthenticatedUserInfo>.Fail("Your account has been deactivated. Please contact Wonderful Company Support or a System Administrator.");
        }

        if (user.LockoutEndUtc.HasValue && user.LockoutEndUtc.Value > DateTime.UtcNow)
        {
            var remaining = Math.Ceiling((user.LockoutEndUtc.Value - DateTime.UtcNow).TotalMinutes);
            await audit.LogAsync(new ActorContext(user.UserId, user.Email, user.Role.ToString()), "LOGIN_LOCKED", "UserAccount", user.UserId.ToString(), "Blocked", "Account temporarily locked due to repeated failed attempts.", ct);
            return ServiceResult<AuthenticatedUserInfo>.Fail($"Account temporarily locked after {MaxFailedAttempts} failed login attempts. Try again in {remaining} minute(s).");
        }

        if (!passwordHasher.VerifyPassword(password ?? string.Empty, user.PasswordHash))
        {
            user.FailedLoginAttempts++;
            string details;
            if (user.FailedLoginAttempts >= MaxFailedAttempts)
            {
                user.LockoutEndUtc = DateTime.UtcNow.Add(LockoutDuration);
                user.FailedLoginAttempts = 0;
                details = $"Account locked for {LockoutDuration.TotalMinutes} minutes after {MaxFailedAttempts} consecutive failed logins.";
            }
            else
            {
                details = $"Invalid password (attempt {user.FailedLoginAttempts} of {MaxFailedAttempts}).";
            }

            await db.SaveChangesAsync(ct);
            await audit.LogAsync(new ActorContext(user.UserId, user.Email, user.Role.ToString()), "LOGIN_FAILED", "UserAccount", user.UserId.ToString(), "Failed", details, ct);
            return ServiceResult<AuthenticatedUserInfo>.Fail("Invalid email or password.");
        }

        user.FailedLoginAttempts = 0;
        user.LockoutEndUtc = null;
        await db.SaveChangesAsync(ct);

        var fullName = encryption.Decrypt(user.FullNameEncrypted);
        await audit.LogAsync(
            new ActorContext(user.UserId, user.Email, user.Role.ToString()),
            "LOGIN_SUCCESS",
            "UserAccount",
            user.UserId.ToString(),
            "Success",
            $"Authenticated as {user.Role}.",
            ct);

        return ServiceResult<AuthenticatedUserInfo>.Ok(
            new AuthenticatedUserInfo(user.UserId, user.Email, fullName, user.Role, user.SecurityStamp),
            "Signed in successfully.");
    }

    public async Task<ServiceResult> SaveCustomerPaymentMethodAsync(
        Guid customerId,
        string paymentToken,
        string brand,
        string last4,
        ActorContext actor,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentToken) || !paymentToken.StartsWith("tok_", StringComparison.OrdinalIgnoreCase))
        {
            return ServiceResult.Fail("Payment method must be tokenized by the Payment Gateway (NFR-S5).");
        }

        var profile = await db.CustomerProfiles.FirstOrDefaultAsync(p => p.UserId == customerId, ct);
        if (profile is null)
        {
            return ServiceResult.Fail("Customer profile not found.");
        }

        profile.PaymentTokenEncrypted = encryption.Encrypt(paymentToken.Trim());
        profile.PaymentMethodBrand = brand.Trim();
        profile.PaymentMethodLast4 = last4.Trim().Length > 4 ? last4.Trim()[^4..] : last4.Trim();
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "PAYMENT_METHOD_UPDATED", "CustomerProfile", customerId.ToString(), "Success", $"Updated tokenized payment method ({brand} ending in {profile.PaymentMethodLast4}).", ct);
        return ServiceResult.Ok("Payment method saved securely.");
    }

    public static ClaimsPrincipal BuildPrincipal(AuthenticatedUserInfo user, string authenticationScheme)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.UserId.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Role, user.Role.ToString()),
            new("SecurityStamp", user.SecurityStamp)
        };

        var identity = new ClaimsIdentity(claims, authenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    public static ActorContext ToActor(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return ActorContext.Guest;
        }

        var idStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = principal.FindFirstValue(ClaimTypes.Email) ?? "Unknown";
        var role = principal.FindFirstValue(ClaimTypes.Role) ?? "Guest";
        return new ActorContext(Guid.TryParse(idStr, out var id) ? id : null, email, role);
    }
}
