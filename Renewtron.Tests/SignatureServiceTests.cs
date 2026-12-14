using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Renewtron.Abstractions;
using Renewtron.Data;
using Renewtron.Services;

namespace Renewtron.Tests;

/// <summary>
/// The declaration signed straight after paying: only the payer, only once per payment, only a
/// real drawing — and staff find it from the key request.
/// </summary>
public class SignatureServiceTests
{
    private const string ContactId = "1158509";

    /// <summary>What a client signs today, with the authority to email their key to us.</summary>
    private static readonly string Authority = string.Join('\n', SignatureService.DeclarationFor("keys@idealbusiness.com.au"));

    /// <summary>Ontraport, answering only "when did this contact last pay".</summary>
    public class FakeOntraport : DispatchProxy
    {
        public DateTime? PaidAt { get; set; }
        public static IOntraportSalesService Create(DateTime? paidAt)
        {
            var proxy = Create<IOntraportSalesService, FakeOntraport>();
            ((FakeOntraport)(object)proxy).PaidAt = paidAt;
            return proxy;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(IOntraportSalesService.LastPaidAtAsync)
                ? Task.FromResult(PaidAt)
                : throw new NotSupportedException(method?.Name);
    }

    /// <summary>A real (tiny) PNG: the magic bytes, padded past the "too small to be a drawing" floor.</summary>
    private static readonly string Png = "data:image/png;base64," + Convert.ToBase64String(
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.Concat(new byte[200]).ToArray());

    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Lead AddPaidLead(ApplicationDbContext db, DateTime paidAt, params string[] names)
    {
        var lead = new Lead { Id = Guid.NewGuid(), Abn = "12345678901", FullName = "Jane Citizen", Email = "jane@example.com", MobileNumber = "0412345678", OntraportContactId = ContactId };
        db.Leads.Add(lead);
        var log = new SearchLog { Id = Guid.NewGuid(), Abn = lead.Abn, SearchedAt = paidAt };
        db.SearchLogs.Add(log);
        foreach (var name in names)
        {
            var result = new SearchResult { Id = Guid.NewGuid(), SearchLogId = log.Id, SearchLog = log, BusinessName = name };
            db.SearchResults.Add(result);
            db.RenewalRequests.Add(new RenewalRequest { Id = Guid.NewGuid(), SearchResultId = result.Id, SearchResult = result, LeadId = lead.Id, InitiatedAt = paidAt, Email = lead.Email });
        }
        db.SaveChanges();
        return lead;
    }

    [Fact]
    public async Task A_lead_that_just_paid_signs_once_with_its_names()
    {
        using var db = NewDb();
        var lead = AddPaidLead(db, DateTime.UtcNow.AddMinutes(-1), "Acme Plumbing", "Acme Gas");
        var service = new SignatureService(db, FakeOntraport.Create(null));

        Assert.Equal(SignOutcome.Signed, await service.SignAsync(new SignInput(lead.Id, null, Png, "1.2.3.4", "test")));
        Assert.Equal(SignOutcome.AlreadySigned, await service.SignAsync(new SignInput(lead.Id, null, Png, "1.2.3.4", "test")));

        var row = Assert.Single(db.SignedDeclarations);
        Assert.Equal("Checkout", row.Source);
        Assert.Equal("Jane Citizen", row.FullName);
        Assert.Equal(ContactId, row.OntraportContactId);
        Assert.Equal("Acme Plumbing\nAcme Gas", row.BusinessNames);
        Assert.Equal(string.Join('\n', SignatureService.DeclarationFor(new Renewtron.Settings.AsicKeyRequestSettings().RequestEmail)), row.Declaration);
        Assert.Equal("1.2.3.4", row.IpAddress);
    }

    [Fact]
    public async Task A_lead_that_paid_long_ago_or_never_cant_sign()
    {
        using var db = NewDb();
        var old = AddPaidLead(db, DateTime.UtcNow.AddHours(-5), "Acme Plumbing");
        var service = new SignatureService(db, FakeOntraport.Create(null));

        Assert.Equal(SignOutcome.Closed, await service.SignAsync(new SignInput(old.Id, null, Png, null, null)));
        Assert.Equal(SignOutcome.Closed, await service.SignAsync(new SignInput(Guid.NewGuid(), null, Png, null, null)));
        Assert.Empty(db.SignedDeclarations);
    }

