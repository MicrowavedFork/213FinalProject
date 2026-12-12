using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public class AuthAndSecurityTests
{
    [Fact]
    public async Task Aes256Encryption_RoundTripsSensitivePiiAndHidesPlaintext()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        const string secret = "091310521-4400991101";

        var cipher1 = ctx.Encryption.Encrypt(secret);
        var cipher2 = ctx.Encryption.Encrypt(secret);

        Assert.NotEqual(secret, cipher1);
        Assert.NotEqual(cipher1, cipher2); // Random nonce per encryption
        Assert.Equal(secret, ctx.Encryption.Decrypt(cipher1));
        Assert.Equal(secret, ctx.Encryption.Decrypt(cipher2));
    }

    [Fact]
    public async Task RegisterCustomer_ValidFargoAdult_SucceedsAndEncryptsPii()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();

        var res = await ctx.Auth.RegisterCustomerAsync(new RegisterCustomerRequest(
            "Morgan Peterson",
            new DateOnly(1992, 4, 10),
            "morgan@example.com",
            "701-555-0177",
            "505 Broadway N",
            "Fargo",
            "ND",
            "58102",
            "StrongPass123!",
            "tok_visa_4242_morgan",
            "Visa",
            "4242"));

        Assert.True(res.Succeeded, res.Message);

        var saved = await ctx.Db.Users.Include(u => u.CustomerProfile).FirstAsync(u => u.UserId == res.Data);
        Assert.NotEqual("Morgan Peterson", saved.FullNameEncrypted);
        Assert.NotEqual("505 Broadway N", saved.CustomerProfile!.StreetAddressEncrypted);
        Assert.Equal("Morgan Peterson", ctx.Encryption.Decrypt(saved.FullNameEncrypted));
        Assert.Equal("505 Broadway N", ctx.Encryption.Decrypt(saved.CustomerProfile.StreetAddressEncrypted));
    }

    [Fact]
    public async Task RegisterCustomer_RejectsUnder18_UnsupportedZip_AndDuplicateEmailOrAddress()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();

        // PR-01: Under 18
        var underage = await ctx.Auth.RegisterCustomerAsync(new RegisterCustomerRequest(
            "Young Homeowner", DateOnly.FromDateTime(DateTime.Today.AddYears(-17)),
            "minor@example.com", "701-555-0111", "101 Oak St", "Fargo", "ND", "58102", "StrongPass123!"));
        Assert.False(underage.Succeeded);
        Assert.Contains("18", underage.Message);

        // BR-05: Outside Fargo/Moorhead supported ZIPs
        var badZip = await ctx.Auth.RegisterCustomerAsync(new RegisterCustomerRequest(
            "Out Of Area", new DateOnly(1990, 1, 1),
            "out@example.com", "701-555-0112", "101 Oak St", "Seattle", "WA", "98101", "StrongPass123!"));
        Assert.False(badZip.Succeeded);
        Assert.Contains("outside", badZip.Message, StringComparison.OrdinalIgnoreCase);

        // BR-06: Duplicate email (seeded customer@example.com)
        var dupEmail = await ctx.Auth.RegisterCustomerAsync(new RegisterCustomerRequest(
            "Duplicate Email", new DateOnly(1990, 1, 1),
            "customer@example.com", "701-555-0113", "999 Elm St", "Fargo", "ND", "58103", "StrongPass123!"));
        Assert.False(dupEmail.Succeeded);
        Assert.Contains("already exists", dupEmail.Message, StringComparison.OrdinalIgnoreCase);

        // BR-06: Duplicate residential address (seeded 1420 University Dr N, 58102)
        var dupAddr = await ctx.Auth.RegisterCustomerAsync(new RegisterCustomerRequest(
            "Same House", new DateOnly(1990, 1, 1),
            "roommate@example.com", "701-555-0114", "1420   university dr n", "Fargo", "ND", "58102", "StrongPass123!"));
        Assert.False(dupAddr.Succeeded);
        Assert.Contains("residential address", dupAddr.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_LocksAccountAfter5ConsecutiveFailures_For15Minutes()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();

        for (int i = 0; i < 5; i++)
        {
            var fail = await ctx.Auth.AuthenticateAsync("customer@example.com", "WrongPassword!");
            Assert.False(fail.Succeeded);
        }

        // 6th attempt even with valid password must be locked out (FR-02, US-03)
        var locked = await ctx.Auth.AuthenticateAsync("customer@example.com", "Password123!");
        Assert.False(locked.Succeeded);
        Assert.Contains("locked", locked.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Admin_CannotDeactivateSoleActiveSystemAdmin_AndDeactivationRotatesSecurityStamp()
    {
        await using var ctx = await LsmsTestContext.CreateAsync();
        var admin = await ctx.Db.Users.FirstAsync(u => u.Role == UserRole.SystemAdmin);
        var customer = await ctx.Db.Users.FirstAsync(u => u.Email == "customer@example.com");
        var adminActor = new ActorContext(admin.UserId, admin.Email, nameof(UserRole.SystemAdmin));

        // FR-08: Prevent sole System Admin lockout
        var selfDeactivate = await ctx.Admin.SetUserActiveStatusAsync(admin.UserId, false, adminActor);
        Assert.False(selfDeactivate.Succeeded);
        Assert.Contains("sole remaining active System Administrator", selfDeactivate.Message);

        // Deactivating customer immediately rotates SecurityStamp and blocks login
        var oldStamp = customer.SecurityStamp;
        var deact = await ctx.Admin.SetUserActiveStatusAsync(customer.UserId, false, adminActor);
        Assert.True(deact.Succeeded);

        var reloaded = await ctx.Db.Users.AsNoTracking().FirstAsync(u => u.UserId == customer.UserId);
        Assert.False(reloaded.IsActive);
        Assert.NotEqual(oldStamp, reloaded.SecurityStamp);

        var loginAttempt = await ctx.Auth.AuthenticateAsync(customer.Email, "Password123!");
        Assert.False(loginAttempt.Succeeded);
        Assert.Contains("deactivated", loginAttempt.Message, StringComparison.OrdinalIgnoreCase);
    }
}
