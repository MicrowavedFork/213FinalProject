using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;

namespace WonderfulCompany.Lsms.Web.Services;

public record UpsertServiceRequest(
    Guid? ServiceId,
    string Name,
    string Description,
    Season Season,
    decimal BasePrice,
    decimal ActiveDiscountPercent,
    bool IsActive);

public record CreateDiscountRequest(
    string Code,
    string Description,
    decimal PercentOff,
    Guid? TargetServiceId);

public sealed class CatalogService(LsmsDbContext db, AuditService audit)
{
    public async Task<List<ServiceCatalogItem>> GetPublicCatalogAsync(Season? seasonFilter = null, bool includeInactive = false, CancellationToken ct = default)
    {
        var query = db.ServiceCatalog.AsNoTracking().AsQueryable();
        if (!includeInactive)
        {
            query = query.Where(s => s.IsActive);
        }

        if (seasonFilter.HasValue)
        {
            query = query.Where(s => s.Season == seasonFilter.Value);
        }

        return await query
            .OrderBy(s => s.Season)
            .ThenBy(s => s.Name)
            .ToListAsync(ct);
    }

    public async Task<List<SupportedZipCode>> GetSupportedZipCodesAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        var query = db.SupportedZipCodes.AsNoTracking().AsQueryable();
        if (!includeInactive)
        {
            query = query.Where(z => z.IsActive);
        }

