using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Security;

namespace WonderfulCompany.Lsms.Web.Data;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(
        LsmsDbContext db,
        IEncryptionService encryption,
        IPasswordHasherService passwordHasher,
        CancellationToken cancellationToken = default)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken);

        // Enforce append-only / immutability constraints at the SQLite database layer as well (DC-04, BR-34, NFR-S4).
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS trg_auditlogs_no_update
            BEFORE UPDATE ON AuditLogs
            BEGIN
                SELECT RAISE(ABORT, 'AuditLogs are strictly append-only and cannot be updated (DC-04).');
            END;
            """, cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS trg_auditlogs_no_delete
            BEFORE DELETE ON AuditLogs
            BEGIN
                SELECT RAISE(ABORT, 'AuditLogs are strictly append-only and cannot be deleted (DC-04).');
            END;
            """, cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS trg_fintx_no_delete
            BEFORE DELETE ON FinancialTransactions
            BEGIN
                SELECT RAISE(ABORT, 'FinancialTransactions cannot be deleted (BR-34, INV-10).');
            END;
            """, cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS trg_fintx_no_update_completed
            BEFORE UPDATE ON FinancialTransactions
            WHEN OLD.Status = 'Completed'
            BEGIN
                SELECT RAISE(ABORT, 'Completed FinancialTransactions are immutable (BR-34, INV-10).');
            END;
            """, cancellationToken);

        if (await db.SupportedZipCodes.AnyAsync(cancellationToken))
        {
            return;
        }

        // 1. Seed Fargo/Moorhead Supported ZIP Codes (BR-05)
        var zips = new[]
        {
            new SupportedZipCode { ZipCode = "58102", City = "Fargo", State = "ND", IsActive = true },
            new SupportedZipCode { ZipCode = "58103", City = "Fargo", State = "ND", IsActive = true },
            new SupportedZipCode { ZipCode = "58104", City = "Fargo", State = "ND", IsActive = true },
            new SupportedZipCode { ZipCode = "58105", City = "Fargo", State = "ND", IsActive = true },
            new SupportedZipCode { ZipCode = "56560", City = "Moorhead", State = "MN", IsActive = true }
        };
        db.SupportedZipCodes.AddRange(zips);

        // 2. Seed Seasonal Services across all 4 calendar seasons (BR-13, BR-31)
        var springCleanup = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111101"),
            Name = "Spring Cleanup & Core Aeration",
            Description = "Post-winter debris removal, dethatching, core aeration, and starter fertilizer application.",
            Season = Season.Spring,
            BasePrice = 115.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var springMulch = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111102"),
            Name = "Spring Garden Bed Edging & Mulching",
            Description = "Crisp mechanical bed edging, weed barrier check, and fresh hardwood mulch spread.",
            Season = Season.Spring,
            BasePrice = 95.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var summerMow = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111103"),
            Name = "Summer Lawn Mowing & Precision Edging",
            Description = "Commercial-grade residential mowing, string trimming, walkway edging, and clippings blow-off.",
            Season = Season.Summer,
            BasePrice = 65.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var summerWeed = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111104"),
            Name = "Summer Weed Control & Turf Fertilization",
            Description = "Targeted broadleaf weed treatment and slow-release nitrogen fertilizer for lush summer turf.",
            Season = Season.Summer,
            BasePrice = 85.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var fallLeaves = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111105"),
            Name = "Fall Leaf Removal & Haul-Away",
            Description = "Full-yard leaf blowing, raking, gutter-line clearing, and eco-friendly compost haul-away.",
            Season = Season.Fall,
            BasePrice = 110.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var fallWinterize = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111106"),
            Name = "Fall Overseeding & Turf Winterization",
            Description = "Final low cut, cold-hardy grass overseeding, and potassium-rich winterizer application.",
            Season = Season.Fall,
            BasePrice = 125.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var winterSnow = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111107"),
            Name = "Winter Snow Clearing & Driveway De-Icing",
            Description = "Residential driveway snow blowing, front walkway shoveling, and pet-safe ice melt application.",
            Season = Season.Winter,
            BasePrice = 75.00m,
            DurationMinutes = 60,
            IsActive = true
        };
        var winterShrub = new ServiceCatalogItem
        {
            ServiceId = Guid.Parse("11111111-1111-1111-1111-111111111108"),
            Name = "Winter Shrub Wrapping & Tree Protection",
            Description = "Burlap windburn shielding for evergreens, trunk guards, and heavy snow-load branch clearing.",
            Season = Season.Winter,
            BasePrice = 90.00m,
            DurationMinutes = 60,
            IsActive = true
        };

        db.ServiceCatalog.AddRange(
            springCleanup, springMulch, summerMow, summerWeed,
            fallLeaves, fallWinterize, winterSnow, winterShrub);

        // 3. Seed Demo Accounts for all 5 authenticated roles (Demo password: Password123!)
        var demoPasswordHash = passwordHasher.HashPassword("Password123!");

        var adminId = Guid.Parse("22222222-2222-2222-2222-222222222201");
        var managerId = Guid.Parse("22222222-2222-2222-2222-222222222202");
        var financeId = Guid.Parse("22222222-2222-2222-2222-222222222203");
        var employee1Id = Guid.Parse("22222222-2222-2222-2222-222222222204");
        var employee2Id = Guid.Parse("22222222-2222-2222-2222-222222222205");
        var customer1Id = Guid.Parse("22222222-2222-2222-2222-222222222206");
        var customer2Id = Guid.Parse("22222222-2222-2222-2222-222222222207");

        var admin = new UserAccount
        {
            UserId = adminId,
            Email = "admin@wonderfulcompany.com",
            NormalizedEmail = "ADMIN@WONDERFULCOMPANY.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.SystemAdmin,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Max Uchenik"),
            PhoneEncrypted = encryption.Encrypt("701-555-0101"),
            EmployeeProfile = new EmployeeProfile
            {
                UserId = adminId,
                UsWorkEligible = true,
                JobTitle = "System Administrator",
                HourlyRate = 45.00m,
                BankName = "Bell Bank Fargo",
                RoutingNumberEncrypted = encryption.Encrypt("091310521"),
                AccountNumberEncrypted = encryption.Encrypt("4400991101"),
                AccountLast4 = "1101"
            }
        };

        var manager = new UserAccount
        {
            UserId = managerId,
            Email = "manager@wonderfulcompany.com",
            NormalizedEmail = "MANAGER@WONDERFULCOMPANY.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.Manager,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Eddie Carter"),
            PhoneEncrypted = encryption.Encrypt("701-555-0102"),
            EmployeeProfile = new EmployeeProfile
            {
                UserId = managerId,
                UsWorkEligible = true,
                JobTitle = "Operations Manager",
                HourlyRate = 38.00m,
                BankName = "Gate City Bank",
                RoutingNumberEncrypted = encryption.Encrypt("291370252"),
                AccountNumberEncrypted = encryption.Encrypt("4400992202"),
                AccountLast4 = "2202"
            }
        };

        var finance = new UserAccount
        {
            UserId = financeId,
            Email = "finance@wonderfulcompany.com",
            NormalizedEmail = "FINANCE@WONDERFULCOMPANY.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.FinanceStaff,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("AJ Eckroth"),
            PhoneEncrypted = encryption.Encrypt("701-555-0103"),
            EmployeeProfile = new EmployeeProfile
            {
                UserId = financeId,
                UsWorkEligible = true,
                JobTitle = "Finance & Payroll Specialist",
                HourlyRate = 34.00m,
                BankName = "First International Bank",
                RoutingNumberEncrypted = encryption.Encrypt("091302966"),
                AccountNumberEncrypted = encryption.Encrypt("4400993303"),
                AccountLast4 = "3303"
            }
        };

        var employee1 = new UserAccount
        {
            UserId = employee1Id,
            Email = "employee@wonderfulcompany.com",
            NormalizedEmail = "EMPLOYEE@WONDERFULCOMPANY.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.Employee,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Jordan Miller"),
            PhoneEncrypted = encryption.Encrypt("701-555-0104"),
            EmployeeProfile = new EmployeeProfile
            {
                UserId = employee1Id,
                UsWorkEligible = true,
                JobTitle = "Lead Field Technician",
                HourlyRate = 26.50m,
                BankName = "Bell Bank Fargo",
                RoutingNumberEncrypted = encryption.Encrypt("091310521"),
                AccountNumberEncrypted = encryption.Encrypt("4400994404"),
                AccountLast4 = "4404"
            }
        };

        // Second employee intentionally missing banking info to demonstrate UC-06 Alt Flow 2a (flagged in payroll)
        var employee2 = new UserAccount
        {
            UserId = employee2Id,
            Email = "trainee@wonderfulcompany.com",
            NormalizedEmail = "TRAINEE@WONDERFULCOMPANY.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.Employee,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Taylor Brooks"),
            PhoneEncrypted = encryption.Encrypt("701-555-0105"),
            EmployeeProfile = new EmployeeProfile
            {
                UserId = employee2Id,
                UsWorkEligible = true,
                JobTitle = "Seasonal Crew Member",
                HourlyRate = 21.00m,
                BankName = null,
                RoutingNumberEncrypted = null,
                AccountNumberEncrypted = null,
                AccountLast4 = null
            }
        };

        var customer1 = new UserAccount
        {
            UserId = customer1Id,
            Email = "customer@example.com",
            NormalizedEmail = "CUSTOMER@EXAMPLE.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.Customer,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Alex Johnson"),
            PhoneEncrypted = encryption.Encrypt("701-555-0199"),
            CustomerProfile = new CustomerProfile
            {
                UserId = customer1Id,
                NormalizedAddressHash = encryption.ComputeDeterministicHash("1420 UNIVERSITY DR N|58102"),
                StreetAddressEncrypted = encryption.Encrypt("1420 University Dr N"),
                City = "Fargo",
                State = "ND",
                ZipCode = "58102",
                DateOfBirthEncrypted = encryption.Encrypt("1991-06-15"),
                PaymentTokenEncrypted = encryption.Encrypt("tok_visa_4242_alex"),
                PaymentMethodBrand = "Visa",
                PaymentMethodLast4 = "4242"
            }
        };

        var customer2 = new UserAccount
        {
            UserId = customer2Id,
            Email = "sarah.homeowner@example.com",
            NormalizedEmail = "SARAH.HOMEOWNER@EXAMPLE.COM",
            PasswordHash = demoPasswordHash,
            Role = UserRole.Customer,
            IsActive = true,
            FullNameEncrypted = encryption.Encrypt("Sarah Lindstrom"),
            PhoneEncrypted = encryption.Encrypt("218-555-0144"),
            CustomerProfile = new CustomerProfile
            {
                UserId = customer2Id,
                NormalizedAddressHash = encryption.ComputeDeterministicHash("812 4TH AVE S|56560"),
                StreetAddressEncrypted = encryption.Encrypt("812 4th Ave S"),
                City = "Moorhead",
                State = "MN",
                ZipCode = "56560",
                DateOfBirthEncrypted = encryption.Encrypt("1986-09-22"),
                PaymentTokenEncrypted = encryption.Encrypt("tok_mc_8812_sarah"),
                PaymentMethodBrand = "Mastercard",
                PaymentMethodLast4 = "8812"
            }
        };

        db.Users.AddRange(admin, manager, finance, employee1, employee2, customer1, customer2);

        // 4. Seed a Manager Discount Offer
        db.DiscountOffers.Add(new DiscountOffer
        {
            Code = "NEIGHBOR10",
            Description = "10% Fargo-Moorhead Neighbor Loyalty Discount",
            PercentOff = 10m,
            IsActive = true,
            CreatedByManagerId = managerId
        });

        // 5. Seed realistic upcoming Appointments matching the current calendar season
        var nowLocal = DateTime.Now;
        var currentSeason = SeasonHelper.GetSeasonForDate(nowLocal);
        var currentSeasonService = currentSeason switch
        {
            Season.Spring => springCleanup,
            Season.Summer => summerMow,
            Season.Fall => fallLeaves,
            _ => winterSnow
        };

        // Pick next valid weekday/Saturday at 10:00 AM (+3 days) so it's > 24h away for demo cancellation
        var slot1Local = NextBusinessDay(nowLocal.Date.AddDays(3)).AddHours(10);
        var slot2Local = NextBusinessDay(nowLocal.Date.AddDays(4)).AddHours(13);

        var appt1 = new Appointment
        {
            AppointmentId = Guid.Parse("33333333-3333-3333-3333-333333333301"),
            ConfirmationCode = "WC-2026-1001",
            CustomerId = customer1Id,
            AssignedEmployeeId = employee1Id,
            ServiceId = currentSeasonService.ServiceId,
            StartTimeLocal = slot1Local,
            EndTimeLocal = slot1Local.AddHours(1),
            StartTimeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slot1Local, DateTimeKind.Local)),
            EndTimeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slot1Local.AddHours(1), DateTimeKind.Local)),
            BasePrice = currentSeasonService.BasePrice,
            DiscountAmount = 0m,
            TotalAmount = currentSeasonService.BasePrice,
            Status = AppointmentStatus.Scheduled,
            PolicyAcknowledged = true
        };

        var appt2 = new Appointment
        {
            AppointmentId = Guid.Parse("33333333-3333-3333-3333-333333333302"),
            ConfirmationCode = "WC-2026-1002",
            CustomerId = customer2Id,
            AssignedEmployeeId = employee1Id,
            ServiceId = currentSeasonService.ServiceId,
            StartTimeLocal = slot2Local,
            EndTimeLocal = slot2Local.AddHours(1),
            StartTimeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slot2Local, DateTimeKind.Local)),
            EndTimeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(slot2Local.AddHours(1), DateTimeKind.Local)),
            BasePrice = currentSeasonService.BasePrice,
            DiscountAmount = 0m,
            TotalAmount = currentSeasonService.BasePrice,
            Status = AppointmentStatus.CancellationRequested,
            CancellationReason = "Family travel — requesting refund (>24h notice).",
            CancellationRequestedAtUtc = DateTime.UtcNow.AddHours(-2),
            PolicyAcknowledged = true
        };

        db.Appointments.AddRange(appt1, appt2);

        // 6. Seed Immutable Financial Transactions for those bookings + a sample paid company bill
        db.FinancialTransactions.AddRange(
            new FinancialTransaction
            {
                ReferenceCode = "TXN-2026-1001",
                Type = TransactionType.Payment,
                Status = TransactionStatus.Completed,
                Amount = appt1.TotalAmount,
                CustomerId = customer1Id,
                AppointmentId = appt1.AppointmentId,
                Description = $"Booking payment for {currentSeasonService.Name} ({appt1.ConfirmationCode})",
                GatewayReferenceId = "gw_sim_seed_1001",
                IdempotencyKey = "seed-appt-1001",
                CreatedByUserId = customer1Id
            },
            new FinancialTransaction
            {
                ReferenceCode = "TXN-2026-1002",
                Type = TransactionType.Payment,
                Status = TransactionStatus.Completed,
                Amount = appt2.TotalAmount,
                CustomerId = customer2Id,
                AppointmentId = appt2.AppointmentId,
                Description = $"Booking payment for {currentSeasonService.Name} ({appt2.ConfirmationCode})",
                GatewayReferenceId = "gw_sim_seed_1002",
                IdempotencyKey = "seed-appt-1002",
                CreatedByUserId = customer2Id
            },
            new FinancialTransaction
            {
                ReferenceCode = "BILL-2026-0001",
                Type = TransactionType.BillPayment,
                Status = TransactionStatus.Completed,
                Amount = 340.50m,
                VendorName = "Northern Plains Mower & Snow Supply",
                Description = "Monthly commercial blade & snow-blower maintenance supplies",
                CreatedByUserId = financeId
            });

        // 7. Seed initial Audit Log entry
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = adminId,
            ActorEmail = admin.Email,
            ActorRole = nameof(UserRole.SystemAdmin),
            Action = "SYSTEM_INITIALIZED",
            TargetEntity = "Database",
            TargetId = "LSMS-v1.2",
            Outcome = "Success",
            Details = "Initialized LSMS relational database with SQLite immutability triggers, Fargo/Moorhead ZIPs, seasonal catalog, and RBAC demo accounts."
        });

        await db.SaveChangesAsync(cancellationToken);
    }

    private static DateTime NextBusinessDay(DateTime date)
    {
        while (date.DayOfWeek == DayOfWeek.Sunday)
        {
            date = date.AddDays(1);
        }
        return date;
    }
}
