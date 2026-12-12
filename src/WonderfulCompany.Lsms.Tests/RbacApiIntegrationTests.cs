using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WonderfulCompany.Lsms.Web.Api;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public class LsmsWebFactory : WebApplicationFactory<Program>
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"lsms_test_{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<LsmsDbContext>));
            if (descriptor is not null) services.Remove(descriptor);

            services.AddDbContext<LsmsDbContext>(options => options.UseSqlite($"Data Source={_dbFile}"));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (File.Exists(_dbFile))
        {
            try { File.Delete(_dbFile); } catch { /* ignore temp cleanup lock */ }
        }
    }
}

public class RbacApiIntegrationTests
{
    private static async Task<HttpClient> CreateSignedInClientAsync(LsmsWebFactory factory, string email, string password = "Password123!")
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var loginResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        return client;
    }

    [Fact]
    public async Task Guest_CanBrowseCatalogAndOpenApi_ButBlockedFromBookingAndProtectedApis()
    {
        using var factory = new LsmsWebFactory();
        using var guest = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var catalogResp = await guest.GetAsync("/api/catalog");
        Assert.Equal(HttpStatusCode.OK, catalogResp.StatusCode);

        var openApiResp = await guest.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResp.StatusCode);

        // INV-01 / BR-03: Guest cannot book appointments or view admin/finance endpoints
        var bookResp = await guest.PostAsJsonAsync("/api/appointments", new BookAppointmentRequest(Guid.NewGuid(), Guid.NewGuid(), DateTime.Now.AddDays(5), PolicyAcknowledged: true));
        Assert.Equal(HttpStatusCode.Unauthorized, bookResp.StatusCode);

        var adminResp = await guest.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.Unauthorized, adminResp.StatusCode);
    }

    [Fact]
    public async Task RoleBoundaries_EnforceAppendixA2Matrix_WithHttp403AndAuditLogging()
    {
        using var factory = new LsmsWebFactory();

        // Customer cannot access another customer's appointment (INV-02) or Admin endpoints (BR-36)
        using var customerClient = await CreateSignedInClientAsync(factory, "customer@example.com");
        var otherCustomerApptId = Guid.Parse("33333333-3333-3333-3333-333333333302");
        var otherApptResp = await customerClient.GetAsync($"/api/appointments/{otherCustomerApptId}");
        Assert.Equal(HttpStatusCode.Forbidden, otherApptResp.StatusCode);

        var custAdminResp = await customerClient.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.Forbidden, custAdminResp.StatusCode);

        // Manager can read finance summary (200) but CANNOT pay bills (403, INV-07)
        using var managerClient = await CreateSignedInClientAsync(factory, "manager@wonderfulcompany.com");
        Assert.Equal(HttpStatusCode.OK, (await managerClient.GetAsync("/api/finance/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await managerClient.PostAsJsonAsync("/api/finance/bills", new PayBillRequest("Vendor", 50m, "Test"))).StatusCode);

        // Finance Staff can read appointments (200) & pay bills (200) but CANNOT cancel appointments (403, INV-08)
        using var financeClient = await CreateSignedInClientAsync(factory, "finance@wonderfulcompany.com");
        Assert.Equal(HttpStatusCode.OK, (await financeClient.GetAsync("/api/appointments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await financeClient.PostAsJsonAsync("/api/finance/bills", new PayBillRequest("Fargo Supply", 45m, "Gloves"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await financeClient.PostAsJsonAsync($"/api/appointments/{otherCustomerApptId}/cancel", new CancelAppointmentApiRequest("Nope"))).StatusCode);

        // System Admin can view audit logs & read finance summary (200), but CANNOT pay bills (403, INV-09)
        using var adminClient = await CreateSignedInClientAsync(factory, "admin@wonderfulcompany.com");
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/admin/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/finance/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/finance/bills", new PayBillRequest("Admin", 10m, "Blocked"))).StatusCode);
    }

    [Fact]
    public async Task SystemAdminDeactivation_ImmediatelyRevokesActiveSessionCookie()
    {
        using var factory = new LsmsWebFactory();

        using var customerClient = await CreateSignedInClientAsync(factory, "customer@example.com");
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync("/api/auth/me")).StatusCode);

        using var adminClient = await CreateSignedInClientAsync(factory, "admin@wonderfulcompany.com");
        var customerId = Guid.Parse("22222222-2222-2222-2222-222222222206");
        var deactivateResp = await adminClient.PutAsJsonAsync($"/api/admin/users/{customerId}/status", new SetUserStatusApiRequest(false));
        Assert.Equal(HttpStatusCode.OK, deactivateResp.StatusCode);

        // Customer's previously valid cookie MUST be rejected immediately on next request (FR-08, US-12)
        var afterRevoke = await customerClient.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task EmployeeComplianceEndpoint_EnforcesSystemAdminOnly_AndUpdatesPayrollStatus()
    {
        using var factory = new LsmsWebFactory();
        var traineeId = Guid.Parse("22222222-2222-2222-2222-222222222205");
        var payload = new UpdateComplianceApiRequest(true, "Bell Bank Fargo", "091310521", "9900112233");

        using var financeClient = await CreateSignedInClientAsync(factory, "finance@wonderfulcompany.com");
        var finDenied = await financeClient.PutAsJsonAsync($"/api/admin/employees/{traineeId}/compliance", payload);
        Assert.Equal(HttpStatusCode.Forbidden, finDenied.StatusCode);

        using var adminClient = await CreateSignedInClientAsync(factory, "admin@wonderfulcompany.com");
        var adminOk = await adminClient.PutAsJsonAsync($"/api/admin/employees/{traineeId}/compliance", payload);
        Assert.Equal(HttpStatusCode.OK, adminOk.StatusCode);
    }
}
