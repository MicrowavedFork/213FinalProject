using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Api;
using WonderfulCompany.Lsms.Web.Components;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Integrations;
using WonderfulCompany.Lsms.Web.Security;
using WonderfulCompany.Lsms.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Add Razor / Blazor Interactive Server components
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Serialize enums as readable strings & guard against accidental circular references in JSON APIs
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.SerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
});

// OpenAPI 3.x documentation (NFR-M3)
builder.Services.AddOpenApi();

// SQLite ACID Relational Database (SW-04, Section 3.8)
var connectionString = builder.Configuration.GetConnectionString("LsmsDb")
    ?? "Data Source=lsms.db";

builder.Services.AddDbContext<LsmsDbContext>(options =>
    options.UseSqlite(connectionString));

// Security & Encryption Services (NFR-S1, NFR-S2)
builder.Services.AddSingleton<IEncryptionService, AesEncryptionService>();
builder.Services.AddSingleton<IPasswordHasherService, PasswordHasherService>();

// Simulated External Integrations (SW-01, SW-02, SW-03, SW-05)
builder.Services.AddSingleton<IPaymentGateway, SimulatedPaymentGateway>();
builder.Services.AddSingleton<IPayrollDisbursementService, AchPayrollExportService>();
builder.Services.AddScoped<IAddressValidationService, LocalZipAddressValidationService>();
builder.Services.AddScoped<INotificationService, DatabaseNotificationService>();

// Core Domain Services (NFR-M1 Modular Architecture)
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddScoped<FinanceService>();
builder.Services.AddScoped<AdminService>();

// Portable Data Protection key storage (NFR-PO2) — avoids OS user-profile path issues in containers/sandboxes
if (builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddDataProtection()
        .UseEphemeralDataProtectionProvider();
}
else
{
    var keyDir = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtectionKeys");
    Directory.CreateDirectory(keyDir);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keyDir));
}

// Cookie Authentication & Server-Side RBAC (FR-02, COM-03, NFR-S2, NFR-S3)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "WonderfulCompany.Lsms.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/access-denied";
        options.ExpireTimeSpan = TimeSpan.FromMinutes(30); // NFR-S2: 30-minute inactivity timeout
        options.SlidingExpiration = true;

        options.Events = new CookieAuthenticationEvents
        {
            // Immediate session revocation when System Admin deactivates a user or changes their RBAC role (FR-08, US-12)
            OnValidatePrincipal = async context =>
            {
                var userIdStr = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                var tokenStamp = context.Principal?.FindFirstValue("SecurityStamp");
                var tokenRole = context.Principal?.FindFirstValue(ClaimTypes.Role);

                if (!Guid.TryParse(userIdStr, out var userId) || string.IsNullOrEmpty(tokenStamp))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                var db = context.HttpContext.RequestServices.GetRequiredService<LsmsDbContext>();
                var user = await db.Users.AsNoTracking()
                    .Where(u => u.UserId == userId)
                    .Select(u => new { u.IsActive, u.SecurityStamp, u.Role })
                    .FirstOrDefaultAsync();

                if (user is null || !user.IsActive || user.SecurityStamp != tokenStamp || user.Role.ToString() != tokenRole)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            },

            // Return 401 JSON for unauthenticated API calls instead of HTML redirect (COM-02, BR-03)
            OnRedirectToLogin = async context =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    var audit = context.HttpContext.RequestServices.GetRequiredService<AuditService>();
                    await audit.LogAsync(ActorContext.Guest, "UNAUTHENTICATED_ACCESS", "ApiEndpoint", context.Request.Path, "Denied", $"Blocked unauthenticated {context.Request.Method} {context.Request.Path} (BR-03).");
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Authentication required. Guests must register or sign in first (BR-03)." });
                    return;
                }

                context.Response.Redirect(context.RedirectUri);
            },

            // Return 403 JSON & log RBAC violation for unauthorized direct URL/API access (FR-02, COM-03, BR-36, INV-10)
            OnRedirectToAccessDenied = async context =>
            {
                var audit = context.HttpContext.RequestServices.GetRequiredService<AuditService>();
                var actor = AuthService.ToActor(context.HttpContext.User);
                await audit.LogAsync(actor, "AUTHORIZATION_DENIED", "ProtectedRoute", context.Request.Path, "Forbidden", $"Role {actor.Role} denied {context.Request.Method} {context.Request.Path} (BR-36).");

                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { error = $"Forbidden: Role '{actor.Role}' is not authorized to access {context.Request.Path} (RBAC / BR-36)." });
                    return;
                }

                context.Response.Redirect(context.RedirectUri);
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

// Initialize SQLite schema, immutability triggers, and seed data
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<LsmsDbContext>();
    var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
    var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasherService>();
    await DatabaseInitializer.InitializeAsync(db, encryption, hasher);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

if (!app.Environment.IsEnvironment("Testing"))
{
    // HTTPS redirection when running in standard environments (COM-01)
    if (app.Urls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
    {
        app.UseHttpsRedirection();
    }
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// OpenAPI 3.x specification endpoint (NFR-M3)
app.MapOpenApi();

// Map LSMS REST API & Cookie Auth endpoints
app.MapLsmsEndpoints();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
