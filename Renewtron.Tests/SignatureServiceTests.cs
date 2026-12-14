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
        Assert.Equal(string.Join('\n', SignatureService.Declaration), row.Declaration);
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
