using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Integrations;
using WonderfulCompany.Lsms.Web.Security;
using WonderfulCompany.Lsms.Web.Services;

namespace WonderfulCompany.Lsms.Tests;

public sealed class LsmsTestContext : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    public LsmsDbContext Db { get; }
    public IEncryptionService Encryption { get; }
    public IPasswordHasherService PasswordHasher { get; }
    public SimulatedPaymentGateway PaymentGateway { get; }
    public LocalZipAddressValidationService AddressValidator { get; }
    public DatabaseNotificationService Notifications { get; }
    public AchPayrollExportService PayrollExporter { get; }
    public AuditService Audit { get; }
    public AuthService Auth { get; }
    public CatalogService Catalog { get; }
    public BookingService Booking { get; }
    public FinanceService Finance { get; }
    public AdminService Admin { get; }

    private LsmsTestContext(SqliteConnection connection, LsmsDbContext db, IEncryptionService encryption, IPasswordHasherService hasher)
    {
        _connection = connection;
        Db = db;
        Encryption = encryption;
        PasswordHasher = hasher;
        PaymentGateway = new SimulatedPaymentGateway();
        AddressValidator = new LocalZipAddressValidationService(db);
        Notifications = new DatabaseNotificationService(db);
        PayrollExporter = new AchPayrollExportService();
        Audit = new AuditService(db);
        Auth = new AuthService(db, encryption, hasher, AddressValidator, Notifications, Audit);
        Catalog = new CatalogService(db, Audit);
        Booking = new BookingService(db, encryption, PaymentGateway, Notifications, Audit);
        Finance = new FinanceService(db, encryption, PaymentGateway, Notifications, PayrollExporter, Audit);
        Admin = new AdminService(db, encryption, hasher, Audit);
    }

    public static async Task<LsmsTestContext> CreateAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<LsmsDbContext>()
            .UseSqlite(connection)
            .Options;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Aes256Key"] = "Test-Suite-AES256-Key-WonderfulCompany-2026!"
            })
            .Build();

        var encryption = new AesEncryptionService(config);
        var hasher = new PasswordHasherService();
        var db = new LsmsDbContext(options);

        await DatabaseInitializer.InitializeAsync(db, encryption, hasher);
        return new LsmsTestContext(connection, db, encryption, hasher);
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
