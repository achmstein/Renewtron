using Microsoft.EntityFrameworkCore;
using Renewtron.Data;

namespace Renewtron.Services;

/// <summary>
/// Portal sign-in links handed out, and the portal's reports of how each went. Recording a link
/// never gets in a customer's way: if the row can't be written, the link still works.
/// </summary>
public static class PortalSignInLinkService
{
    /// <summary>One try the portal saw. <paramref name="FromCheckout"/>: the link carried
    /// from=checkout (handed to the browser, not emailed).</summary>
    public sealed record Attempt(string? Jti, string? Outcome, DateTime At, bool FromCheckout);

    public static async Task RecordIssuedAsync(ApplicationDbContext db, string jti, string kind,
        Guid? leadId = null, string? contactId = null)
    {
        try
        {
            db.PortalSignInLinks.Add(new PortalSignInLink
            {
                Jti = jti,
                Kind = kind,
                LeadId = leadId,
                OntraportContactId = contactId,
                IssuedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Only bookkeeping: the customer still gets the link.
            foreach (var entry in db.ChangeTracker.Entries<PortalSignInLink>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Applies the portal's reports, oldest first. A report for a link we never recorded (one in
    /// an email) starts its row. Returns how many were taken; malformed ones are skipped.
    /// </summary>
    public static async Task<int> RecordAttemptsAsync(ApplicationDbContext db, IReadOnlyCollection<Attempt> attempts)
    {
        var valid = attempts
            .Where(a => !string.IsNullOrWhiteSpace(a.Jti) && a.Jti!.Length <= 64
                && a.Outcome is not null && PortalSignInOutcomes.All.Contains(a.Outcome))
            .OrderBy(a => a.At)
            .ToList();
        if (valid.Count == 0) return 0;

        var jtis = valid.Select(a => a.Jti!.Trim()).Distinct().ToList();
        var rows = await db.PortalSignInLinks.Where(l => jtis.Contains(l.Jti)).ToDictionaryAsync(l => l.Jti);

        foreach (var a in valid)
        {
            var jti = a.Jti!.Trim();
            var at = DateTime.SpecifyKind(a.At, DateTimeKind.Utc);
            if (!rows.TryGetValue(jti, out var row))
            {
                row = new PortalSignInLink
                {
                    Jti = jti,
                    Kind = a.FromCheckout ? PortalSignInLinkKinds.Checkout : PortalSignInLinkKinds.Email,
                };
                db.PortalSignInLinks.Add(row);
                rows[jti] = row;
            }

            row.Attempts++;
            row.FirstTriedAt ??= at;
            if (row.LastTriedAt is null || at >= row.LastTriedAt)
            {
                row.LastTriedAt = at;
                // Once in, a later "used" (the same link clicked again) doesn't undo it.
                if (row.SignedInAt is null || a.Outcome == PortalSignInOutcomes.SignedIn)
                    row.LastOutcome = a.Outcome;
            }
            if (a.Outcome == PortalSignInOutcomes.SignedIn && (row.SignedInAt is null || at < row.SignedInAt))
                row.SignedInAt = at;
        }

        await db.SaveChangesAsync();
        return valid.Count;
    }
}
