using Carter;
using Hangfire;
using Microsoft.AspNetCore.RateLimiting;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Renewtron.Abstractions;
using Renewtron.Data;
using Renewtron.Identity;
using Renewtron.Services;
using Renewtron.Settings;
using Asic.Integrations.Payment.ThreeDS;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Writable overrides layer for runtime-mutable settings.
// Lives outside the immutable container image so the SettingsService can persist
// admin changes; reloadOnChange flushes IOptionsMonitor consumers automatically.
var overridesPath = builder.Configuration["Storage:OverridesPath"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "settings.overrides.json");
builder.Configuration.AddJsonFile(overridesPath, optional: true, reloadOnChange: true);

// Sign-in cookies are encrypted with Data Protection keys. Kept next to the overrides file
// (the /data volume in production) so a redeploy doesn't sign everyone out.
builder.Services.AddDataProtection()
    .SetApplicationName("Renewtron")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(overridesPath))!, "dataprotection-keys")));

builder.Services.AddProblemDetails();
// API times go out as UTC ("…Z"); see UtcDateTimeJsonConverter.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new Renewtron.Settings.UtcDateTimeJsonConverter()));
builder.Services.AddOpenApi();
builder.Services.AddCarter();

// Aspire injects the connection string under "RenewtronDb"; fall back to a local
// "DefaultConnection" so the Server project can still be run on its own.
var rawConnectionString = builder.Configuration.GetConnectionString("RenewtronDb")
    ?? builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("No SQL Server connection string ('RenewtronDb' or 'DefaultConnection') found.");

// SQL Server containers can take 30-60s to accept connections on first boot; the default
// 15s pre-login timeout isn't enough. Bump the pool size too — Hangfire's schedulers,
// the Hangfire server workers, and EF requests all share this pool.
var csb = new SqlConnectionStringBuilder(rawConnectionString)
{
    ConnectTimeout = 60,
    TrustServerCertificate = true,
    MaxPoolSize = 300,
    Pooling = true,
    ApplicationName = "Renewtron.Server",
};
var connectionString = csb.ConnectionString;

// Hangfire opens its own pool and uses different connection-string knobs than EF; give it
// a separate logical pool by tagging the application name.
var hangfireCsb = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "Renewtron.Hangfire" };
var hangfireConnectionString = hangfireCsb.ConnectionString;

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(
        maxRetryCount: 6,
        maxRetryDelay: TimeSpan.FromSeconds(10),
        errorNumbersToAdd: null)));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

var authentication = builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme);
authentication.AddIdentityCookies();
authentication.AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
    ApiKeyAuthenticationHandler.SchemeName, null);

// Default policy accepts either the SPA's Identity cookie or the admin X-Api-Key, so
// every existing RequireAuthorization() endpoint works for both callers. The partner key
// (Business Portal) is rejected here: it may only use the "Partner" policy's endpoints.
builder.Services.AddAuthorization(options =>
{
    options.DefaultPolicy = new AuthorizationPolicyBuilder(
            IdentityConstants.ApplicationScheme,
            ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx => !ApiKeyAuthenticationHandler.IsPartner(ctx.User))
        .Build();

    // /api/partner/*: the partner key, or the full admin key (for diagnostics).
    options.AddPolicy(ApiKeyAuthenticationHandler.PartnerPolicy, policy => policy
        .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser());
});

builder.Services.AddIdentityCore<AppUser>(options => options.SignIn.RequireConfirmedAccount = false)
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders()
    .AddApiEndpoints();

builder.Services.AddSingleton<IEmailSender<AppUser>, IdentityNoOpEmailSender>();

builder.Services.AddScoped<ApplicationDbContextInitialiser>();

builder.Services.AddSingleton<IEncryptionService, EncryptionService>();

