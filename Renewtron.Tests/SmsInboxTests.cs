using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Renewtron.Data;
using Renewtron.Modules;
using Renewtron.Settings;

namespace Renewtron.Tests;

/// <summary>What the phone's Shortcut posts, in the shapes a hand-built Shortcut can send it.</summary>
public class SmsInboxTests
{
    private const string Json = "application/json";
    private const string Key = "k3y-long-enough-to-be-accepted-0123456789";

    /// <summary>The real endpoint on a loopback port, over an in-memory database.</summary>
    private static async Task<(WebApplication App, HttpClient Http, Func<ApplicationDbContext> Db)> StartAsync(string? key = Key)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var dbName = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(dbName));
        builder.Services.Configure<SmsInboxSettings>(s => s.Key = key);
        builder.Services.AddAuthorization();
        var app = builder.Build();
        new SmsInboxModule().AddRoutes(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(address) },
            () => new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options));
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, Json);

    private const string NabText =
        "NEVER SHARE THIS CODE: To complete your ISC2ASICPortalWeb transaction AUD 108.00, enter code 147892. Not you? Contact NAB immediately.";

    [Theory]
    [InlineData(NabText, "147892")]
    [InlineData("Your secret code to complete the payment is 209679", "209679")]
    [InlineData("Code: 4821", "4821")]
    [InlineData("Use 55512345 to approve AUD 1,234.00", "55512345")]
    [InlineData("Your parcel 1234567890123 arrives today", null)]
    [InlineData("You paid AUD 108.00 to ASIC on 28/11/2026", null)]
    [InlineData("Paid $250000 to ASIC", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Code_in_a_bank_text(string? text, string? expected) =>
        Assert.Equal(expected, Renewtron.Services.InboxSmsProvider.ExtractCode(text));

    private sealed class Monitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static (Renewtron.Services.InboxSmsProvider Provider, Func<ApplicationDbContext> Db) Provider(TimeSpan waitFor)
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(dbName))
            .BuildServiceProvider();
        var provider = new Renewtron.Services.InboxSmsProvider(
            services.GetRequiredService<IServiceScopeFactory>(),
            new Monitor<SmsInboxSettings>(new SmsInboxSettings { Key = Key }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Renewtron.Services.InboxSmsProvider>.Instance)
        { WaitFor = waitFor, PollEvery = TimeSpan.FromMilliseconds(20) };
        return (provider, () => new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options));
    }

    private static InboundSms Sms(string message, DateTime receivedAt, DateTime? usedAt = null) =>
        new() { Id = Guid.NewGuid(), ReceivedAt = receivedAt, Message = message, Raw = message, UsedAt = usedAt };

    [Fact]
    public async Task Payment_takes_the_code_from_a_text_that_arrives_while_it_waits_and_marks_it_used()
    {
        var (provider, db) = Provider(TimeSpan.FromSeconds(5));
        var waiting = provider.GetOtpAsync();
        await Task.Delay(100);
        await using (var arrive = db())
        {
            arrive.InboundSms.Add(Sms("Your parcel is on its way", DateTime.UtcNow));
            arrive.InboundSms.Add(Sms(NabText, DateTime.UtcNow));
            await arrive.SaveChangesAsync();
        }

        Assert.Equal("147892", await waiting);
        var rows = await db().InboundSms.ToListAsync();
        Assert.NotNull(rows.Single(m => m.Message == NabText).UsedAt);
        Assert.Null(rows.Single(m => m.Message != NabText).UsedAt);
    }

    [Fact]
    public async Task Old_and_already_used_codes_are_never_taken()
    {
        var (provider, db) = Provider(TimeSpan.FromMilliseconds(200));
        await using (var seed = db())
        {
            seed.InboundSms.Add(Sms(NabText, DateTime.UtcNow.AddMinutes(-5)));
            seed.InboundSms.Add(Sms(NabText.Replace("147892", "999999"), DateTime.UtcNow, usedAt: DateTime.UtcNow));
            await seed.SaveChangesAsync();
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(provider.GetOtpAsync);
        Assert.Contains("No text with the bank's code", error.Message);
    }

    [Fact]
    public async Task Check_says_when_the_phone_inbox_is_not_set_up()
    {
        var (provider, _) = Provider(TimeSpan.FromSeconds(1));
        Assert.Null(await provider.CheckAsync());

        var off = new Renewtron.Services.InboxSmsProvider(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new Monitor<SmsInboxSettings>(new SmsInboxSettings()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Renewtron.Services.InboxSmsProvider>.Instance);
        Assert.Contains("SmsInbox:Key", await off.CheckAsync());
    }

    [Fact]
    public async Task Post_with_the_key_stores_the_message()
    {
        var (app, http, db) = await StartAsync();
        await using var _ = app;

        var response = await http.PostAsync($"/api/sms-inbox/{Key}", Body("""{"link":"https://bank.example/a","message":"Tap https://bank.example/a"}"""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Assert.Single(await db().InboundSms.ToListAsync());
        Assert.Equal("https://bank.example/a", row.Link);
        Assert.Equal("Tap https://bank.example/a", row.Message);
        Assert.Contains("\"link\"", row.Raw);
    }

    [Fact]
    public async Task Wrong_key_or_no_key_set_is_not_found_and_stores_nothing()
    {
        var (app, http, db) = await StartAsync();
        await using var _ = app;
        var wrong = await http.PostAsync("/api/sms-inbox/not-the-key", Body("""{"link":"https://bank.example/a"}"""));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        Assert.Empty(await db().InboundSms.ToListAsync());

        var (offApp, offHttp, offDb) = await StartAsync(key: null);
        await using var __ = offApp;
        var off = await offHttp.PostAsync("/api/sms-inbox/anything", Body("""{"link":"https://bank.example/a"}"""));
        Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
        Assert.Empty(await offDb().InboundSms.ToListAsync());
    }

    [Fact]
    public async Task Empty_and_oversized_posts_are_refused()
    {
        var (app, http, db) = await StartAsync();
        await using var _ = app;

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync($"/api/sms-inbox/{Key}", Body("{}"))).StatusCode);
        var big = await http.PostAsync($"/api/sms-inbox/{Key}", Body("{\"message\":\"" + new string('x', 20_000) + "\"}"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Empty(await db().InboundSms.ToListAsync());
    }

    [Fact]
    public async Task Old_messages_are_removed_when_a_new_one_arrives()
    {
        var (app, http, db) = await StartAsync();
        await using var _ = app;
        await using (var seed = db())
        {
            seed.InboundSms.Add(new InboundSms { Id = Guid.NewGuid(), ReceivedAt = DateTime.UtcNow.AddDays(-31), Message = "old", Raw = "old" });
            seed.InboundSms.Add(new InboundSms { Id = Guid.NewGuid(), ReceivedAt = DateTime.UtcNow.AddDays(-2), Message = "recent", Raw = "recent" });
            await seed.SaveChangesAsync();
        }

        await http.PostAsync($"/api/sms-inbox/{Key}", Body("""{"message":"new"}"""));

        Assert.Equal(["new", "recent"], (await db().InboundSms.Select(m => m.Message!).ToListAsync()).Order());
    }

    [Fact]
    public void Link_and_message_as_the_shortcut_sends_them()
    {
        var (link, message) = SmsInboxModule.Parse(
            """{"link":"https://bank.example/approve?t=abc","message":"Approve your payment: https://bank.example/approve?t=abc"}""", Json);
        Assert.Equal("https://bank.example/approve?t=abc", link);
        Assert.Equal("Approve your payment: https://bank.example/approve?t=abc", message);
    }

    [Fact]
    public void Link_only()
    {
        var (link, message) = SmsInboxModule.Parse("""{"link":"https://bank.example/a"}""", Json);
        Assert.Equal("https://bank.example/a", link);
        Assert.Null(message);
    }

    [Fact]
    public void Several_links_keep_the_first()
    {
        var (link, _) = SmsInboxModule.Parse("""{"link":"https://bank.example/a\nhttps://bank.example/b"}""", Json);
        Assert.Equal("https://bank.example/a", link);

        (link, _) = SmsInboxModule.Parse("""{"link":["https://bank.example/a","https://bank.example/b"]}""", Json);
        Assert.Equal("https://bank.example/a", link);
    }

    [Fact]
    public void No_link_field_takes_the_link_from_the_text_without_its_full_stop()
    {
        var (link, message) = SmsInboxModule.Parse("""{"message":"Tap https://bank.example/a?x=1. Do not share."}""", Json);
        Assert.Equal("https://bank.example/a?x=1", link);
        Assert.Equal("Tap https://bank.example/a?x=1. Do not share.", message);
    }

    [Fact]
    public void Whole_text_put_in_the_link_box_is_kept_as_the_message()
    {
        var (link, message) = SmsInboxModule.Parse("""{"link":"Your code is 123456"}""", Json);
        Assert.Null(link);
        Assert.Equal("Your code is 123456", message);
    }

    [Fact]
    public void A_code_with_no_link_is_still_a_message()
    {
        var (link, message) = SmsInboxModule.Parse("""{"link":"","message":"Your code is 123456"}""", Json);
        Assert.Null(link);
        Assert.Equal("Your code is 123456", message);
    }

    [Fact]
    public void Form_and_bare_text_bodies()
    {
        var (link, message) = SmsInboxModule.Parse("link=https%3A%2F%2Fbank.example%2Fa&message=Tap+it", "application/x-www-form-urlencoded");
        Assert.Equal("https://bank.example/a", link);
        Assert.Equal("Tap it", message);

        (link, message) = SmsInboxModule.Parse("Tap https://bank.example/a", "text/plain");
        Assert.Equal("https://bank.example/a", link);
        Assert.Equal("Tap https://bank.example/a", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("""{"link":"","message":null}""")]
    public void Nothing_in_it(string raw)
    {
        var (link, message) = SmsInboxModule.Parse(raw, Json);
        Assert.Null(link);
        Assert.Null(message);
    }
}
