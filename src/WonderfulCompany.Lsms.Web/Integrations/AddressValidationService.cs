using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;

namespace WonderfulCompany.Lsms.Web.Integrations;

public record AddressValidationResult(bool IsValid, string? ErrorMessage, string NormalizedKey, string CleanZip);

public interface IAddressValidationService
{
    Task<AddressValidationResult> ValidateResidentialAddressAsync(
        string streetAddress,
        string city,
        string state,
        string zipCode,
        CancellationToken ct = default);
}

/// <summary>
/// Validates USPS 5-digit ZIP format and enforces Wonderful Company's active geographic service boundary (SW-02, BR-05, OR-02).
/// </summary>
public sealed partial class LocalZipAddressValidationService(LsmsDbContext db) : IAddressValidationService
{
    [GeneratedRegex(@"^\d{5}$")]
    private static partial Regex UspsZipRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public async Task<AddressValidationResult> ValidateResidentialAddressAsync(
        string streetAddress,
        string city,
        string state,
        string zipCode,
        CancellationToken ct = default)
    {
        var cleanStreet = MultiSpaceRegex().Replace((streetAddress ?? string.Empty).Trim(), " ");
        var cleanCity = (city ?? string.Empty).Trim();
        var cleanState = (state ?? string.Empty).Trim().ToUpperInvariant();
        var cleanZip = (zipCode ?? string.Empty).Trim();

        if (cleanStreet.Length < 5 || string.IsNullOrWhiteSpace(cleanCity) || cleanState.Length != 2)
        {
            return new AddressValidationResult(false, "Please enter a complete residential street address, city, and 2-letter US state.", string.Empty, cleanZip);
        }

        if (!UspsZipRegex().IsMatch(cleanZip))
        {
            return new AddressValidationResult(false, "ZIP code must be a valid 5-digit US Postal Service ZIP code.", string.Empty, cleanZip);
        }

        var supported = await db.SupportedZipCodes
            .AsNoTracking()
            .FirstOrDefaultAsync(z => z.ZipCode == cleanZip && z.IsActive, ct);

        if (supported is null)
        {
            var activeZips = await db.SupportedZipCodes
                .AsNoTracking()
                .Where(z => z.IsActive)
                .OrderBy(z => z.ZipCode)
                .Select(z => z.ZipCode)
                .ToListAsync(ct);

            var list = activeZips.Count > 0 ? string.Join(", ", activeZips) : "none configured";
            return new AddressValidationResult(
                false,
                $"ZIP code {cleanZip} is outside Wonderful Company's supported service boundary (currently serving: {list}).",
                string.Empty,
                cleanZip);
        }

        var normalizedKey = $"{cleanStreet.ToUpperInvariant()}|{cleanZip}";
        return new AddressValidationResult(true, null, normalizedKey, cleanZip);
    }
}
