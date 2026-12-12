using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Security;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Web.Api;

public record LoginRequest(string Email, string Password);
public record CancelAppointmentApiRequest(string? Reason);
public record AssignEmployeeApiRequest(Guid EmployeeId);
public record JobStatusApiRequest(AppointmentStatus Status);
public record ReviewRefundApiRequest(bool Approve, string Reason);
public record UpdateRoleApiRequest(UserRole Role);
public record SetUserStatusApiRequest(bool IsActive);
public record UpdateZipApiRequest(string ZipCode, string City, string State, bool IsActive);
public record UpdateComplianceApiRequest(bool UsWorkEligible, string? BankName, string? RoutingNumber, string? AccountNumber);

public static class LsmsApiEndpoints
{
    public static void MapLsmsEndpoints(this WebApplication app)
    {
        // Browser form-post login/logout endpoints for Blazor Interactive Server cookie authentication
        app.MapPost("/auth/login", async (
            HttpContext httpContext,
            [FromForm] string email,
            [FromForm] string password,
            [FromForm] string? returnUrl,
            AuthService authService,
            CancellationToken ct) =>
        {
            var result = await authService.AuthenticateAsync(email, password, ct);
            if (!result.Succeeded || result.Data is null)
            {
                var err = Uri.EscapeDataString(result.Message);
                return Results.Redirect($"/login?error={err}");
            }

            var principal = AuthService.BuildPrincipal(result.Data, CookieAuthenticationDefaults.AuthenticationScheme);
            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties { IsPersistent = false, AllowRefresh = true });

            if (!string.IsNullOrWhiteSpace(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//"))
            {
                return Results.Redirect(returnUrl);
            }

            var defaultHome = result.Data.Role switch
            {
                UserRole.Customer => "/customer/appointments",
                UserRole.Employee => "/employee/schedule",
                UserRole.Manager => "/manager",
                UserRole.FinanceStaff => "/finance",
                UserRole.SystemAdmin => "/admin",
                _ => "/"
            };

            return Results.Redirect(defaultHome);
        }).DisableAntiforgery().ExcludeFromDescription();

        app.MapPost("/auth/logout", async (HttpContext httpContext, AuditService audit, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(httpContext.User);
            if (actor.UserId.HasValue)
            {
                await audit.LogAsync(actor, "LOGOUT", "UserAccount", actor.UserId.Value.ToString(), "Success", "User signed out.", ct);
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        }).DisableAntiforgery().ExcludeFromDescription();

        // =========================================================================
        // RESTful JSON API (COM-02, COM-03, NFR-M3, Appendix A.2 RBAC Matrix)
        // =========================================================================
        var api = app.MapGroup("/api").WithTags("LSMS REST API");

        // --- Public / Auth Endpoints ---
        api.MapGet("/catalog", async (Season? season, CatalogService catalog, CancellationToken ct) =>
        {
            var items = await catalog.GetPublicCatalogAsync(season, includeInactive: false, ct);
            return Results.Ok(items);
        })
        .AllowAnonymous()
        .WithSummary("Browse public seasonal lawn service catalog (FR-01, BR-02)");

        api.MapGet("/supported-zips", async (CatalogService catalog, CancellationToken ct) =>
        {
            var zips = await catalog.GetSupportedZipCodesAsync(includeInactive: false, ct);
            return Results.Ok(zips);
        })
        .AllowAnonymous()
        .WithSummary("List active supported service-area ZIP codes (BR-05)");

        api.MapPost("/auth/register", async (RegisterCustomerRequest request, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.RegisterCustomerAsync(request, ct);
            return result.Succeeded
                ? Results.Created($"/api/users/{result.Data}", new { userId = result.Data, message = result.Message })
                : Results.BadRequest(new { error = result.Message });
        })
        .AllowAnonymous()
        .WithSummary("Register a new unique Customer account (FR-01, UC-01)");

        api.MapPost("/auth/login", async (LoginRequest request, HttpContext httpContext, AuthService authService, CancellationToken ct) =>
        {
            var result = await authService.AuthenticateAsync(request.Email, request.Password, ct);
            if (!result.Succeeded || result.Data is null)
            {
                return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var principal = AuthService.BuildPrincipal(result.Data, CookieAuthenticationDefaults.AuthenticationScheme);
            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                new AuthenticationProperties { IsPersistent = false, AllowRefresh = true });

            return Results.Ok(new
            {
                userId = result.Data.UserId,
                email = result.Data.Email,
                fullName = result.Data.FullName,
                role = result.Data.Role.ToString()
            });
        })
        .AllowAnonymous()
        .WithSummary("Authenticate and establish RBAC session cookie (FR-02)");

        api.MapPost("/auth/logout", async (HttpContext httpContext, AuditService audit, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(httpContext.User);
            if (actor.UserId.HasValue)
            {
                await audit.LogAsync(actor, "LOGOUT", "UserAccount", actor.UserId.Value.ToString(), "Success", "API sign-out.", ct);
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { message = "Signed out." });
        })
        .RequireAuthorization()
        .WithSummary("Sign out and clear session cookie");

        api.MapGet("/auth/me", (HttpContext httpContext) =>
        {
            var actor = AuthService.ToActor(httpContext.User);
            return Results.Ok(actor);
        })
        .RequireAuthorization()
        .WithSummary("Return authenticated user identity and RBAC role");

        // --- Appointments & Scheduling Endpoints (FR-03, FR-04, FR-05, FR-06) ---
        api.MapGet("/appointments/slots", async (DateOnly date, Guid serviceId, Guid? customerId, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var effectiveCustomerId = actor.Role == LsmsRoles.Customer ? actor.UserId : customerId;
            var slots = await booking.GetDaySlotsAsync(date, serviceId, effectiveCustomerId, ct);
            return Results.Ok(slots);
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.CustomerOrStaffScheduler })
        .WithSummary("Check available non-overlapping 1-hour slots for a date and service (UI-04)");

        api.MapGet("/appointments", async (HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var list = await booking.GetAppointmentsForActorAsync(actor, ct);
            return Results.Ok(list);
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.AppointmentReaders })
        .WithSummary("List appointments scoped to caller's RBAC permissions (Appendix A.2)");

        api.MapGet("/appointments/{id:guid}", async (Guid id, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.GetAppointmentByIdForActorAsync(id, actor, ct);
            if (!res.Succeeded)
            {
                return res.Message.StartsWith("Forbidden", StringComparison.OrdinalIgnoreCase)
                    ? Results.Json(new { error = res.Message }, statusCode: StatusCodes.Status403Forbidden)
                    : Results.NotFound(new { error = res.Message });
            }

            return Results.Ok(res.Data);
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.AppointmentReaders })
        .WithSummary("Get appointment details enforcing ownership/RBAC (INV-02)");

        api.MapPost("/appointments", async (BookAppointmentRequest request, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.BookAppointmentAsync(request, actor, ct);
            if (!res.Succeeded)
            {
                if (res.Message.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                    || res.Message.Contains("not permitted", StringComparison.OrdinalIgnoreCase)
                    || res.Message.Contains("only book", StringComparison.OrdinalIgnoreCase)
                    || res.Message.Contains("cannot grant discounts", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new { error = res.Message }, statusCode: StatusCodes.Status403Forbidden);
                }

                return Results.BadRequest(new { error = res.Message });
            }

            return Results.Created($"/api/appointments/{res.Data!.Appointments[0].AppointmentId}", res.Data);
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.CustomerOrStaffScheduler })
        .WithSummary("Book one-time or recurring seasonal lawn appointment with payment capture (FR-03, UC-02)");

        api.MapPost("/appointments/{id:guid}/cancel", async (Guid id, CancelAppointmentApiRequest? body, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.CancelAppointmentAsync(id, body?.Reason, actor, ct);
            if (!res.Succeeded)
            {
                if (res.Message.Contains("only cancel your own", StringComparison.OrdinalIgnoreCase)
                    || res.Message.Contains("not authorized", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new { error = res.Message }, statusCode: StatusCodes.Status403Forbidden);
                }

                return Results.BadRequest(new { error = res.Message });
            }

            return Results.Ok(new { message = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.CustomerOrStaffScheduler })
        .WithSummary("Cancel appointment (>24h policy for Customers; rebook instead of edit) (FR-04, PR-05)");

        api.MapPut("/appointments/{id:guid}/assign", async (Guid id, AssignEmployeeApiRequest body, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.AssignEmployeeAsync(id, body.EmployeeId, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.Manager })
        .WithSummary("Manager assigns a verified US work-eligible Employee to an appointment (FR-06)");

        api.MapPut("/appointments/{id:guid}/progress", async (Guid id, JobStatusApiRequest body, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.UpdateJobProgressAsync(id, body.Status, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.EmployeeOrManager })
        .WithSummary("Assigned Employee or Manager transitions Scheduled -> InProgress -> Completed (STD 4.3)");

        api.MapPost("/appointments/{id:guid}/refund-review", async (Guid id, ReviewRefundApiRequest body, HttpContext http, BookingService booking, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await booking.ReviewRefundRequestAsync(id, body.Approve, body.Reason, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.Manager })
        .WithSummary("Manager approves (-> RefundPending) or denies (-> Cancelled) customer refund request (FR-06, BR-33)");

        // --- Manager Pricing & Discounts Endpoints (FR-06) ---
        api.MapPost("/manager/services", async (UpsertServiceRequest request, HttpContext http, CatalogService catalog, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await catalog.UpsertServiceAsync(request, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.Manager })
        .WithSummary("Manager creates or updates seasonal service pricing (BR-31)");

        api.MapPost("/manager/discounts", async (CreateDiscountRequest request, HttpContext http, CatalogService catalog, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await catalog.CreateDiscountOfferAsync(request, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.Manager })
        .WithSummary("Manager creates promotional discount offer (BR-21)");

        api.MapPost("/manager/supported-zips", async (UpdateZipApiRequest request, HttpContext http, CatalogService catalog, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await catalog.UpsertSupportedZipAsync(request.ZipCode, request.City, request.State, request.IsActive, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = $"{LsmsRoles.Manager},{LsmsRoles.SystemAdmin}" })
        .WithSummary("Manager or System Admin manages supported service-area ZIP codes");

        // --- Financial Endpoints (FR-07, INV-07, INV-08, INV-09, INV-10) ---
        api.MapGet("/finance/summary", async (FinanceService finance, CancellationToken ct) =>
        {
            return Results.Ok(await finance.GetSummaryAsync(ct));
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinancialReaders })
        .WithSummary("Read-only financial status summary for Manager, Finance Staff, and System Admin (Appendix A.2)");

        api.MapGet("/finance/ledger", async (HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            Guid? customerFilter = actor.Role == LsmsRoles.Customer ? actor.UserId : null;
            return Results.Ok(await finance.GetLedgerAsync(customerFilter, ct));
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = $"{LsmsRoles.Customer},{LsmsRoles.FinancialReaders}" })
        .WithSummary("View immutable financial transactions (Customers see own receipts only; Managers/SysAdmin read-only)");

        api.MapPost("/finance/refunds/{appointmentId:guid}", async (Guid appointmentId, HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await finance.ExecuteApprovedRefundAsync(appointmentId, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinanceStaff })
        .WithSummary("Finance Staff executes Manager-approved refund via Payment Gateway (FR-07, BR-25)");

        api.MapPost("/finance/invoices/{appointmentId:guid}", async (Guid appointmentId, HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await finance.GenerateCustomerInvoiceAsync(appointmentId, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinanceStaff })
        .WithSummary("Finance Staff generates and emails customer invoice (FR-07)");

        api.MapPost("/finance/bills", async (PayBillRequest request, HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await finance.PayCompanyBillAsync(request, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinanceStaff })
        .WithSummary("Finance Staff pays company bill and writes immutable ledger record (BR-24)");

        api.MapPost("/finance/payroll", async (ProcessPayrollRequest request, HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await finance.ProcessPayrollBatchAsync(request, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinanceStaff })
        .WithSummary("Finance Staff disburses employee payroll and generates ACH summary (BR-26, PR-02)");

        api.MapPost("/finance/adjustments", async (AdjustmentRequest request, HttpContext http, FinanceService finance, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await finance.RecordAdjustmentAsync(request, actor, ct);
            return res.Succeeded ? Results.Ok(res.Data) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.FinanceStaff })
        .WithSummary("Finance Staff records auditable compensating adjustment for immutable ledger (BR-34, INV-10)");

        // --- System Admin Endpoints (FR-08, UC-07, BR-29, BR-35) ---
        api.MapGet("/admin/users", async (AdminService admin, CancellationToken ct) =>
        {
            return Results.Ok(await admin.GetAllUsersAsync(ct));
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin lists all user accounts and RBAC roles (FR-08)");

        api.MapPost("/admin/users", async (CreateStaffUserRequest request, HttpContext http, AdminService admin, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await admin.CreateStaffUserAsync(request, actor, ct);
            return res.Succeeded ? Results.Created($"/api/admin/users/{res.Data}", new { userId = res.Data, message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin creates internal staff user account (FR-08)");

        api.MapPut("/admin/users/{id:guid}/role", async (Guid id, UpdateRoleApiRequest body, HttpContext http, AdminService admin, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await admin.UpdateUserRoleAsync(id, body.Role, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin updates RBAC role and immediately revokes active sessions (FR-08)");

        api.MapPut("/admin/users/{id:guid}/status", async (Guid id, SetUserStatusApiRequest body, HttpContext http, AdminService admin, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await admin.SetUserActiveStatusAsync(id, body.IsActive, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin activates or deactivates a user account with instant session revocation (FR-08)");

        api.MapPut("/admin/employees/{id:guid}/compliance", async (Guid id, UpdateComplianceApiRequest body, HttpContext http, AdminService admin, CancellationToken ct) =>
        {
            var actor = AuthService.ToActor(http.User);
            var res = await admin.UpdateEmployeePayrollComplianceAsync(id, body.UsWorkEligible, body.BankName, body.RoutingNumber, body.AccountNumber, actor, ct);
            return res.Succeeded ? Results.Ok(new { message = res.Message }) : Results.BadRequest(new { error = res.Message });
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin updates employee U.S. work eligibility and encrypted payroll bank details (PR-02, BR-16)");

        api.MapGet("/admin/audit-logs", async (string? role, string? action, string? search, AuditService audit, CancellationToken ct) =>
        {
            return Results.Ok(await audit.QueryLogsAsync(role, action, search, take: 200, ct: ct));
        })
        .RequireAuthorization(new AuthorizeAttribute { Roles = LsmsRoles.SystemAdmin })
        .WithSummary("System Admin inspects filterable append-only audit logs (FR-08, NFR-S4)");
    }
}
