using WonderfulCompany.Lsms.Web.Domain;
using WonderfulCompany.Lsms.Web.Domain.Entities;

namespace WonderfulCompany.Lsms.Web.Services;

public static class ServiceImageHelper
{
    public static string GetImagePath(ServiceCatalogItem item)
        => GetImagePath(item.Name, item.Season);

    public static string GetImagePath(string serviceName, Season season)
    {
        var name = serviceName ?? string.Empty;

        if (name.Contains("Aeration", StringComparison.OrdinalIgnoreCase) || name.Contains("Cleanup", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-spring-aeration.jpg";

        if (name.Contains("Mulch", StringComparison.OrdinalIgnoreCase) || name.Contains("Bed", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-spring-mulch.jpg";

        if (name.Contains("Mow", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-summer-mow.jpg";

        if (name.Contains("Weed", StringComparison.OrdinalIgnoreCase) || name.Contains("Fertiliz", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-summer-fertilize.jpg";

        if (name.Contains("Leaf", StringComparison.OrdinalIgnoreCase) || name.Contains("Leaves", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-fall-leaves.jpg";

        if (name.Contains("Overseed", StringComparison.OrdinalIgnoreCase) || name.Contains("Winteriz", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-fall-overseed.jpg";

        if (name.Contains("Snow", StringComparison.OrdinalIgnoreCase) || name.Contains("De-Icing", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-winter-snow.jpg";

        if (name.Contains("Shrub", StringComparison.OrdinalIgnoreCase) || name.Contains("Tree", StringComparison.OrdinalIgnoreCase))
            return "/images/svc-winter-shrub.jpg";

        return season switch
        {
            Season.Spring => "/images/svc-spring-aeration.jpg",
            Season.Summer => "/images/svc-summer-mow.jpg",
            Season.Fall => "/images/svc-fall-leaves.jpg",
            Season.Winter => "/images/svc-winter-snow.jpg",
            _ => "/images/hero-lawn.jpg"
        };
    }
}
