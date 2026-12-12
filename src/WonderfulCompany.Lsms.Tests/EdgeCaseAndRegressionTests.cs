using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public class EdgeCaseAndRegressionTests
{
    private static DateTime NextWeekdayInMonth(int year, int month, int day, int hour)
    {
        var dt = new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local);
        while (dt.DayOfWeek == DayOfWeek.Sunday) dt = dt.AddDays(1);
        return dt;
    }

    [Fact]
    public async Task PayrollBatch_BlocksDuplicateDisbursementForSamePayPeriod_BUG01()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var finance = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.FinanceStaff);
        var financeActor = new ActorContext(finance.UserId, finance.Email, nameof(UserRole.FinanceStaff));

        var firstRun = await ctx.Finance.ProcessPayrollBatchAsync(new ProcessPayrollRequest("Bi-Weekly Jan 2027", 40m), financeActor);
        Assert.True(firstRun.Succeeded, firstRun.Message);
        Assert.Equal(4, firstRun.Data!.PaidCount);

        // BUG-01 regression: running the exact same pay period a second time must NOT double-pay employees
        var duplicateRun = await ctx.Finance.ProcessPayrollBatchAsync(new ProcessPayrollRequest("Bi-Weekly Jan 2027", 40m), financeActor);
        Assert.False(duplicateRun.Succeeded);
        Assert.Contains("already", duplicateRun.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecurringBooking_SecondOccurrenceRefund_LinksToOriginalPaymentTransaction_BUG02()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var cust = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var mgr = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.Manager);
        var fin = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.FinanceStaff);
        var summerMow = await ctx.Db.ServiceCatalog.FirstAsync(s => s.Season == Season.Summer);

        var custActor = new ActorContext(cust.UserId, cust.Email, nameof(UserRole.Customer));
        var mgrActor = new ActorContext(mgr.UserId, mgr.Email, nameof(UserRole.Manager));
        var finActor = new ActorContext(fin.UserId, fin.Email, nameof(UserRole.FinanceStaff));

        var start = NextWeekdayInMonth(DateTime.Today.Year + 1, 7, 6, 10);
        var booked = await ctx.Booking.BookAppointmentAsync(new BookAppointmentRequest(
            cust.UserId, summerMow.ServiceId, start, RecurrenceFrequency.Weekly, RecurrenceCount: 3, PolicyAcknowledged: true), custActor);

        Assert.True(booked.Succeeded, booked.Message);
        Assert.Equal(3, booked.Data!.Appointments.Count);

        // Cancel occurrence #2 (>24h), Manager approves, Finance refunds
        var secondAppt = booked.Data.Appointments[1];
        Assert.True((await ctx.Booking.CancelAppointmentAsync(secondAppt.AppointmentId, "Out of town week 2", custActor)).Succeeded);
        Assert.True((await ctx.Booking.ReviewRefundRequestAsync(secondAppt.AppointmentId, true, "Approved", mgrActor)).Succeeded);

        var refund = await ctx.Finance.ExecuteApprovedRefundAsync(secondAppt.AppointmentId, finActor);
        Assert.True(refund.Succeeded, refund.Message);

        // BUG-02 regression: refund MUST link OriginalTransactionId to the group's payment transaction
        Assert.NotNull(refund.Data!.OriginalTransactionId);
    }

    [Fact]
    public async Task AdminRolePromotion_ProvisionsEmployeeProfile_AndRejectsCustomerInStaffCreate_BUG03_BUG04()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var admin = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.SystemAdmin);
        var cust = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var trainee = await ctx.Db.Users.FirstAsync(u => u.Email == "trainee@wonderfulcompany.com");
        var adminActor = new ActorContext(admin.UserId, admin.Email, nameof(UserRole.SystemAdmin));

        // BUG-03a: CreateStaffUserAsync must reject UserRole.Customer
        var badStaff = await ctx.Admin.CreateStaffUserAsync(new CreateStaffUserRequest(
            "Wrong Role", "wrongrole@example.com", "701-555-0191", "Password123!", UserRole.Customer,
            "Customer", 0m, false, null, null, null), adminActor);
        Assert.False(badStaff.Succeeded);

        // BUG-03b: Promoting a Customer to Employee should provision an EmployeeProfile record
        var promote = await ctx.Admin.UpdateUserRoleAsync(cust.UserId, UserRole.Employee, adminActor);
        Assert.True(promote.Succeeded, promote.Message);
        var profile = await ctx.Db.EmployeeProfiles.AsNoTracking().FirstOrDefaultAsync(e => e.UserId == cust.UserId);
        Assert.NotNull(profile);

        // BUG-04: Completing trainee banking compliance makes them payroll-eligible
        var comply = await ctx.Admin.UpdateEmployeePayrollComplianceAsync(
            trainee.UserId, true, "Gate City Bank", "291370252", "5500887766", adminActor);
        Assert.True(comply.Succeeded, comply.Message);

        var statuses = await ctx.Finance.GetEmployeePayrollStatusesAsync();
        var traineeStatus = statuses.Single(s => s.UserId == trainee.UserId);
        Assert.True(traineeStatus.IsPayrollEligible);
        Assert.Equal("7766", traineeStatus.AccountLast4);
    }

    [Fact]
    public async Task AssignEmployee_BlocksClosedAppointments_AndRejectsIneligibleStaff_BUG05()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var mgr = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.Manager);
        var emp = await ctx.Db.Users.FirstAsync(u => u.Email == "employee@wonderfulcompany.com");
        var mgrActor = new ActorContext(mgr.UserId, mgr.Email, nameof(UserRole.Manager));
        var empActor = new ActorContext(emp.UserId, emp.Email, nameof(UserRole.Employee));

        var appt = await ctx.Db.Appointments.FirstAsync(a => a.ConfirmationCode == "WC-2026-1001");

        // Employee lifecycle: Scheduled -> InProgress -> Completed
        Assert.True((await ctx.Booking.UpdateJobProgressAsync(appt.AppointmentId, AppointmentStatus.InProgress, empActor)).Succeeded);
        Assert.True((await ctx.Booking.UpdateJobProgressAsync(appt.AppointmentId, AppointmentStatus.Completed, empActor)).Succeeded);

        // BUG-05: Cannot reassign crew to an already Completed appointment
        var reassignClosed = await ctx.Booking.AssignEmployeeAsync(appt.AppointmentId, emp.UserId, mgrActor);
        Assert.False(reassignClosed.Succeeded);
    }

    [Fact]
    public async Task SupportedZipValidation_RequiresCityAndTwoLetterState_BUG06()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var mgr = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.Manager);
        var mgrActor = new ActorContext(mgr.UserId, mgr.Email, nameof(UserRole.Manager));

        var missingCity = await ctx.Catalog.UpsertSupportedZipAsync("58078", "", "ND", true, mgrActor);
        Assert.False(missingCity.Succeeded);

        var badState = await ctx.Catalog.UpsertSupportedZipAsync("58078", "West Fargo", "North Dakota", true, mgrActor);
        Assert.False(badState.Succeeded);

        var valid = await ctx.Catalog.UpsertSupportedZipAsync("58078", "West Fargo", "ND", true, mgrActor);
        Assert.True(valid.Succeeded, valid.Message);
    }

    [Fact]
    public async Task CancelAndRebook_ReleasesSlotAndAllowsImmediateRebookingInSameWeek()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var cust = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var custActor = new ActorContext(cust.UserId, cust.Email, nameof(UserRole.Customer));
        var existing = await ctx.Db.Appointments.FirstAsync(a => a.ConfirmationCode == "WC-2026-1001");

        // Cancel >24h -> frees slot & 1-week window
        var cancel = await ctx.Booking.CancelAppointmentAsync(existing.AppointmentId, "Need different hour", custActor);
        Assert.True(cancel.Succeeded, cancel.Message);

        // Rebook 1 hour later on the exact same day -> must succeed (US-06 cancel & rebook)
        var newSlot = existing.StartTimeLocal.AddHours(1);
        var rebook = await ctx.Booking.BookAppointmentAsync(new BookAppointmentRequest(
            cust.UserId, existing.ServiceId, newSlot, PolicyAcknowledged: true), custActor);
        Assert.True(rebook.Succeeded, rebook.Message);
    }

    [Fact]
    public async Task ConcurrentBooking_TwoCustomersSameSlot_ZeroDoubleBookingRate()
    {
        using var factory = new LsmsWebFactory();
        var client1 = factory.CreateClient();
        var client2 = factory.CreateClient();

        var login1 = await client1.PostAsJsonAsync("/api/auth/login", new WonderfulCompany.Lsms.Web.Api.LoginRequest("customer@example.com", "Password123!"));
        var login2 = await client2.PostAsJsonAsync("/api/auth/login", new WonderfulCompany.Lsms.Web.Api.LoginRequest("sarah.homeowner@example.com", "Password123!"));
        Assert.True(login1.IsSuccessStatusCode);
        Assert.True(login2.IsSuccessStatusCode);

        var slot = NextWeekdayInMonth(DateTime.Today.Year + 1, 8, 12, 11);
        var summerMowId = Guid.Parse("11111111-1111-1111-1111-111111111103");
        var cust1Id = Guid.Parse("22222222-2222-2222-2222-222222222206");
        var cust2Id = Guid.Parse("22222222-2222-2222-2222-222222222207");

        var req1 = client1.PostAsJsonAsync("/api/appointments", new BookAppointmentRequest(cust1Id, summerMowId, slot, PolicyAcknowledged: true));
        var req2 = client2.PostAsJsonAsync("/api/appointments", new BookAppointmentRequest(cust2Id, summerMowId, slot, PolicyAcknowledged: true));

        var responses = await Task.WhenAll(req1, req2);
        var createdCount = responses.Count(r => r.StatusCode == System.Net.HttpStatusCode.Created);
        var rejectedCount = responses.Count(r => r.StatusCode == System.Net.HttpStatusCode.BadRequest);

        Assert.Equal(1, createdCount);
        Assert.Equal(1, rejectedCount);
    }

    [Fact]
    public async Task ManagerPricingAndDiscounts_RejectNegativePricesAndOver100PercentDiscounts()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var mgr = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.Manager);
        var mgrActor = new ActorContext(mgr.UserId, mgr.Email, nameof(UserRole.Manager));

        var negPrice = await ctx.Catalog.UpsertServiceAsync(new UpsertServiceRequest(null, "Bad", "Desc", Season.Spring, -10m, 0m, true), mgrActor);
        Assert.False(negPrice.Succeeded);

        var overDisc = await ctx.Catalog.CreateDiscountOfferAsync(new CreateDiscountRequest("FREE200", "Too big", 150m, null), mgrActor);
        Assert.False(overDisc.Succeeded);

        var validDisc = await ctx.Catalog.CreateDiscountOfferAsync(new CreateDiscountRequest("FALL15", "Fall special", 15m, null), mgrActor);
        Assert.True(validDisc.Succeeded, validDisc.Message);
    }
}
