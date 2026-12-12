using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public class BookingAndPolicyTests
{
    private static DateTime NextWeekdayInMonth(int year, int month, int day, int hour)
    {
        var dt = new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local);
        while (dt.DayOfWeek == DayOfWeek.Sunday) dt = dt.AddDays(1);
        return dt;
    }

    [Fact]
    public async Task BookAppointment_EnforcesSeasonMatch_Overlap_OneWeekSpacing_PolicyAck_AndPaymentDecline()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var cust1 = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var cust2 = await ctx.Db.Users.FirstAsync(u => u.Email == "sarah.homeowner@example.com");
        var summerMow = await ctx.Db.ServiceCatalog.FirstAsync(s => s.Season == Season.Summer);
        var springClean = await ctx.Db.ServiceCatalog.FirstAsync(s => s.Season == Season.Spring);

        var actor1 = new ActorContext(cust1.UserId, cust1.Email, nameof(UserRole.Customer));
        var actor2 = new ActorContext(cust2.UserId, cust2.Email, nameof(UserRole.Customer));

        var futureYear = DateTime.Today.Year + 1;
        var julySlot = NextWeekdayInMonth(futureYear, 7, 10, 9);

        // OR-01: Must acknowledge 24h cancellation & refund policy
        var noAck = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, summerMow.ServiceId, julySlot, PolicyAcknowledged: false), actor1);
        Assert.False(noAck.Succeeded);
        Assert.Contains("acknowledge", noAck.Message, StringComparison.OrdinalIgnoreCase);

        // BR-13: Seasonal mismatch (Spring service in July -> rejected)
        var wrongSeason = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, springClean.ServiceId, julySlot, PolicyAcknowledged: true), actor1);
        Assert.False(wrongSeason.Succeeded);
        Assert.Contains("Seasonal mismatch", wrongSeason.Message);

        // Sequence 4.1: Declined payment token leaves NO appointment locked
        var declined = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, summerMow.ServiceId, julySlot, PaymentTokenOverride: "tok_decline_9999", PolicyAcknowledged: true), actor1);
        Assert.False(declined.Succeeded);
        Assert.Contains("Payment failed", declined.Message);
        Assert.False(await ctx.Db.Appointments.AnyAsync(a => a.StartTimeLocal == julySlot));

        // Valid booking succeeds with promo code NEIGHBOR10 (10% off)
        var ok = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, summerMow.ServiceId, julySlot, DiscountCode: "NEIGHBOR10", PolicyAcknowledged: true), actor1);
        Assert.True(ok.Succeeded, ok.Message);
        Assert.Equal(decimal.Round(summerMow.BasePrice * 0.90m, 2), ok.Data!.TotalCharged);

        // BR-10: Another customer booking the exact same slot is rejected (non-overlap)
        var overlap = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust2.UserId, summerMow.ServiceId, julySlot, PolicyAcknowledged: true), actor2);
        Assert.False(overlap.Succeeded);
        Assert.Contains("Time slot conflict", overlap.Message);

        // BR-11 / PR-04: Same customer booking 3 days later (< 7 days) is rejected
        var tooCloseSlot = NextWeekdayInMonth(futureYear, 7, 13, 14);
        var spacingFail = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, summerMow.ServiceId, tooCloseSlot, PolicyAcknowledged: true), actor1);
        Assert.False(spacingFail.Succeeded);
        Assert.Contains("1-Week spacing", spacingFail.Message);

        // Exactly 7 days later (weekly recurring spacing) succeeds!
        var nextWeekSlot = julySlot.AddDays(7);
        var weekOk = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust1.UserId, summerMow.ServiceId, nextWeekSlot, PolicyAcknowledged: true), actor1);
        Assert.True(weekOk.Succeeded, weekOk.Message);
    }

    [Fact]
    public async Task CancelAppointment_BlocksWithin24Hours_AndAllowsOver24HoursReleasingSlot()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var cust = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var service = await ctx.Db.ServiceCatalog.FirstAsync();
        var actor = new ActorContext(cust.UserId, cust.Email, nameof(UserRole.Customer));

        // Insert a Scheduled appointment starting in 6 hours (<= 24h)
        var soonStartUtc = DateTime.UtcNow.AddHours(6);
        var soonAppt = new Appointment
        {
            ConfirmationCode = "WC-SOON-001",
            CustomerId = cust.UserId,
            ServiceId = service.ServiceId,
            StartTimeLocal = soonStartUtc.ToLocalTime(),
            EndTimeLocal = soonStartUtc.AddHours(1).ToLocalTime(),
            StartTimeUtc = soonStartUtc,
            EndTimeUtc = soonStartUtc.AddHours(1),
            BasePrice = 75m,
            TotalAmount = 75m,
            Status = AppointmentStatus.Scheduled,
            PolicyAcknowledged = true
        };
        ctx.Db.Appointments.Add(soonAppt);
        await ctx.Db.SaveChangesAsync();

        // PR-05 / INV-05: <= 24h blocked
        var blocked = await ctx.Booking.CancelAppointmentAsync(soonAppt.AppointmentId, "Too late", actor);
        Assert.False(blocked.Succeeded);
        Assert.Contains("24 hours", blocked.Message);

        // Seeded WC-2026-1001 is +3 days away (> 24h) -> succeeds & releases slot
        var futureAppt = await ctx.Db.Appointments.FirstAsync(a => a.ConfirmationCode == "WC-2026-1001");
        var cancelled = await ctx.Booking.CancelAppointmentAsync(futureAppt.AppointmentId, "Schedule changed", actor);
        Assert.True(cancelled.Succeeded, cancelled.Message);

        var updated = await ctx.Db.Appointments.AsNoTracking().FirstAsync(a => a.AppointmentId == futureAppt.AppointmentId);
        Assert.Equal(AppointmentStatus.CancellationRequested, updated.Status);
    }

    [Fact]
    public async Task EmployeeRestrictions_BlocksSelfBooking_UnauthorizedDiscounts_AndRefundApprovals()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var emp = await ctx.Db.Users.FirstAsync(u => u.Email == "employee@wonderfulcompany.com");
        var cust = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var summerMow = await ctx.Db.ServiceCatalog.FirstAsync(s => s.Season == Season.Summer);
        var empActor = new ActorContext(emp.UserId, emp.Email, nameof(UserRole.Employee));
        var julySlot = NextWeekdayInMonth(DateTime.Today.Year + 1, 7, 20, 10);

        // BR-15 / INV-06: Employee self-booking blocked
        var selfBook = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(emp.UserId, summerMow.ServiceId, julySlot, PolicyAcknowledged: true), empActor);
        Assert.False(selfBook.Succeeded);
        Assert.Contains("themselves", selfBook.Message, StringComparison.OrdinalIgnoreCase);

        // BR-14 / INV-06: Employee cannot grant manual discount without Manager approval
        var discountAttempt = await ctx.Booking.BookAppointmentAsync(
            new BookAppointmentRequest(cust.UserId, summerMow.ServiceId, julySlot, ManagerOverrideDiscountPercent: 20m, PolicyAcknowledged: true), empActor);
        Assert.False(discountAttempt.Succeeded);
        Assert.Contains("Manager approval", discountAttempt.Message);

        // BR-14 / INV-06: Employee cannot approve refunds
        var cancelReqAppt = await ctx.Db.Appointments.FirstAsync(a => a.Status == AppointmentStatus.CancellationRequested);
        var refundAttempt = await ctx.Booking.ReviewRefundRequestAsync(cancelReqAppt.AppointmentId, true, "Trying", empActor);
        Assert.False(refundAttempt.Succeeded);
        Assert.Contains("Only Managers", refundAttempt.Message);
    }
}
