using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renewtron.Abstractions;
using Renewtron.Data;
using Renewtron.Settings;

namespace Renewtron.Services;

/// <summary>What became of a signature sent from the page straight after paying.</summary>
public enum SignOutcome
{
    /// <summary>Kept.</summary>
    Signed,
    /// <summary>This payment is already signed for: the page moves on as if it had just been signed.</summary>
    AlreadySigned,
    /// <summary>Ontraport hasn't recorded the payment yet: send it again in a moment.</summary>
    Waiting,
    /// <summary>No payment in the last <see cref="SignatureService.Window"/> for this lead or contact.</summary>
    Closed,
    /// <summary>Not a signature (not a PNG, empty, or too big).</summary>
    Invalid,
}

/// <param name="Token">A signing link's token (<see cref="SignLinks"/>), for a client who paid before the page existed.</param>
public sealed record SignInput(Guid? LeadId, string? ContactId, string? SignaturePng, string? IpAddress, string? UserAgent, string? Token = null);

/// <summary>
/// The declaration signed straight after paying, before the Business Portal. Only the payer can
/// sign, and only once per payment: a lead whose renewals were paid in the last
/// <see cref="Window"/>, or an Ontraport contact with a paid invoice that recent. Nothing about
/// the customer is sent back to the page.
/// </summary>
public sealed class SignatureService(ApplicationDbContext db, IOntraportSalesService ontraport, SignLinks? links = null,
    IOptionsSnapshot<AsicKeyRequestSettings>? keyRequests = null)
{
    /// <summary>How long after paying the declaration can be signed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(2);

    /// <summary>Allowance for Ontraport's and our clocks not agreeing exactly.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);

    /// <summary>A drawn signature is a few KB; anything this big isn't one.</summary>
    public const int MaxPngBytes = 300 * 1024;

    /// <summary>
    /// The words that make it a letter of authority: ASIC sends the key to someone other than the
    /// holder only with the holder's signed authority naming the address. A declaration without
    /// them (signed before they were added) doesn't count as signed.
    /// </summary>
    public const string AuthorityMarker = "authorise my ASIC key to be emailed to";

    /// <summary>
    /// What the client signs, point by point: the authority for ASIC to email their key to
    /// <paramref name="keyEmail"/> (the inbox the enquiry asks for), then ASIC's own declaration
    /// (the business name lodgement wording).
    /// </summary>
    public static IReadOnlyList<string> DeclarationFor(string keyEmail) =>
    [
        $"As the business name holder, I {AuthorityMarker} {keyEmail.Trim()}.",
        "I am the business name holder (the applicant), or I am authorised to lodge this application on behalf of the applicant, and I submit this application under the terms and conditions of the ASIC Electronic Lodgement Protocol.",
        "I am not disqualified from managing corporations under section 206B(1) of the Corporations Act 2001; and within the last 5 years I have not been convicted of, or released from prison after being convicted of, any of the criminal offences referred to in section 32(1)(c) or (d) of the Business Names Registration Act 2011.",
    ];

    /// <summary>Where the enquiry asks ASIC to email the key (Settings → ASIC key requests).</summary>
    public string KeyEmail =>
        keyRequests?.Value.RequestEmail is { } e && !string.IsNullOrWhiteSpace(e) ? e.Trim() : new AsicKeyRequestSettings().RequestEmail;

    /// <summary>What the page shows and the client signs today.</summary>
    public IReadOnlyList<string> Declaration => DeclarationFor(KeyEmail);

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The PNG bytes of a "data:image/png;base64,…" URL (or bare base64); null when it isn't a PNG of a sensible size.</summary>
    public static byte[]? DecodePng(string? dataUrl)
    {
        var text = (dataUrl ?? "").Trim();
        const string prefix = "data:image/png;base64,";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) text = text[prefix.Length..];
        if (text.Length == 0 || text.Length > MaxPngBytes * 4 / 3 + 4) return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
        return bytes.Length is > 100 and <= MaxPngBytes && bytes.AsSpan().StartsWith(PngMagic) ? bytes : null;
    }

    public async Task<SignOutcome> SignAsync(SignInput input, CancellationToken ct = default)
    {
        var png = DecodePng(input.SignaturePng);
        if (png is null) return SignOutcome.Invalid;
        var contactId = (input.ContactId ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(input.Token))
            return links?.Read(input.Token) is { } requestId ? await SignForRequestAsync(requestId, png, input, ct) : SignOutcome.Closed;
        if (input.LeadId is { } leadId) return await SignForLeadAsync(leadId, png, input, ct);
        if (contactId.Length is > 0 and <= 12 && contactId.All(char.IsAsciiDigit)) return await SignForContactAsync(contactId, png, input, ct);
        return SignOutcome.Invalid;
    }

    private async Task<SignOutcome> SignForLeadAsync(Guid leadId, byte[] png, SignInput input, CancellationToken ct)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(l => l.Id == leadId, ct);
        if (lead is null) return SignOutcome.Closed;

        var since = DateTime.UtcNow - Window;
        var renewals = await db.RenewalRequests.AsNoTracking()
            .Where(r => r.LeadId == leadId && r.InitiatedAt >= since)
            .Select(r => new { r.InitiatedAt, r.SearchResult.BusinessName })
            .ToListAsync(ct);
        if (renewals.Count == 0) return SignOutcome.Closed;

        var paidAt = renewals.Min(r => r.InitiatedAt) - ClockSlack;
        if (await db.SignedDeclarations.AnyAsync(s => s.LeadId == leadId && s.SignedAt >= paidAt, ct))
            return SignOutcome.AlreadySigned;

        await SaveAsync(new SignedDeclaration
        {
            Source = "Checkout",
            LeadId = lead.Id,
            OntraportContactId = lead.OntraportContactId,
            FullName = lead.FullName,
            Email = lead.Email,
            Abn = lead.Abn,
            BusinessNames = JoinNames(renewals.Select(r => r.BusinessName)),
        }, png, input, ct);
        return SignOutcome.Signed;
    }

    private async Task<SignOutcome> SignForContactAsync(string contactId, byte[] png, SignInput input, CancellationToken ct)
    {
        // A contact id is easy to guess, so it has to have just paid (as on the welcome page).
        var paidAt = await ontraport.LastPaidAtAsync(contactId);
        if (paidAt is null) return SignOutcome.Waiting;
        if (DateTime.UtcNow - paidAt.Value > Window + ClockSlack) return SignOutcome.Closed;

        var from = paidAt.Value - ClockSlack;
        if (await db.SignedDeclarations.AnyAsync(s => s.OntraportContactId == contactId && s.SignedAt >= from, ct))
            return SignOutcome.AlreadySigned;

        // The welcome page brings the sale in while the customer signs, so it's usually here;
        // when it isn't, the contact id still ties the signature to the key request later.
        var sales = await db.OntraportSales.AsNoTracking()
            .Where(s => s.OntraportContactId == contactId)
            .OrderByDescending(s => s.SyncedAt)
            .Select(s => new { s.ContactName, s.Email, s.Abn, s.BusinessName, s.SyncedAt })
            .ToListAsync(ct);
        var latest = sales.FirstOrDefault();
        var recent = sales.Where(s => s.SyncedAt >= from).Select(s => s.BusinessName).ToList();

        await SaveAsync(new SignedDeclaration
        {
            Source = "Ontraport",
            OntraportContactId = contactId,
            FullName = latest?.ContactName ?? "",
            Email = latest?.Email,
            Abn = latest?.Abn,
            BusinessNames = JoinNames(recent.Count > 0 ? recent : latest is null ? [] : [latest.BusinessName]),
        }, png, input, ct);
        return SignOutcome.Signed;
    }

    /// <summary>From a signing link: the client of that key request, whenever they paid.</summary>
    private async Task<SignOutcome> SignForRequestAsync(Guid requestId, byte[] png, SignInput input, CancellationToken ct)
    {
        var request = await db.AsicKeyRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null) return SignOutcome.Closed;
        if (await FindRowForAsync(db, request.OntraportContactId, request.Email, ct) is not null) return SignOutcome.AlreadySigned;

        await SaveAsync(new SignedDeclaration
        {
            Source = "Link",
            OntraportContactId = request.OntraportContactId,
            FullName = (request.GivenNames + " " + request.FamilyName).Trim(),
            Email = request.Email,
            Abn = request.Abn,
            BusinessNames = JoinNames(request.AllBusinessNames()),
        }, png, input, ct);
        return SignOutcome.Signed;
    }

    /// <summary>What the signing page shows for a link: whose names, and whether it's still to sign.</summary>
    public async Task<(string Status, string FirstName, IReadOnlyList<string> Names)> LinkAsync(string? token, CancellationToken ct = default)
    {
        if (links?.Read(token) is not { } requestId) return ("invalid", "", []);
        var request = await db.AsicKeyRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null) return ("invalid", "", []);
        var signed = await FindRowForAsync(db, request.OntraportContactId, request.Email, ct) is not null;
        return (signed ? "signed" : "open", request.GivenNames.Trim(), request.AllBusinessNames());
    }

    private async Task SaveAsync(SignedDeclaration row, byte[] png, SignInput input, CancellationToken ct)
    {
        row.Id = Guid.NewGuid();
        row.SignedAt = DateTime.UtcNow;
        row.Declaration = string.Join('\n', Declaration);
        row.SignaturePng = png;
        row.FullName = Trim(row.FullName, 200) ?? "";
        row.Email = Trim(row.Email, 200);
        row.Abn = Trim(row.Abn, 20);
        row.IpAddress = Trim(input.IpAddress, 50);
        row.UserAgent = Trim(input.UserAgent, 500);
        db.SignedDeclarations.Add(row);
        await db.SaveChangesAsync(ct);
    }

    private static string? JoinNames(IEnumerable<string?> names)
    {
        var list = names.Select(n => (n ?? "").Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return list.Count == 0 ? null : Trim(string.Join('\n', list), 4000);
    }

    private static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length <= max ? s.Trim() : s.Trim()[..max];

    // ---- for the admin ----------------------------------------------------------------

    /// <summary>
    /// Key requests whose client has (or hasn't) signed the declaration, matched as
    /// <see cref="FindRowForAsync"/> does: by Ontraport contact, else by email. ASIC refuses an
    /// enquiry that comes without it, so only signed ones are sent.
    /// </summary>
    public static IQueryable<AsicKeyRequest> WhereSigned(IQueryable<AsicKeyRequest> requests, ApplicationDbContext db, bool signed = true) =>
        requests.Where(r => db.SignedDeclarations.Any(s =>
            ((r.OntraportContactId != null && s.OntraportContactId == r.OntraportContactId)
             || (s.Email != null && s.Email == r.Email))
            && s.Declaration.Contains(AuthorityMarker)) == signed);

    /// <summary>Of these requests, the ids whose client has signed (one query for a page of rows).</summary>
    public static async Task<HashSet<Guid>> SignedIdsAsync(ApplicationDbContext db, IReadOnlyCollection<AsicKeyRequest> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0) return [];
        var contacts = requests.Select(r => r.OntraportContactId).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList();
        var emails = requests.Select(r => r.Email.Trim().ToLower()).Where(e => e.Length > 0).Distinct().ToList();
        var found = await db.SignedDeclarations.AsNoTracking()
            .Where(s => (s.OntraportContactId != null && contacts.Contains(s.OntraportContactId)) || (s.Email != null && emails.Contains(s.Email.ToLower())))
            .Where(s => s.Declaration.Contains(AuthorityMarker))
            .Select(s => new { s.OntraportContactId, s.Email })
            .ToListAsync(ct);
        var signedContacts = found.Where(f => f.OntraportContactId != null).Select(f => f.OntraportContactId!).ToHashSet();
        var signedEmails = found.Where(f => f.Email != null).Select(f => f.Email!.Trim().ToLower()).ToHashSet();
        return requests
            .Where(r => (r.OntraportContactId != null && signedContacts.Contains(r.OntraportContactId)) || signedEmails.Contains(r.Email.Trim().ToLower()))
            .Select(r => r.Id)
            .ToHashSet();
    }


    /// <summary>
    /// The newest declaration signed by this client: by Ontraport contact, else by email.
    /// Null when they haven't signed one (or only one without the authority).
    /// </summary>
    public static async Task<object?> FindForAsync(ApplicationDbContext db, string? contactId, string? email, CancellationToken ct = default) =>
        await FindRowForAsync(db, contactId, email, ct) is { } row ? ToDto(row) : null;

    /// <inheritdoc cref="FindForAsync"/>
    public static async Task<SignedDeclaration?> FindRowForAsync(ApplicationDbContext db, string? contactId, string? email, CancellationToken ct = default)
    {
        contactId = string.IsNullOrWhiteSpace(contactId) ? null : contactId.Trim();
        var emailLower = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLower();
        if (contactId is null && emailLower is null) return null;

        return await db.SignedDeclarations.AsNoTracking()
            .Where(s => (contactId != null && s.OntraportContactId == contactId) || (emailLower != null && s.Email != null && s.Email.ToLower() == emailLower))
            .Where(s => s.Declaration.Contains(AuthorityMarker))
            .OrderByDescending(s => s.SignedAt)
            .FirstOrDefaultAsync(ct);
    }

    public static object ToDto(SignedDeclaration s) => new
    {
        id = s.Id,
        signedAt = s.SignedAt,
        source = s.Source,
        fullName = s.FullName,
        email = s.Email,
        abn = s.Abn,
        businessNames = (s.BusinessNames ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        declaration = s.Declaration.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        signatureDataUrl = "data:image/png;base64," + Convert.ToBase64String(s.SignaturePng),
        ipAddress = s.IpAddress,
    };
}