        return await query.OrderBy(z => z.ZipCode).ToListAsync(ct);
    }

    public async Task<List<DiscountOffer>> GetDiscountOffersAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        var query = db.DiscountOffers.AsNoTracking().AsQueryable();
        if (!includeInactive)
        {
            query = query.Where(d => d.IsActive);
        }

        return await query.OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
    }

    /// <summary>
    /// FR-06 / UC-05 / BR-31: Manager establishes or updates seasonal service fees and service-level discounts.
    /// </summary>
    public async Task<ServiceResult<ServiceCatalogItem>> UpsertServiceAsync(UpsertServiceRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager))
        {
            await audit.LogAsync(actor, "SERVICE_PRICE_UPDATE_DENIED", "ServiceCatalog", request.ServiceId?.ToString(), "Denied", "Only Managers can configure service pricing (BR-31).", ct);
            return ServiceResult<ServiceCatalogItem>.Fail("Only Managers are authorized to set service pricing and discounts (BR-31).");
        }

        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Description))
        {
            return ServiceResult<ServiceCatalogItem>.Fail("Service name and description are required.");
        }

        if (request.BasePrice < 0)
        {
            return ServiceResult<ServiceCatalogItem>.Fail("Base service price cannot be negative (FR-06).");
        }

        if (request.ActiveDiscountPercent < 0 || request.ActiveDiscountPercent > 100)
        {
            return ServiceResult<ServiceCatalogItem>.Fail("Discount percentage must be between 0% and 100% (FR-06).");
        }

        ServiceCatalogItem item;
        string action;
        if (request.ServiceId.HasValue)
        {
            var existing = await db.ServiceCatalog.FirstOrDefaultAsync(s => s.ServiceId == request.ServiceId.Value, ct);
            if (existing is null)
            {
                return ServiceResult<ServiceCatalogItem>.Fail("Service catalog item not found.");
            }

            existing.Name = request.Name.Trim();
            existing.Description = request.Description.Trim();
            existing.Season = request.Season;
            existing.BasePrice = decimal.Round(request.BasePrice, 2);
            existing.ActiveDiscountPercent = decimal.Round(request.ActiveDiscountPercent, 2);
            existing.IsActive = request.IsActive;
            existing.UpdatedAtUtc = DateTime.UtcNow;
            item = existing;
            action = "SERVICE_UPDATED";
        }
        else
        {
            item = new ServiceCatalogItem
            {
                Name = request.Name.Trim(),
                Description = request.Description.Trim(),
                Season = request.Season,
                BasePrice = decimal.Round(request.BasePrice, 2),
                ActiveDiscountPercent = decimal.Round(request.ActiveDiscountPercent, 2),
                DurationMinutes = 60,
                IsActive = request.IsActive,
                UpdatedAtUtc = DateTime.UtcNow
            };
            db.ServiceCatalog.Add(item);
            action = "SERVICE_CREATED";
        }

        await db.SaveChangesAsync(ct);

        await audit.LogAsync(
            actor,
            action,
            "ServiceCatalog",
            item.ServiceId.ToString(),
            "Success",
            $"{item.Name} ({item.Season}) set to {item.BasePrice:C} with {item.ActiveDiscountPercent}% discount (Active: {item.IsActive}).",
            ct);

        return ServiceResult<ServiceCatalogItem>.Ok(item, $"Service '{item.Name}' saved successfully.");
    }

    public async Task<ServiceResult<DiscountOffer>> CreateDiscountOfferAsync(CreateDiscountRequest request, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager))
        {
            await audit.LogAsync(actor, "DISCOUNT_CREATE_DENIED", "DiscountOffer", request.Code, "Denied", "Only Managers can create discounts (BR-21).", ct);
            return ServiceResult<DiscountOffer>.Fail("Only Managers are authorized to create discount offers (BR-21).");
        }

        var code = (request.Code ?? string.Empty).Trim().ToUpperInvariant();
        if (code.Length < 3 || code.Length > 40)
        {
            return ServiceResult<DiscountOffer>.Fail("Discount code must be between 3 and 40 characters.");
        }

        if (request.PercentOff <= 0 || request.PercentOff > 100)
        {
            return ServiceResult<DiscountOffer>.Fail("Discount percentage must be greater than 0% and at most 100% (FR-06).");
        }

        if (await db.DiscountOffers.AnyAsync(d => d.Code == code, ct))
        {
            return ServiceResult<DiscountOffer>.Fail($"Discount code '{code}' already exists.");
        }

        var offer = new DiscountOffer
        {
            Code = code,
            Description = (request.Description ?? string.Empty).Trim(),
            PercentOff = decimal.Round(request.PercentOff, 2),
            TargetServiceId = request.TargetServiceId,
            IsActive = true,
            CreatedByManagerId = actor.UserId ?? Guid.Empty
        };

        db.DiscountOffers.Add(offer);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync(actor, "DISCOUNT_CREATED", "DiscountOffer", offer.DiscountId.ToString(), "Success", $"Created discount code {offer.Code} ({offer.PercentOff}% off).", ct);
        return ServiceResult<DiscountOffer>.Ok(offer, $"Discount code '{offer.Code}' created.");
    }

    public async Task<ServiceResult> ToggleDiscountAsync(Guid discountId, bool isActive, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager))
        {
            return ServiceResult.Fail("Only Managers can update discount offers.");
        }

        var offer = await db.DiscountOffers.FirstOrDefaultAsync(d => d.DiscountId == discountId, ct);
        if (offer is null)
        {
            return ServiceResult.Fail("Discount offer not found.");
        }

        offer.IsActive = isActive;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "DISCOUNT_UPDATED", "DiscountOffer", discountId.ToString(), "Success", $"Discount {offer.Code} active status set to {isActive}.", ct);
        return ServiceResult.Ok($"Discount '{offer.Code}' {(isActive ? "enabled" : "disabled")}.");
    }

    public async Task<ServiceResult> UpsertSupportedZipAsync(string zipCode, string city, string state, bool isActive, ActorContext actor, CancellationToken ct = default)
    {
        if (actor.Role != nameof(UserRole.Manager) && actor.Role != nameof(UserRole.SystemAdmin))
        {
            return ServiceResult.Fail("Only Managers or System Admins can modify supported service ZIP codes.");
        }

        var cleanZip = (zipCode ?? string.Empty).Trim();
        var cleanCity = (city ?? string.Empty).Trim();
        var cleanState = (state ?? string.Empty).Trim().ToUpperInvariant();

        if (cleanZip.Length != 5 || !cleanZip.All(char.IsDigit))
        {
            return ServiceResult.Fail("ZIP code must be a valid 5-digit US ZIP code.");
        }

        if (cleanCity.Length < 2)
        {
            return ServiceResult.Fail("City name is required.");
        }

        if (cleanState.Length != 2 || !cleanState.All(char.IsLetter))
        {
            return ServiceResult.Fail("State must be a valid 2-letter US state abbreviation.");
        }

        var existing = await db.SupportedZipCodes.FirstOrDefaultAsync(z => z.ZipCode == cleanZip, ct);
        if (existing is null)
        {
            db.SupportedZipCodes.Add(new SupportedZipCode
            {
                ZipCode = cleanZip,
                City = cleanCity,
                State = cleanState,
                IsActive = isActive
            });
        }
        else
        {
            existing.City = cleanCity;
            existing.State = cleanState;
            existing.IsActive = isActive;
        }

        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "SUPPORTED_ZIP_UPDATED", "SupportedZipCode", cleanZip, "Success", $"ZIP {cleanZip} ({city}, {state}) set Active={isActive}.", ct);
        return ServiceResult.Ok($"Supported ZIP code {cleanZip} saved.");
    }
}
