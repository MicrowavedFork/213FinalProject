using System.Data;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Integrations;
using WonderfulCompany.Lsms.Web.Security;

namespace WonderfulCompany.Lsms.Web.Services;

public record SlotAvailability(
    DateTime StartLocal,
    DateTime EndLocal,
    bool IsAvailable,
    string StatusReason);

public record BookAppointmentRequest(
    Guid CustomerId,
    Guid ServiceId,
    DateTime StartTimeLocal,
    RecurrenceFrequency RecurrenceFrequency = RecurrenceFrequency.None,
    int RecurrenceCount = 1,
    string? DiscountCode = null,
    decimal? ManagerOverrideDiscountPercent = null,
    string? ManagerDiscountReason = null,
    string? PaymentTokenOverride = null,
    bool PolicyAcknowledged = false);

public record BookedAppointmentSummaryDto(
    Guid AppointmentId,
    string ConfirmationCode,
    Guid CustomerId,
    Guid ServiceId,
    DateTime StartTimeLocal,
    DateTime EndTimeLocal,
    decimal TotalAmount,
    AppointmentStatus Status,
    RecurrenceFrequency RecurrenceFrequency);

public record BookingConfirmationDto(
    List<BookedAppointmentSummaryDto> Appointments,
    decimal TotalCharged,
    string TransactionReferenceCode,
    string GatewayReferenceId);

public record AppointmentDetailDto(
    Guid AppointmentId,
    string ConfirmationCode,
    Guid CustomerId,
    string CustomerName,
    string CustomerEmail,
    string CustomerPhone,
    string CustomerAddress,
    string CustomerZip,
    Guid? AssignedEmployeeId,
    string? AssignedEmployeeName,
    Guid ServiceId,
    string ServiceName,
    Season ServiceSeason,
    DateTime StartTimeLocal,
    DateTime EndTimeLocal,
    DateTime StartTimeUtc,
    decimal BasePrice,
    decimal DiscountAmount,
    string? DiscountReason,
    decimal TotalAmount,
    AppointmentStatus Status,
    RecurrenceFrequency RecurrenceFrequency,
    string? CancellationReason,
    string? RefundDecisionReason,
    bool CanCustomerSelfCancel);