builder.Services.AddOptions<StripeSettings>().BindConfiguration("Stripe").ValidateDataAnnotations();
builder.Services.AddOptions<SendGridSettings>().BindConfiguration("SendGrid").ValidateDataAnnotations();
builder.Services.AddOptions<AsicSettings>().BindConfiguration("Asic").ValidateDataAnnotations();
builder.Services.AddOptions<PricingSettings>().BindConfiguration("Pricing").ValidateDataAnnotations();
builder.Services.AddOptions<OntraportSettings>().BindConfiguration("Ontraport").ValidateDataAnnotations();
builder.Services.AddOptions<WinBackSettings>().BindConfiguration("WinBack");
builder.Services.AddOptions<TrackingSettings>().BindConfiguration("Tracking");
builder.Services.AddOptions<PortalSettings>().BindConfiguration("Portal");
builder.Services.AddOptions<AsicKeyInboxSettings>().BindConfiguration("AsicKeyInbox");
builder.Services.AddOptions<AsicKeyRequestSettings>().BindConfiguration("AsicKeyRequest");
builder.Services.AddOptions<TestModeSettings>().BindConfiguration("TestMode");
builder.Services.AddOptions<AirwallexSettings>().BindConfiguration("Airwallex");
builder.Services.AddOptions<AsicPortalSettings>().BindConfiguration("AsicPortal");
builder.Services.AddOptions<RegistrationSettings>().BindConfiguration("Registration");
builder.Services.AddOptions<AsicRegistrySettings>().BindConfiguration("AsicRegistry");
builder.Services.AddOptions<SmsInboxSettings>().BindConfiguration("SmsInbox");

builder.Services.AddScoped<IStripePaymentService, StripePaymentService>();
builder.Services.AddScoped<IDisputeEvidenceService, DisputeEvidenceService>();
builder.Services.AddHttpClient<IAirwallexClient, AirwallexClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<IBpayPaymentService, BpayPaymentService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<Renewtron.Services.Email.IEmailTemplates, Renewtron.Services.Email.EmailTemplates>();
builder.Services.AddScoped<IEmailSender, EmailSender>();
builder.Services.AddScoped<EmailMaintenance>();
builder.Services.AddScoped<ILeadEmailService, LeadEmailService>();
builder.Services.AddScoped<IBusinessNameFallbackService, LocalBusinessNameService>();
builder.Services.AddScoped<Renewtron.Services.AsicRegistry.IAsicDueDateService, Renewtron.Services.AsicRegistry.AsicDueDateService>();
builder.Services.AddScoped<IAsicCheckService, AsicCheckService>();
builder.Services.AddScoped<IJourneyService, JourneyService>();
builder.Services.AddScoped<IPaymentFollowUpService, PaymentFollowUpService>();
builder.Services.AddScoped<IBpayAutoPayService, BpayAutoPayService>();
builder.Services.AddScoped<IRenewalOrderService, RenewalOrderService>();
builder.Services.AddHttpClient<IBusinessNameImportService, BusinessNameImportService>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Renewtron/1.0");
});
builder.Services.AddSingleton<IAsicSearchCoordinator, AsicSearchCoordinator>();
builder.Services.AddScoped<ISearchVerificationService, SearchVerificationService>();
builder.Services.AddScoped<ILeadService, LeadService>();
builder.Services.AddScoped<RenewalCheckout>();
builder.Services.AddScoped<LeadWizard>();
builder.Services.AddScoped<AdminSettingsView>();
builder.Services.AddScoped<AsicKeyInboxTester>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<IRenewalProcessingService, RenewalProcessingService>();
builder.Services.AddScoped<IRenewalReconciliationService, RenewalReconciliationService>();
builder.Services.AddScoped<IEarlyRenewalService, EarlyRenewalService>();
builder.Services.AddScoped<Renewtron.Services.AsicPortal.IAsicPortalLinkService, Renewtron.Services.AsicPortal.AsicPortalLinkService>();
builder.Services.AddScoped<Renewtron.Services.Registration.IBusinessNameRegistrationService, Renewtron.Services.Registration.BusinessNameRegistrationService>();
builder.Services.AddHttpClient<IOntraportSalesService, OntraportSalesService>().AddOntraportApi();
builder.Services.AddHttpClient<IOntraportContactPushService, OntraportContactPushService>().AddOntraportApi();
builder.Services.AddSingleton<RefundHold>();
builder.Services.AddHttpClient<IOrderRefundService, OrderRefundService>().AddOntraportApi();
builder.Services.AddScoped<IWinBackService, WinBackService>();

