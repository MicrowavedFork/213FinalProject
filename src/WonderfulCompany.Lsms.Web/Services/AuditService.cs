using Microsoft.EntityFrameworkCore;
using WonderfulCompany.Lsms.Web.Data;
using WonderfulCompany.Lsms.Web.Domain.Entities;

namespace WonderfulCompany.Lsms.Web.Services;

public record ActorContext(Guid? UserId, string Email, string Role)
{
    public static ActorContext Guest => new(null, "Guest", "Guest");
}

public sealed class AuditService(LsmsDbContext db)
{
    public async Task LogAsync(
        ActorContext actor,
        string action,
        string targetEntity,
        string? targetId,
        string outcome,
        string details,
        CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.UserId,
            ActorEmail = actor.Email,
            ActorRole = actor.Role,
            Action = action,
            TargetEntity = targetEntity,
            TargetId = targetId,
            Outcome = outcome,
            Details = details,
            TimestampUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
    }

    public async Task<List<AuditLog>> QueryLogsAsync(
        string? roleFilter = null,
        string? actionFilter = null,
        string? actorSearch = null,
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        int take = 200,
        CancellationToken ct = default)
    {
        var query = db.AuditLogs.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(roleFilter))
        {
            query = query.Where(l => l.ActorRole == roleFilter);
        }

        if (!string.IsNullOrWhiteSpace(actionFilter))
        {
            query = query.Where(l => l.Action.Contains(actionFilter));
        }

        if (!string.IsNullOrWhiteSpace(actorSearch))
        {
            query = query.Where(l => l.ActorEmail.Contains(actorSearch) || l.Details.Contains(actorSearch));
        }

        if (fromUtc.HasValue)
        {
            query = query.Where(l => l.TimestampUtc >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            query = query.Where(l => l.TimestampUtc <= toUtc.Value);
        }

        return await query
            .OrderByDescending(l => l.TimestampUtc)
            .ThenByDescending(l => l.LogId)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync(ct);
    }
}