    [Fact]
    public async Task An_Ontraport_contact_waits_for_the_payment_then_signs_once()
    {
        using var db = NewDb();
        db.OntraportSales.Add(new OntraportSale { Id = Guid.NewGuid(), OntraportContactId = ContactId, ContactName = "Sam Smith", Email = "sam@example.com", Abn = "98765432109", BusinessName = "Sam's Cafe", SyncedAt = DateTime.UtcNow });
        db.SaveChanges();

        Assert.Equal(SignOutcome.Waiting, await new SignatureService(db, FakeOntraport.Create(null)).SignAsync(new SignInput(null, ContactId, Png, null, null)));

        var paid = new SignatureService(db, FakeOntraport.Create(DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(SignOutcome.Signed, await paid.SignAsync(new SignInput(null, ContactId, Png, null, null)));
        Assert.Equal(SignOutcome.AlreadySigned, await paid.SignAsync(new SignInput(null, ContactId, Png, null, null)));

        var row = Assert.Single(db.SignedDeclarations);
        Assert.Equal("Ontraport", row.Source);
        Assert.Equal("Sam Smith", row.FullName);
        Assert.Equal("Sam's Cafe", row.BusinessNames);
    }

    [Fact]
    public async Task An_Ontraport_contact_that_paid_long_ago_cant_sign()
    {
        using var db = NewDb();
        var service = new SignatureService(db, FakeOntraport.Create(DateTime.UtcNow.AddDays(-3)));
        Assert.Equal(SignOutcome.Closed, await service.SignAsync(new SignInput(null, ContactId, Png, null, null)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("data:image/png;base64,aGVsbG8=")] // "hello": not a PNG
    public async Task Anything_but_a_drawn_PNG_is_refused(string? signature)
    {
        using var db = NewDb();
        var lead = AddPaidLead(db, DateTime.UtcNow, "Acme Plumbing");
        var service = new SignatureService(db, FakeOntraport.Create(null));
        Assert.Equal(SignOutcome.Invalid, await service.SignAsync(new SignInput(lead.Id, null, signature, null, null)));
    }

    [Fact]
    public async Task A_contact_id_that_isnt_one_is_refused()
    {
        using var db = NewDb();
        var service = new SignatureService(db, FakeOntraport.Create(DateTime.UtcNow));
        Assert.Equal(SignOutcome.Invalid, await service.SignAsync(new SignInput(null, "12ab", Png, null, null)));
        Assert.Equal(SignOutcome.Invalid, await service.SignAsync(new SignInput(null, null, Png, null, null)));
    }

    [Fact]
    public async Task Only_requests_whose_client_signed_go_to_the_key_tool()
    {
        using var db = NewDb();
        AsicKeyRequest Request(string? contact, string email) => new()
        {
            Id = Guid.NewGuid(), OntraportContactId = contact, Email = email, GivenNames = "A", FamilyName = "B",
            Abn = "12345678901", BusinessName = "X", CreatedAt = DateTime.UtcNow,
        };
        var byContact = Request(ContactId, "old@example.com");
        var byEmail = Request(null, "Jane@Example.com");
        var unsigned = Request("424242", "nobody@example.com");
        db.AsicKeyRequests.AddRange(byContact, byEmail, unsigned);
        db.SignedDeclarations.AddRange(
            new SignedDeclaration { Id = Guid.NewGuid(), Source = "Ontraport", OntraportContactId = ContactId, FullName = "S", Declaration = Authority, SignaturePng = [1] },
            new SignedDeclaration { Id = Guid.NewGuid(), Source = "Checkout", Email = "Jane@Example.com", FullName = "J", Declaration = Authority, SignaturePng = [1] });
        db.SaveChanges();

        var signed = SignatureService.WhereSigned(db.AsicKeyRequests, db).Select(r => r.Id).ToHashSet();
        Assert.Equal(new HashSet<Guid> { byContact.Id, byEmail.Id }, signed);
        Assert.Equal(unsigned.Id, Assert.Single(SignatureService.WhereSigned(db.AsicKeyRequests, db, signed: false)).Id);

        // The admin list's per-page lookup agrees, and ignores the email's case.
        byEmail.Email = "JANE@example.com";
        var ids = await SignatureService.SignedIdsAsync(db, [byContact, byEmail, unsigned]);
        Assert.Equal(new HashSet<Guid> { byContact.Id, byEmail.Id }, ids);
    }

    [Fact]
    public async Task The_client_authorises_ASIC_to_email_the_key_to_the_inbox_the_enquiry_names()
    {
        using var db = NewDb();
        var settings = new Renewtron.Settings.AsicKeyRequestSettings { RequestEmail = " keys@idealbusiness.com.au " };
        var service = new SignatureService(db, FakeOntraport.Create(null), keyRequests: new Snapshot(settings));

        Assert.Equal("As the business name holder, I authorise my ASIC key to be emailed to keys@idealbusiness.com.au.", service.Declaration[0]);
        Assert.Equal(3, service.Declaration.Count);
    }

    [Fact]
    public async Task A_declaration_signed_without_the_authority_does_not_count()
    {
        using var db = NewDb();
        var request = new AsicKeyRequest
        {
            Id = Guid.NewGuid(), OntraportContactId = ContactId, Email = "jane@example.com", GivenNames = "A", FamilyName = "B",
            Abn = "12345678901", BusinessName = "X", CreatedAt = DateTime.UtcNow,
        };
        db.AsicKeyRequests.Add(request);
        db.SignedDeclarations.Add(new SignedDeclaration
        {
            Id = Guid.NewGuid(), Source = "Ontraport", OntraportContactId = ContactId, FullName = "A B",
            Declaration = "I am the business name holder (the applicant)…", SignaturePng = [1],
        });
        db.SaveChanges();

        Assert.Empty(SignatureService.WhereSigned(db.AsicKeyRequests, db));
        Assert.Single(SignatureService.WhereSigned(db.AsicKeyRequests, db, signed: false));
        Assert.Empty(await SignatureService.SignedIdsAsync(db, [request]));
        Assert.Null(await SignatureService.FindRowForAsync(db, ContactId, request.Email));
    }

    private sealed class Snapshot(Renewtron.Settings.AsicKeyRequestSettings value) : Microsoft.Extensions.Options.IOptionsSnapshot<Renewtron.Settings.AsicKeyRequestSettings>
    {
        public Renewtron.Settings.AsicKeyRequestSettings Value => value;
        public Renewtron.Settings.AsicKeyRequestSettings Get(string? name) => value;
    }

    [Fact]
    public async Task Staff_find_the_signature_by_contact_or_email()
    {
        using var db = NewDb();
        var lead = AddPaidLead(db, DateTime.UtcNow, "Acme Plumbing");
        await new SignatureService(db, FakeOntraport.Create(null)).SignAsync(new SignInput(lead.Id, null, Png, null, null));

        Assert.NotNull(await SignatureService.FindForAsync(db, ContactId, null));
        Assert.NotNull(await SignatureService.FindForAsync(db, null, "JANE@example.com"));
        Assert.Null(await SignatureService.FindForAsync(db, "999", "someone@else.com"));
        Assert.Null(await SignatureService.FindForAsync(db, null, null));
    }
}

/// <summary>The signed declaration PDF that goes to ASIC with the key enquiry.</summary>
public class SignedDeclarationPdfTests
{
    [Fact]
    public void It_holds_the_signer_the_names_the_declaration_and_the_signature()
    {
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D49444154789C63109450FF0F0001DE0150C9A958A40000000049454E44AE426082");
        // A real drawing for the preview, when one is given.
        if (Environment.GetEnvironmentVariable("RENEWTRON_PDF_SIGNATURE") is { Length: > 0 } drawing) png = File.ReadAllBytes(drawing);
        var signed = new SignedDeclaration
        {
            Id = Guid.NewGuid(), SignedAt = new DateTime(2026, 12, 14, 8, 16, 0, DateTimeKind.Utc), Source = "Ontraport",
            FullName = "Jane Sample", Email = "jane@example.com", Abn = "12345678901",
            BusinessNames = "SAMPLE PLUMBING SERVICES\nSAMPLE GAS FITTING",
            Declaration = string.Join('\n', SignatureService.DeclarationFor("keys@idealbusiness.com.au")), SignaturePng = png, IpAddress = "203.0.113.7",
        };

        var pdf = SignedDeclarationPdf.Build(signed);
        var preview = Environment.GetEnvironmentVariable("RENEWTRON_PDF_PREVIEW");
        if (!string.IsNullOrEmpty(preview)) File.WriteAllBytes(preview, pdf);

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdf);
        var page = Assert.Single(doc.GetPages());
        var text = string.Join(" ", page.GetWords().Select(w => w.Text));
        Assert.Contains("Jane Sample", text);
        Assert.Contains("12 345 678 901", text);
        Assert.Contains("SAMPLE GAS FITTING", text);
        Assert.Contains("206B(1)", text);
        Assert.Contains("Letter of authority", text);
        Assert.Contains("emailed to keys@idealbusiness.com.au", text);
        Assert.Contains("14 December 2026", text); // 7:16 pm in Sydney
        Assert.NotEmpty(page.GetImages());
        Assert.Equal("Letter-of-authority-Jane-Sample.pdf", SignedDeclarationPdf.FileName(signed));
    }

    [Fact]
    public void A_signature_image_that_wont_read_still_gives_the_page()
    {
        var signed = new SignedDeclaration
        {
            Id = Guid.NewGuid(), SignedAt = DateTime.UtcNow, Source = "Checkout", FullName = "Jane Sample",
            Declaration = string.Join('\n', SignatureService.DeclarationFor("keys@idealbusiness.com.au")),
            SignaturePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[200]],
        };
        using var doc = UglyToad.PdfPig.PdfDocument.Open(SignedDeclarationPdf.Build(signed));
        Assert.Contains("couldn't be read", string.Join(" ", doc.GetPage(1).GetWords().Select(w => w.Text)));
    }
}

/// <summary>The signing link emailed to a client who hasn't signed.</summary>
public class SignLinkTests
{
    private static SignLinks Links(ApplicationDbContext db) => new(
        new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), db, null!, null!,
        new SnapshotOf<Renewtron.Settings.WinBackSettings>(new Renewtron.Settings.WinBackSettings()),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<SignLinks>.Instance);

    private sealed class SnapshotOf<T>(T value) : Microsoft.Extensions.Options.IOptionsSnapshot<T> where T : class
    {
        public T Value => value;
        public T Get(string? name) => value;
    }

    private static readonly string Png = "data:image/png;base64," + Convert.ToBase64String(
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.Concat(new byte[200]).ToArray());

    [Fact]
    public void A_token_names_its_request_and_cant_be_made_up()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var links = Links(db);
        var id = Guid.NewGuid();
        var token = links.Token(id);

        Assert.Equal(id, links.Read(token));
        Assert.Null(links.Read(token[..^3] + "abc"));
        Assert.Null(links.Read(id.ToString("N")));
        Assert.Null(links.Read(null));
        Assert.StartsWith("https://businessnames.applyforanabn.au/sign?t=", links.Url(id));
    }