// ASIC key pipeline: IMAP reader + the service that turns notification emails into
// Ontraport field writes. The HttpClient is for the PDF download behind "Click here".
builder.Services.AddScoped<IAsicNotificationMailbox, ImapAsicNotificationMailbox>();
builder.Services.AddHttpClient<IAsicKeyInboxService, AsicKeyInboxService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
    client.MaxResponseContentBufferSize = 20 * 1024 * 1024;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Renewtron/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/pdf,*/*;q=0.8");
});

// Outbound ASIC key requests: the queue a person works through on ASIC's enquiry form.
builder.Services.AddScoped<IAsicKeyRequestService, AsicKeyRequestService>();
builder.Services.AddScoped<SignLinks>();
builder.Services.AddScoped<SignatureService>();

// Clients: one record per person with all their business names (Admin → Clients).
builder.Services.AddSingleton<ClientLinkState>();
builder.Services.AddScoped<IClientLinkService, ClientLinkService>();

builder.Services.AddHangfire(configuration => configuration
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(hangfireConnectionString, new SqlServerStorageOptions
    {
        CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
        SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
        // QueuePollInterval=Zero relies on SQL Server's resource-governor polling; safe with
        // the bigger pool above. Don't set it lower than 1s on a containerised SQL.
        QueuePollInterval = TimeSpan.FromSeconds(15),
        UseRecommendedIsolationLevel = true,
        DisableGlobalLocks = true,
    }));

builder.Services.AddHangfireServer(options =>
{
    // Default = min(20, ProcessorCount * 5). On a 16-core dev box this pegs ~80 threads,
    // each holding a SqlConnection while idle-polling. 4 is plenty for the recurring jobs
    // we have (Ontraport sync, reconciliation, outbox retry).
    options.ServerName = $"{Environment.MachineName}:default";
    options.Queues = ["default"];
    options.WorkerCount = 4;
});

// ASIC renewals run on their own strictly-serial queue: the pipeline shares one company
// card and one OTP SMS conversation, so two concurrent renewals race for the same OTP.
builder.Services.AddHangfireServer(options =>
{
    options.ServerName = $"{Environment.MachineName}:asic";
    options.Queues = ["asic"];
    options.WorkerCount = 1;
});

// "Link to our ASIC account" runs: one ASIC Connect session per account, so one worker. Kept off
// the "asic" queue so it never waits behind (or holds up) renewals.
builder.Services.AddHangfireServer(options =>
{
    options.ServerName = $"{Environment.MachineName}:asic-portal";
    options.Queues = [Renewtron.Services.AsicPortal.AsicPortalLinkService.Queue];
    options.WorkerCount = 1;
});

builder.Services.AddMemoryCache();
builder.Services.AddDistributedMemoryCache();

builder.Services.AddHttpContextAccessor();

builder.Services.AddAsic(builder.Configuration, services =>
{
    // The bank's one-time code: from the Ontraport conversation, or from the texts a phone
    // forwards to /api/sms-inbox (SmsInbox:UseForOtp picks, read on each use).
    services.AddHttpClient<OntraportSmsProvider>().AddOntraportApi();
    services.AddTransient<InboxSmsProvider>();
    services.AddTransient<ISmsProvider, SmsProviderSwitch>();
});

// The wizard surface is unauthenticated by design; rate limiting is the only brake on
// abuse. Partition by client IP (nginx fronts the app, so prefer X-Forwarded-For).
builder.Services.AddRateLimiter(options =>
{
    static string ClientKey(HttpContext ctx) =>
        ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim()
        ?? ctx.Connection.RemoteIpAddress?.ToString()
        ?? "unknown";

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // Lead capture sends a "lead captured" email per call — cap it per IP so the form
    // can't be used to spam inboxes.
    options.AddPolicy("lead-capture", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // The welcome page after an Ontraport checkout asks every few seconds until the payment shows
    // (each ask is an Ontraport lookup); enough for one payer, too few to walk contact ids.
    options.AddPolicy(Renewtron.Modules.WelcomeModule.RateLimitPolicy, ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // The declaration signed after paying: a few tries for one payer (an Ontraport one may be
    // told to send it again while the payment lands), too few to walk contact ids.
    options.AddPolicy(Renewtron.Modules.SignModule.RateLimitPolicy, ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // The ASIC search screen-scrapes a slow upstream — much tighter than the global cap.
    options.AddPolicy("asic-search", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(
                "http://localhost:5173",
                "https://localhost:5173",
                "https://businessnames.applyforanabn.au")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var initialiser = scope.ServiceProvider.GetRequiredService<ApplicationDbContextInitialiser>();
    await initialiser.InitialiseAsync();
    await initialiser.SeedAsync();
}

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseMigrationsEndPoint();
}

app.UseCors();

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [new HangfireAuthorizationFilter()]
});

// Runs before the 06:00 sync so orphaned/stale renewals are repaired ahead of the
// day's processing. Re-queues are capped per run to bound the blast radius.
RecurringJob.AddOrUpdate<IRenewalReconciliationService>(
    "renewal-reconciliation",
    service => service.ReconcileAsync(false, 25),
    "30 5 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

RecurringJob.AddOrUpdate<IOntraportSalesService>(
    "ontraport-sales-sync",
    service => service.SyncSalesAsync(),
    "0 6 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

RecurringJob.AddOrUpdate<IOntraportSalesService>(
    "ontraport-process-renewals",
    service => service.ProcessEligibleRenewalsAsync(),
    "0 7 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// ASIC name searches that didn't get an answer (Ontraport sales): tried again on their own
// with a growing wait (SearchRetry), instead of failing for good on one bad morning.
RecurringJob.AddOrUpdate<IOntraportSalesService>(
    "ontraport-search-retry",
    service => service.RetryNameSearchesAsync(),
    "40 * * * *");

// Renewals paid early (before ASIC's renewal window): asks ASIC each morning about the ones
// whose check date has come, and lodges each as soon as ASIC lists the name.
RecurringJob.AddOrUpdate<IEarlyRenewalService>(
    EarlyRenewalService.RecurringJobId,
    service => service.CheckWaitingAsync(),
    "15 7 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// Real renewal due dates from ASIC's register search (the register file no longer has them),
// replacing estimates. Runs before the 04:00 ASIC check and the 07:15 paid-early check.
RecurringJob.AddOrUpdate<Renewtron.Services.AsicRegistry.IAsicDueDateService>(
    Renewtron.Services.AsicRegistry.AsicDueDateService.RecurringJobId,
    service => service.RefreshAsync(CancellationToken.None),
    "0 2 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// Bulk uploads were removed (Nov 2026): drop their jobs from Hangfire.
RecurringJob.RemoveIfExists("bulk-renewal-process");

// Reads back Airwallex BPAY payments still in flight and marks renewals paid once Airwallex
// reports PAID (and unmarks one that fails late). Idle when nothing is in flight.
RecurringJob.AddOrUpdate<IBpayPaymentService>(
    "airwallex-bpay-sync",
    service => service.SyncAsync(),
    "*/10 * * * *");