public sealed class BookingService(
    LsmsDbContext db,
    IEncryptionService encryption,
    IPaymentGateway paymentGateway,
    INotificationService notifications,
    AuditService audit)
{
    /// <summary>
    /// Business hours: Monday–Saturday, 8:00 AM–5:00 PM local time (1-hour slots: 8:00 AM through 4:00 PM start).
    /// </summary>
    public const int OpenHour = 8;
    public const int CloseHour = 17;
    public static readonly TimeSpan SlotDuration = TimeSpan.FromHours(1);

    private static readonly SemaphoreSlim BookingLock = new(1, 1);

    private static readonly AppointmentStatus[] ActiveOccupyingStatuses =
    [
        AppointmentStatus.PendingPayment,
        AppointmentStatus.Scheduled,
        AppointmentStatus.InProgress,
        AppointmentStatus.Completed
    ];

    public static bool IsWithinBusinessHours(DateTime startLocal)
    {
        if (startLocal.DayOfWeek == DayOfWeek.Sunday)
        {
            return false;
        }

        return startLocal.Minute == 0
            && startLocal.Second == 0
            && startLocal.Hour >= OpenHour
            && startLocal.Hour < CloseHour;
    }

    public async Task<List<SlotAvailability>> GetDaySlotsAsync(
        DateOnly date,
        Guid serviceId,
        Guid? customerId = null,
        CancellationToken ct = default)
    {
        var results = new List<SlotAvailability>();
        var service = await db.ServiceCatalog.AsNoTracking().FirstOrDefaultAsync(s => s.ServiceId == serviceId, ct);
        var dateSeason = SeasonHelper.GetSeasonForDate(date);
        var dayStartLocal = date.ToDateTime(TimeOnly.MinValue);
        var dayStartUtc = ToUtc(dayStartLocal);
        var dayEndUtc = ToUtc(dayStartLocal.AddDays(1));

        var dayAppointments = await db.Appointments
            .AsNoTracking()
            .Where(a => ActiveOccupyingStatuses.Contains(a.Status)
                        && a.StartTimeUtc < dayEndUtc
                        && a.EndTimeUtc > dayStartUtc)
            .Select(a => new { a.StartTimeUtc, a.EndTimeUtc })
            .ToListAsync(ct);

        List<DateTime> customerActiveStarts = [];
        if (customerId.HasValue)
        {
            customerActiveStarts = await db.Appointments
                .AsNoTracking()
                .Where(a => a.CustomerId == customerId.Value && ActiveOccupyingStatuses.Contains(a.Status))
                .Select(a => a.StartTimeUtc)
                .ToListAsync(ct);
        }

        for (int hour = OpenHour; hour < CloseHour; hour++)
        {
            var startLocal = date.ToDateTime(new TimeOnly(hour, 0));
            var endLocal = startLocal.Add(SlotDuration);
            var startUtc = ToUtc(startLocal);
            var endUtc = ToUtc(endLocal);

            if (date.DayOfWeek == DayOfWeek.Sunday)
            {
                results.Add(new SlotAvailability(startLocal, endLocal, false, "Closed Sundays"));
                continue;
            }

            if (startUtc <= DateTime.UtcNow.AddMinutes(15))
            {
                results.Add(new SlotAvailability(startLocal, endLocal, false, "Time passed"));
                continue;
            }

            if (service is not null && service.Season != dateSeason)
            {
                results.Add(new SlotAvailability(startLocal, endLocal, false, $"Requires {service.Season} ({SeasonHelper.GetMonthsLabel(service.Season)})"));
                continue;
            }

            var overlaps = dayAppointments.Any(a => startUtc < a.EndTimeUtc && endUtc > a.StartTimeUtc);
            if (overlaps)
            {
                results.Add(new SlotAvailability(startLocal, endLocal, false, "Slot already booked"));
                continue;
            }

            var violatesOneWeek = customerActiveStarts.Any(existingUtc => Math.Abs((startUtc - existingUtc).TotalDays) < 7.0);
            if (violatesOneWeek)
            {
                results.Add(new SlotAvailability(startLocal, endLocal, false, "Within 1-week customer spacing rule"));
                continue;
            }

            results.Add(new SlotAvailability(startLocal, endLocal, true, "Available"));
        }

        return results;
    }

    /// <summary>
    /// FR-03 / UC-02 / US-04 / US-08: Books one-time or recurring seasonal lawn appointments with full business-rule enforcement,
    /// ACID concurrency locking (0% double-booking), and real-time tokenized Payment Gateway capture.
    /// </summary>
    public async Task<ServiceResult<BookingConfirmationDto>> BookAppointmentAsync(
        BookAppointmentRequest request,
        ActorContext actor,
        CancellationToken ct = default)
    {
        // RBAC Check (INV-01, INV-02, INV-06, INV-08, INV-09)
        if (actor.UserId is null || actor.Role is not (nameof(UserRole.Customer) or nameof(UserRole.Employee) or nameof(UserRole.Manager)))
        {
            await audit.LogAsync(actor, "APPOINTMENT_BOOK_DENIED", "Appointment", request.CustomerId.ToString(), "Denied", $"Role {actor.Role} is not permitted to book appointments.", ct);
            return ServiceResult<BookingConfirmationDto>.Fail("You are not authorized to book appointments (RBAC policy).");
        }

        if (actor.Role == nameof(UserRole.Customer) && actor.UserId != request.CustomerId)
        {
            await audit.LogAsync(actor, "APPOINTMENT_BOOK_DENIED", "Appointment", request.CustomerId.ToString(), "Denied", "Customer attempted to book for another customer (INV-02).", ct);
            return ServiceResult<BookingConfirmationDto>.Fail("Customers may only book appointments for their own account (INV-02).");
        }

        // BR-15 / INV-06: Employees cannot book appointments for themselves
        if (actor.Role == nameof(UserRole.Employee) && actor.UserId == request.CustomerId)
        {
            await audit.LogAsync(actor, "EMPLOYEE_SELF_BOOK_DENIED", "Appointment", request.CustomerId.ToString(), "Denied", "Employee attempted to book an appointment for themselves (BR-15, INV-06).", ct);
            return ServiceResult<BookingConfirmationDto>.Fail("Employees are not permitted to book appointments for themselves (BR-15, INV-06).");
        }

        // BR-14 / INV-06: Employees cannot apply manual discounts without Manager approval
        if (actor.Role == nameof(UserRole.Employee) && request.ManagerOverrideDiscountPercent.HasValue && request.ManagerOverrideDiscountPercent.Value > 0)
        {
            await audit.LogAsync(actor, "UNAUTHORIZED_DISCOUNT_DENIED", "Appointment", request.CustomerId.ToString(), "Denied", "Employee attempted to grant discount without Manager approval (BR-14).", ct);
            return ServiceResult<BookingConfirmationDto>.Fail("Employees cannot grant discounts without Manager approval (BR-14, INV-06).");
        }

        // OR-01: Checkout policy acknowledgment
        if (!request.PolicyAcknowledged)
        {
            return ServiceResult<BookingConfirmationDto>.Fail("You must acknowledge Wonderful Company's 24-hour cancellation and refund policy before payment submission (OR-01).");
        }

        // Load Customer & verify eligibility (BR-05, BR-07, BR-08, BR-09, PR-01)
        var customer = await db.Users
            .Include(u => u.CustomerProfile)
            .FirstOrDefaultAsync(u => u.UserId == request.CustomerId && u.Role == UserRole.Customer, ct);

        if (customer is null || !customer.IsActive || customer.CustomerProfile is null)
        {
            return ServiceResult<BookingConfirmationDto>.Fail("Target customer does not have an active, verified Customer account (BR-07).");
        }

        var dobStr = encryption.Decrypt(customer.CustomerProfile.DateOfBirthEncrypted);
        if (!DateOnly.TryParse(dobStr, out var dob) || CalculateAge(dob) < 18)
        {
            return ServiceResult<BookingConfirmationDto>.Fail("Customer must be at least 18 years old to schedule an appointment (PR-01, INV-03).");
        }

        var zipActive = await db.SupportedZipCodes.AnyAsync(z => z.ZipCode == customer.CustomerProfile.ZipCode && z.IsActive, ct);
        if (!zipActive)
        {
            return ServiceResult<BookingConfirmationDto>.Fail($"Customer ZIP code {customer.CustomerProfile.ZipCode} is outside Wonderful Company's supported service boundary (BR-05, INV-03).");
        }

        var paymentToken = !string.IsNullOrWhiteSpace(request.PaymentTokenOverride)
            ? request.PaymentTokenOverride.Trim()
            : (!string.IsNullOrWhiteSpace(customer.CustomerProfile.PaymentTokenEncrypted)
                ? encryption.Decrypt(customer.CustomerProfile.PaymentTokenEncrypted)
                : string.Empty);

        if (string.IsNullOrWhiteSpace(paymentToken))
        {
            return ServiceResult<BookingConfirmationDto>.Fail("A valid tokenized payment method is required at booking time (BR-09, PR-03).");
        }

        var service = await db.ServiceCatalog.AsNoTracking().FirstOrDefaultAsync(s => s.ServiceId == request.ServiceId && s.IsActive, ct);
        if (service is null)
        {
            return ServiceResult<BookingConfirmationDto>.Fail("Selected lawn service is not active or does not exist.");
        }

        // Build occurrences list for one-time or recurring booking (BR-12)
        int count = request.RecurrenceFrequency == RecurrenceFrequency.None
            ? 1
            : Math.Clamp(request.RecurrenceCount, 2, 8);

        var occurrences = new List<(DateTime StartLocal, DateTime EndLocal, DateTime StartUtc, DateTime EndUtc)>();
        var normalizedLocal = request.StartTimeLocal.Kind == DateTimeKind.Utc
            ? request.StartTimeLocal.ToLocalTime()
            : request.StartTimeLocal;

        var baseStart = new DateTime(
            normalizedLocal.Year,
            normalizedLocal.Month,
            normalizedLocal.Day,
            normalizedLocal.Hour,
            normalizedLocal.Minute,
            0,
            DateTimeKind.Local);

        for (int i = 0; i < count; i++)
        {
            var occStartLocal = request.RecurrenceFrequency switch
            {
                RecurrenceFrequency.Weekly => baseStart.AddDays(7 * i),
                RecurrenceFrequency.BiWeekly => baseStart.AddDays(14 * i),
                RecurrenceFrequency.Monthly => baseStart.AddDays(28 * i),
                _ => baseStart
            };

            if (!IsWithinBusinessHours(occStartLocal))
            {
                return ServiceResult<BookingConfirmationDto>.Fail(
                    $"Requested slot {occStartLocal:ddd MMM d, yyyy h:mm tt} is outside business hours (Mon–Sat, 8:00 AM–5:00 PM, 1-hour slots).");
            }

            var occEndLocal = occStartLocal.Add(SlotDuration);
            var occStartUtc = ToUtc(occStartLocal);
            var occEndUtc = ToUtc(occEndLocal);

            if (occStartUtc <= DateTime.UtcNow)
            {
                return ServiceResult<BookingConfirmationDto>.Fail("Appointment date and time must be in the future.");
            }

            // BR-13 / INV-04: Service must match calendar season for EVERY occurrence
            var occSeason = SeasonHelper.GetSeasonForDate(occStartLocal);
            if (occSeason != service.Season)
            {
                return ServiceResult<BookingConfirmationDto>.Fail(
                    $"Seasonal mismatch (BR-13): '{service.Name}' is a {service.Season} service ({SeasonHelper.GetMonthsLabel(service.Season)}) and cannot be booked on {occStartLocal:MMM d, yyyy} ({occSeason}).");
            }

            occurrences.Add((occStartLocal, occEndLocal, occStartUtc, occEndUtc));
        }

        // Calculate pricing & discounts (BR-31, BR-21)
        decimal effectiveDiscountPercent = service.ActiveDiscountPercent;
        string? discountReason = service.ActiveDiscountPercent > 0 ? $"Service seasonal discount ({service.ActiveDiscountPercent}%)" : null;

        if (!string.IsNullOrWhiteSpace(request.DiscountCode))
        {
            var code = request.DiscountCode.Trim().ToUpperInvariant();
            var offer = await db.DiscountOffers.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Code == code && d.IsActive && (d.TargetServiceId == null || d.TargetServiceId == service.ServiceId), ct);

            if (offer is null)
            {
                return ServiceResult<BookingConfirmationDto>.Fail($"Discount code '{code}' is invalid or not applicable to this service.");
            }

            if (offer.PercentOff > effectiveDiscountPercent)
            {
                effectiveDiscountPercent = offer.PercentOff;
                discountReason = $"Promo code {offer.Code} ({offer.PercentOff}% off)";
            }
        }

        if (actor.Role == nameof(UserRole.Manager) && request.ManagerOverrideDiscountPercent.HasValue && request.ManagerOverrideDiscountPercent.Value > 0)
        {
            if (request.ManagerOverrideDiscountPercent.Value > 100)
            {
                return ServiceResult<BookingConfirmationDto>.Fail("Manager discount cannot exceed 100% (FR-06).");
            }

            effectiveDiscountPercent = request.ManagerOverrideDiscountPercent.Value;
            discountReason = string.IsNullOrWhiteSpace(request.ManagerDiscountReason)
                ? $"Manager discount ({effectiveDiscountPercent}% off)"
                : $"Manager discount ({effectiveDiscountPercent}%): {request.ManagerDiscountReason.Trim()}";
        }

        var perUnitDiscount = decimal.Round(service.BasePrice * (effectiveDiscountPercent / 100m), 2);
        var perUnitTotal = Math.Max(0m, service.BasePrice - perUnitDiscount);
        var grandTotal = decimal.Round(perUnitTotal * occurrences.Count, 2);

        // ACID critical section guaranteeing 0% double-booking overlap (BR-10, NFR-R2)
        await BookingLock.WaitAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            // Load Customer's existing active appointments for >= 1-week spacing check (BR-11, PR-04)
            var existingCustomerStarts = await db.Appointments
                .AsNoTracking()
                .Where(a => a.CustomerId == customer.UserId && ActiveOccupyingStatuses.Contains(a.Status))
                .Select(a => new { a.StartTimeUtc, a.StartTimeLocal })
                .ToListAsync(ct);

            foreach (var occ in occurrences)
            {
                // BR-10: Non-overlapping check across ALL appointments in the system
                var hasOverlap = await db.Appointments
                    .AnyAsync(a => ActiveOccupyingStatuses.Contains(a.Status)
                                   && occ.StartUtc < a.EndTimeUtc
                                   && occ.EndUtc > a.StartTimeUtc, ct);

                if (hasOverlap)
                {
                    await tx.RollbackAsync(ct);
                    await audit.LogAsync(actor, "BOOKING_REJECTED", "Appointment", customer.UserId.ToString(), "Rejected", $"Time slot overlap detected for {occ.StartLocal:g} (BR-10).", ct);
                    return ServiceResult<BookingConfirmationDto>.Fail(
                        $"Time slot conflict (BR-10): {occ.StartLocal:ddd MMM d, yyyy h:mm tt} overlaps with an existing scheduled appointment. Please select another open slot.");
                }

                // BR-11 / PR-04: Customer cannot schedule appointments within 1 week (7 days) of each other
                var tooClose = existingCustomerStarts.FirstOrDefault(e => Math.Abs((occ.StartUtc - e.StartTimeUtc).TotalDays) < 7.0);
                if (tooClose is not null)
                {
                    await tx.RollbackAsync(ct);
                    await audit.LogAsync(actor, "BOOKING_REJECTED", "Appointment", customer.UserId.ToString(), "Rejected", $"1-week spacing rule violated near {tooClose.StartTimeLocal:d} (BR-11, PR-04).", ct);
                    return ServiceResult<BookingConfirmationDto>.Fail(
                        $"1-Week spacing policy (BR-11 / PR-04): Customers cannot book appointments within 7 days of an existing appointment ({tooClose.StartTimeLocal:MMM d, yyyy}).");
                }
            }

            // Pick an available US work-eligible employee automatically if one is active (can be reassigned by Manager)
            var defaultEmployeeId = await db.Users
                .Include(u => u.EmployeeProfile)
                .Where(u => u.IsActive && u.Role == UserRole.Employee && u.EmployeeProfile != null && u.EmployeeProfile.UsWorkEligible)
                .OrderBy(u => u.Email)
                .Select(u => (Guid?)u.UserId)
                .FirstOrDefaultAsync(ct);

            // Invoke encrypted Payment Gateway API prior to committing reservation (PR-03, Sequence Diagram 4.1)
            var idempotencyKey = $"book:{customer.UserId:N}:{occurrences[0].StartUtc:yyyyMMddHHmm}:{Guid.NewGuid():N}";
            var gwResult = await paymentGateway.ChargeAsync(new PaymentChargeRequest(
                paymentToken,
                grandTotal,
                "USD",
                idempotencyKey,
                $"Wonderful Company - {service.Name} x{occurrences.Count}"), ct);

            if (!gwResult.Succeeded)
            {
                await tx.RollbackAsync(ct);
                await audit.LogAsync(actor, "PAYMENT_DECLINED", "Appointment", customer.UserId.ToString(), "Failed", gwResult.Message, ct);
                return ServiceResult<BookingConfirmationDto>.Fail($"Payment failed — no appointment was created. {gwResult.Message}");
            }

            Guid? recurrenceGroupId = occurrences.Count > 1 ? Guid.NewGuid() : null;
            var createdAppointments = new List<Appointment>();

            foreach (var occ in occurrences)
            {
                var appt = new Appointment
                {
                    ConfirmationCode = $"WC-{DateTime.UtcNow:yyyy}-{Random.Shared.Next(100000, 999999)}",
                    CustomerId = customer.UserId,
                    AssignedEmployeeId = defaultEmployeeId,
                    ServiceId = service.ServiceId,
                    StartTimeLocal = occ.StartLocal,
                    EndTimeLocal = occ.EndLocal,
                    StartTimeUtc = occ.StartUtc,
                    EndTimeUtc = occ.EndUtc,
                    BasePrice = service.BasePrice,
                    DiscountAmount = perUnitDiscount,
                    DiscountReason = discountReason,
                    TotalAmount = perUnitTotal,
                    Status = AppointmentStatus.Scheduled,
                    RecurrenceGroupId = recurrenceGroupId,
                    RecurrenceFrequency = request.RecurrenceFrequency,
                    AssistedByUserId = actor.UserId != customer.UserId ? actor.UserId : null,
                    PolicyAcknowledged = true,
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                };

                createdAppointments.Add(appt);
                db.Appointments.Add(appt);
            }

            // BR-32: Every completed payment generates an immutable FinancialTransaction record
            var txnRef = $"TXN-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(10000, 99999)}";
            var finTx = new FinancialTransaction
            {
                ReferenceCode = txnRef,
                Type = TransactionType.Payment,
                Status = TransactionStatus.Completed,
                Amount = grandTotal,
                CustomerId = customer.UserId,
                AppointmentId = createdAppointments[0].AppointmentId,
                Description = $"Online booking payment for {service.Name} ({string.Join(", ", createdAppointments.Select(a => a.ConfirmationCode))})",
                GatewayReferenceId = gwResult.GatewayReferenceId,
                IdempotencyKey = idempotencyKey,
                CreatedByUserId = actor.UserId,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.FinancialTransactions.Add(finTx);

            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = actor.UserId,
                ActorEmail = actor.Email,
                ActorRole = actor.Role,
                Action = actor.UserId == customer.UserId ? "APPOINTMENT_BOOKED" : "APPOINTMENT_ASSISTED_BOOKED",
                TargetEntity = "Appointment",
                TargetId = createdAppointments[0].ConfirmationCode,
                Outcome = "Success",
                Details = $"Booked {createdAppointments.Count} appointment(s) for {service.Name}; charged {grandTotal:C} (Ref: {txnRef}).",
                TimestampUtc = DateTime.UtcNow
            });

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            var customerName = encryption.Decrypt(customer.FullNameEncrypted);
            await notifications.SendAsync(
                customer.UserId,
                customer.Email,
                $"Booking Confirmation & Receipt ({createdAppointments[0].ConfirmationCode})",
                $"Hi {customerName}, your {service.Name} appointment(s) are confirmed! First visit: {createdAppointments[0].StartTimeLocal:f}. Total charged: {grandTotal:C} (Receipt {txnRef}). Cancellations require >24 hours notice.",
                "Email",
                ct);

            var summaries = createdAppointments.Select(a => new BookedAppointmentSummaryDto(
                a.AppointmentId,
                a.ConfirmationCode,
                a.CustomerId,
                a.ServiceId,
                a.StartTimeLocal,
                a.EndTimeLocal,
                a.TotalAmount,
                a.Status,
                a.RecurrenceFrequency)).ToList();

            return ServiceResult<BookingConfirmationDto>.Ok(
                new BookingConfirmationDto(summaries, grandTotal, txnRef, gwResult.GatewayReferenceId!),
                $"Booked {createdAppointments.Count} appointment(s) successfully! Confirmation: {createdAppointments[0].ConfirmationCode}.");
        }
        finally
        {
            BookingLock.Release();
        }
    }

    /// <summary>
    /// FR-04 / UC-03 / US-06: Cancels an appointment (>24h advance rule PR-05 for Customers; no in-place modification — rebook instead).
    /// Transitions to CancellationRequested, immediately releases the slot, and notifies Manager for refund review.
    /// </summary>
    public async Task<ServiceResult> CancelAppointmentAsync(Guid appointmentId, string? reason, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.UserId is null || actor.Role is not (nameof(UserRole.Customer) or nameof(UserRole.Employee) or nameof(UserRole.Manager)))
        {
            await audit.LogAsync(actor, "APPOINTMENT_CANCEL_DENIED", "Appointment", appointmentId.ToString(), "Denied", $"Role {actor.Role} cannot cancel appointments (INV-08/INV-09).", ct);
            return ServiceResult.Fail("Your role is not authorized to cancel appointments.");
        }

        var appt = await db.Appointments
            .Include(a => a.Customer)
            .Include(a => a.Service)
            .FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);

        if (appt is null)
        {
            return ServiceResult.Fail("Appointment not found.");
        }

        if (actor.Role == nameof(UserRole.Customer) && appt.CustomerId != actor.UserId)
        {
            await audit.LogAsync(actor, "APPOINTMENT_CANCEL_DENIED", "Appointment", appointmentId.ToString(), "Denied", "Customer tried to cancel another customer's appointment (INV-02).", ct);
            return ServiceResult.Fail("You may only cancel your own appointments (INV-02).");
        }

        if (appt.Status != AppointmentStatus.Scheduled)
        {
            return ServiceResult.Fail($"Only Scheduled appointments can be cancelled (current status: {appt.Status}).");
        }

        // PR-05 / INV-05: Strict >24 hours notice for customer cancellation
        var timeUntilStart = appt.StartTimeUtc - DateTime.UtcNow;
        if (actor.Role == nameof(UserRole.Customer) && timeUntilStart <= TimeSpan.FromHours(24))
        {
            await audit.LogAsync(actor, "CANCELLATION_BLOCKED_24H", "Appointment", appt.ConfirmationCode, "Blocked", "Customer cancellation attempted within 24 hours of start time (PR-05).", ct);
            return ServiceResult.Fail(
                "Self-service cancellation blocked (Policy PR-05): Cancellations must be requested strictly more than 24 hours before the scheduled appointment start time. Please contact Wonderful Company support.");
        }

        appt.Status = AppointmentStatus.CancellationRequested;
        appt.CancellationReason = string.IsNullOrWhiteSpace(reason) ? "Customer requested cancellation" : reason.Trim();
        appt.CancellationRequestedAtUtc = DateTime.UtcNow;
        appt.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        await audit.LogAsync(
            actor,
            "APPOINTMENT_CANCELLATION_REQUESTED",
            "Appointment",
            appt.ConfirmationCode,
            "Success",
            $"Slot released and transitioned to CancellationRequested for Manager refund review. Reason: {appt.CancellationReason}",
            ct);

        await notifications.SendAsync(
            appt.CustomerId,
            appt.Customer.Email,
            $"Cancellation Requested ({appt.ConfirmationCode})",
            $"Your appointment for {appt.Service.Name} on {appt.StartTimeLocal:f} has been cancelled and the slot released. A Manager will review your refund request per company policy.",
            "Email",
            ct);

        return ServiceResult.Ok($"Appointment {appt.ConfirmationCode} cancelled and slot released. Refund request sent to Manager for review.");
    }

    /// <summary>
    /// FR-06 / US-09: Manager assigns a verified, US work-eligible Employee to a scheduled appointment.
    /// </summary>
    public async Task<ServiceResult> AssignEmployeeAsync(Guid appointmentId, Guid employeeId, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager))
        {
            await audit.LogAsync(actor, "SCHEDULE_ASSIGN_DENIED", "Appointment", appointmentId.ToString(), "Denied", "Only Managers can assign employee schedules.", ct);
            return ServiceResult.Fail("Only Managers are authorized to assign employees to appointments.");
        }

        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);
        if (appt is null)
        {
            return ServiceResult.Fail("Appointment not found.");
        }

        if (appt.Status is not (AppointmentStatus.Scheduled or AppointmentStatus.InProgress))
        {
            return ServiceResult.Fail($"Cannot assign or reassign crew to an appointment with status '{appt.Status}'.");
        }

        var employee = await db.Users.Include(u => u.EmployeeProfile)
            .FirstOrDefaultAsync(u => u.UserId == employeeId && u.IsActive && (u.Role == UserRole.Employee || u.Role == UserRole.Manager), ct);

        if (employee is null || employee.EmployeeProfile is null || !employee.EmployeeProfile.UsWorkEligible)
        {
            return ServiceResult.Fail("Selected employee must be active and verified as US work-eligible (PR-02, OR-03).");
        }

        appt.AssignedEmployeeId = employee.UserId;
        appt.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var empName = encryption.Decrypt(employee.FullNameEncrypted);
        await audit.LogAsync(actor, "EMPLOYEE_ASSIGNED", "Appointment", appt.ConfirmationCode, "Success", $"Assigned {empName} ({employee.Email}) to appointment {appt.ConfirmationCode}.", ct);
        return ServiceResult.Ok($"Assigned {empName} to appointment {appt.ConfirmationCode}.");
    }

    /// <summary>
    /// STD Figure 4.3: Assigned Employee or Manager transitions Scheduled -> InProgress -> Completed.
    /// </summary>
    public async Task<ServiceResult> UpdateJobProgressAsync(Guid appointmentId, AppointmentStatus newStatus, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role is not (nameof(UserRole.Employee) or nameof(UserRole.Manager)))
        {
            return ServiceResult.Fail("Only assigned Employees or Managers can update job progress.");
        }

        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);
        if (appt is null)
        {
            return ServiceResult.Fail("Appointment not found.");
        }

        if (appt.Status is not (AppointmentStatus.Scheduled or AppointmentStatus.InProgress))
        {
            return ServiceResult.Fail($"Cannot assign or reassign crew to an appointment with status '{appt.Status}'.");
        }

        if (actor.Role == nameof(UserRole.Employee) && appt.AssignedEmployeeId != actor.UserId)
        {
            return ServiceResult.Fail("Employees may only update progress on their own assigned jobs.");
        }

        bool validTransition = (appt.Status == AppointmentStatus.Scheduled && newStatus == AppointmentStatus.InProgress)
                            || (appt.Status == AppointmentStatus.InProgress && newStatus == AppointmentStatus.Completed);

        if (!validTransition)
        {
            return ServiceResult.Fail($"Invalid job transition from {appt.Status} to {newStatus}.");
        }

        appt.Status = newStatus;
        appt.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "JOB_STATUS_UPDATED", "Appointment", appt.ConfirmationCode, "Success", $"Transitioned job status to {newStatus}.", ct);
        return ServiceResult.Ok($"Appointment {appt.ConfirmationCode} marked as {newStatus}.");
    }

    /// <summary>
    /// FR-06 / UC-03 / US-10: Manager reviews a CancellationRequested appointment and approves (-> RefundPending) or denies (-> Cancelled).
    /// </summary>
    public async Task<ServiceResult> ReviewRefundRequestAsync(Guid appointmentId, bool approve, string reason, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager))
        {
            await audit.LogAsync(actor, "REFUND_APPROVAL_DENIED", "Appointment", appointmentId.ToString(), "Denied", $"Role {actor.Role} attempted refund approval (BR-14, INV-06).", ct);
            return ServiceResult.Fail("Only Managers are authorized to approve or deny customer refund requests (BR-14, BR-33).");
        }

        var appt = await db.Appointments
            .Include(a => a.Customer)
            .Include(a => a.Service)
            .FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);

        if (appt is null)
        {
            return ServiceResult.Fail("Appointment not found.");
        }

        if (appt.Status != AppointmentStatus.CancellationRequested)
        {
            return ServiceResult.Fail($"Appointment is not awaiting refund review (current status: {appt.Status}).");
        }

        appt.RefundReviewedByManagerId = actor.UserId;
        appt.RefundDecisionReason = string.IsNullOrWhiteSpace(reason)
            ? (approve ? "Approved per Wonderful Company >24h refund policy." : "Denied per company refund policy.")
            : reason.Trim();
        appt.Status = approve ? AppointmentStatus.RefundPending : AppointmentStatus.Cancelled;
        appt.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        await audit.LogAsync(
            actor,
            approve ? "REFUND_APPROVED" : "REFUND_DENIED",
            "Appointment",
            appt.ConfirmationCode,
            "Success",
            $"Manager {(approve ? "approved" : "denied")} refund for {appt.ConfirmationCode}: {appt.RefundDecisionReason}",
            ct);

        await notifications.SendAsync(
            appt.CustomerId,
            appt.Customer.Email,
            approve ? $"Refund Approved ({appt.ConfirmationCode})" : $"Refund Request Update ({appt.ConfirmationCode})",
            approve
                ? $"Your refund of {appt.TotalAmount:C} for {appt.Service.Name} ({appt.ConfirmationCode}) was approved by Management and queued for Finance Staff payout."
                : $"Your appointment {appt.ConfirmationCode} is cancelled without refund per company policy. Reason: {appt.RefundDecisionReason}",
            "Email",
            ct);

        return ServiceResult.Ok(approve
            ? $"Refund approved for {appt.ConfirmationCode} and queued for Finance Staff execution."
            : $"Refund denied for {appt.ConfirmationCode}; appointment marked Cancelled.");
    }

    public async Task<List<AppointmentDetailDto>> GetAppointmentsForActorAsync(ActorContext actor, CancellationToken ct = default)
    {
        if (actor.UserId is null)
        {
            return [];
        }

        var query = db.Appointments
            .AsNoTracking()
            .Include(a => a.Customer).ThenInclude(u => u.CustomerProfile)
            .Include(a => a.AssignedEmployee)
            .Include(a => a.Service)
            .AsQueryable();

        if (actor.Role == nameof(UserRole.Customer))
        {
            query = query.Where(a => a.CustomerId == actor.UserId.Value);
        }
        else if (actor.Role == nameof(UserRole.Employee))
        {
            query = query.Where(a => a.AssignedEmployeeId == actor.UserId.Value);
        }
        // Manager, FinanceStaff (read-only), and SystemAdmin (read-only) can view all booked appointments per Appendix A.2

        var list = await query.OrderBy(a => a.StartTimeUtc).ToListAsync(ct);
        return list.Select(MapDetail).ToList();
    }

    public async Task<ServiceResult<AppointmentDetailDto>> GetAppointmentByIdForActorAsync(Guid appointmentId, ActorContext actor, CancellationToken ct = default)
    {
        var appt = await db.Appointments
            .AsNoTracking()
            .Include(a => a.Customer).ThenInclude(u => u.CustomerProfile)
            .Include(a => a.AssignedEmployee)
            .Include(a => a.Service)
            .FirstOrDefaultAsync(a => a.AppointmentId == appointmentId, ct);

        if (appt is null)
        {
            return ServiceResult<AppointmentDetailDto>.Fail("Appointment not found.");
        }

        if (actor.Role == nameof(UserRole.Customer) && appt.CustomerId != actor.UserId)
        {
            await audit.LogAsync(actor, "APPOINTMENT_READ_DENIED", "Appointment", appointmentId.ToString(), "Denied", "Customer attempted to view another customer's appointment (INV-02).", ct);
            return ServiceResult<AppointmentDetailDto>.Fail("Forbidden: Customers can only view their own appointments (INV-02).");
        }

        if (actor.Role == nameof(UserRole.Employee) && appt.AssignedEmployeeId != actor.UserId)
        {
            return ServiceResult<AppointmentDetailDto>.Fail("Employees can only view assigned jobs or search customers they are assisting.");
        }

        return ServiceResult<AppointmentDetailDto>.Ok(MapDetail(appt));
    }

    public async Task<List<AppointmentDetailDto>> SearchCustomerAppointmentsForStaffAsync(string searchQuery, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role is not (nameof(UserRole.Employee) or nameof(UserRole.Manager)))
        {
            return [];
        }

        var all = await db.Appointments
            .AsNoTracking()
            .Include(a => a.Customer).ThenInclude(u => u.CustomerProfile)
            .Include(a => a.AssignedEmployee)
            .Include(a => a.Service)
            .OrderByDescending(a => a.StartTimeUtc)
            .ToListAsync(ct);

        var mapped = all.Select(MapDetail);
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim();
            mapped = mapped.Where(a =>
                a.ConfirmationCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                || a.CustomerEmail.Contains(term, StringComparison.OrdinalIgnoreCase)
                || a.CustomerName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return mapped.ToList();
    }

    private AppointmentDetailDto MapDetail(Appointment a)
    {
        var customerName = encryption.Decrypt(a.Customer.FullNameEncrypted);
        var customerPhone = encryption.Decrypt(a.Customer.PhoneEncrypted);
        var street = a.Customer.CustomerProfile is not null ? encryption.Decrypt(a.Customer.CustomerProfile.StreetAddressEncrypted) : "";
        var address = a.Customer.CustomerProfile is not null
            ? $"{street}, {a.Customer.CustomerProfile.City}, {a.Customer.CustomerProfile.State} {a.Customer.CustomerProfile.ZipCode}"
            : "";
        var empName = a.AssignedEmployee is not null ? encryption.Decrypt(a.AssignedEmployee.FullNameEncrypted) : null;
        var canCancel = a.Status == AppointmentStatus.Scheduled && (a.StartTimeUtc - DateTime.UtcNow) > TimeSpan.FromHours(24);

        return new AppointmentDetailDto(
            a.AppointmentId,
            a.ConfirmationCode,
            a.CustomerId,
            customerName,
            a.Customer.Email,
            customerPhone,
            address,
            a.Customer.CustomerProfile?.ZipCode ?? "",
            a.AssignedEmployeeId,
            empName,
            a.ServiceId,
            a.Service.Name,
            a.Service.Season,
            a.StartTimeLocal,
            a.EndTimeLocal,
            a.StartTimeUtc,
            a.BasePrice,
            a.DiscountAmount,
            a.DiscountReason,
            a.TotalAmount,
            a.Status,
            a.RecurrenceFrequency,
            a.CancellationReason,
            a.RefundDecisionReason,
            canCancel);
    }

    private static DateTime ToUtc(DateTime local)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Local));

    private static int CalculateAge(DateOnly dob)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var age = today.Year - dob.Year;
        if (dob > today.AddYears(-age)) age--;
        return age;
    }
}