    [Fact]
    public async Task A_client_who_paid_before_signs_once_through_their_link()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var request = new AsicKeyRequest
        {
            Id = Guid.NewGuid(), OntraportContactId = "77", GivenNames = "Jane", FamilyName = "Citizen", Email = "jane@example.com",
            Abn = "12345678901", BusinessName = "Citizen Plumbing", OtherBusinessNames = "Citizen Gas", CreatedAt = DateTime.UtcNow.AddMonths(-2),
        };
        db.AsicKeyRequests.Add(request);
        db.SaveChanges();
        var links = Links(db);
        var service = new SignatureService(db, SignatureServiceTests.FakeOntraport.Create(null), links);
        var token = links.Token(request.Id);

        var before = await service.LinkAsync(token);
        Assert.Equal("open", before.Status);
        Assert.Equal("Jane", before.FirstName);
        Assert.Equal(["Citizen Plumbing", "Citizen Gas"], before.Names);

        Assert.Equal(SignOutcome.Signed, await service.SignAsync(new SignInput(null, null, Png, null, null, token)));
        Assert.Equal(SignOutcome.AlreadySigned, await service.SignAsync(new SignInput(null, null, Png, null, null, token)));
        Assert.Equal("signed", (await service.LinkAsync(token)).Status);

        var row = Assert.Single(db.SignedDeclarations);
        Assert.Equal("Link", row.Source);
        Assert.Equal("Jane Citizen", row.FullName);
        Assert.Equal("Citizen Plumbing\nCitizen Gas", row.BusinessNames);
        Assert.Single(SignatureService.WhereSigned(db.AsicKeyRequests, db));

        Assert.Equal(SignOutcome.Closed, await service.SignAsync(new SignInput(null, null, Png, null, null, "not-a-token")));
        Assert.Equal("invalid", (await service.LinkAsync("not-a-token")).Status);
    }
}