// Pays ASIC's BPAY bills through Airwallex on its own (Settings → Airwallex: on/off and a daily
// limit). Offset from the sync above so a payment's status is read back on the next tick.
RecurringJob.AddOrUpdate<IBpayAutoPayService>(
    BpayAutoPayService.RecurringJobId,
    service => service.PayDueAsync(CancellationToken.None),
    "5,20,35,50 * * * *");

// Retries renewal-outcome write-backs to Ontraport that failed at completion time.
RecurringJob.AddOrUpdate<IOntraportSalesService>(
    "ontraport-outbox-retry",
    service => service.ProcessSyncOutboxAsync(),
    "15,45 * * * *");

// Picks up ASIC "Notification request" emails and writes the ASIC key onto the Ontraport
// contact. Cheap when idle (one IMAP search), so it runs often. Hangfire swaps in a real token.
RecurringJob.AddOrUpdate<IAsicKeyInboxService>(
    Renewtron.Modules.AsicKeysModule.RecurringJobId,
    service => service.ScanAsync(CancellationToken.None),
    "*/15 * * * *");

// Closes off sent ASIC key requests whose key has arrived, and puts back any a person took
// and never finished. Offset from the inbox scan so a fresh key is matched on the next tick.
RecurringJob.AddOrUpdate<IAsicKeyRequestService>(
    Renewtron.Modules.AsicKeyRequestsModule.RecurringJobId,
    service => service.ProcessPendingAsync(CancellationToken.None),
    "7,37 * * * *");

// Puts new sales, leads, renewals and key letters on their clients and refreshes clients'
// names from the register. Does nothing until the first real run from Admin → Clients.
RecurringJob.AddOrUpdate<IClientLinkService>(
    Renewtron.Modules.ClientsModule.RecurringJobId,
    service => service.RunScheduledAsync(),
    "*/15 * * * *");

// Our copy of ASIC's public business names register (data.gov.au), used to list a customer's
// names instantly. Skips quietly when the published file hasn't changed since the last import.
RecurringJob.AddOrUpdate<IBusinessNameImportService>(
    BusinessNameImportService.RecurringJobId,
    service => service.ImportIfChangedAsync(false, CancellationToken.None),
    "0 3 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// Clears the text of emails older than 180 days (the record of each send stays).
RecurringJob.AddOrUpdate<EmailMaintenance>(
    "email-body-purge",
    job => job.PurgeOldBodiesAsync(),
    "30 3 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// New business name applications lodged to pay by BPAY: reads back Airwallex transfers and ASIC's
// myTransactions until the fee shows as paid. Logs in to ASIC Connect only when something is open,
// on the asic-portal queue so it never shares the session with another portal job.
RecurringJob.AddOrUpdate<Renewtron.Services.Registration.IBusinessNameRegistrationService>(
    "registration-asic-check",
    service => service.CheckAsicAsync(),
    "20 */2 * * *");

// Renewtron's own ASIC check of unfinished paid renewals: the register file (imported at 03:00)
// settles renewed-elsewhere and lapsed names; stuck or overdue ones are also asked about on ASIC's
// renewal page, at most weekly each.
RecurringJob.AddOrUpdate<IAsicCheckService>(
    AsicCheckService.RecurringJobId,
    service => service.CheckAllAsync(false, CancellationToken.None),
    "0 4 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time") });

// "Payment not finished": emails visitors who opened the payment page and left, once,
// a couple of hours later (Settings → Win-back for the delay; the wording is a template).
RecurringJob.AddOrUpdate<IPaymentFollowUpService>(
    PaymentFollowUpService.RecurringJobId,
    service => service.SendDueAsync(CancellationToken.None),
    "25 * * * *");

// Keeps the paid-renewal records (RenewalOrders) in step with the pipeline.
RecurringJob.AddOrUpdate<IRenewalOrderService>(
    RenewalOrderService.RecurringJobId,
    service => service.RefreshAsync(CancellationToken.None),
    "*/10 * * * *");

// First deploy: load the register now rather than waiting for 3am.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    try
    {
        if (!db.BusinessNameImports.Any(i => i.IsActive || i.CompletedAt == null))
            BackgroundJob.Enqueue<IBusinessNameImportService>(s => s.ImportIfChangedAsync(false, CancellationToken.None));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Could not check for a business names import");
    }
}

app.MapGroup("/api").MapIdentityApi<AppUser>();

app.MapCarter();

app.MapDefaultEndpoints();

app.UseFileServer();

app.Run();
