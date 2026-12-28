using Amazon.Lambda.AspNetCoreServer.Hosting;
using Amazon.Lambda.RuntimeSupport;
using BudgetTracker.Domain.Accessors;
using BudgetTracker.Domain.Common;
using BudgetTracker.Domain.Data;
using BudgetTracker.Domain.Engines;
using BudgetTracker.Domain.Interfaces.Accessors;
using BudgetTracker.Domain.Interfaces.Managers;
using BudgetTracker.Domain.Interfaces.Utilities;
using BudgetTracker.Domain.Plaid;
using BudgetTracker.Domain.Webull;
using BudgetTracker.Server.Endpoints;
using BudgetTracker.Server.Managers;
using BudgetTracker.Server.Services;
using BudgetTracker.Server.Utilities;
using BudgetTracker.Server.Utilities.DataProtection;
using BudgetTracker.Server.Utilities.Observability;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// Lambda sets AWS_LAMBDA_FUNCTION_NAME; locally it is absent and the app runs as a normal Kestrel host.
var isLambda = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"));

// The gitignored home of local secrets. Never read on Lambda, where secrets come from SSM, so a copy that slipped
// into a package can't fill in a setting such as Webull:OwnerUserId.
if (!isLambda)
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

if (isLambda)
{
    // Secrets live in SSM Parameter Store (SecureString) under /budgettracker/<Section>/<Key>, e.g.
    // /budgettracker/Plaid/Secret -> Plaid:Secret. CloudFormation cannot inject SecureStrings into
    // Lambda environment variables, so they are read (and decrypted) once per cold start instead.
    builder.Configuration.AddSystemsManager(builder.Configuration["SsmParameterPath"] ?? "/budgettracker");
}

// JSON console logs with request scopes, ProblemDetails, /health, security logging (project-docs/observability.md).
builder.AddBudgetTrackerObservability();

// No-op outside Lambda. Function URLs use the HTTP API v2 payload format.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);

// Add services to the container.
// SSL Mode=Require is upgraded to VerifyFull, so the Neon connection checks the server certificate (DatabaseTls).
builder.Services.AddDbContext<BudgetTrackerDbContext>((services, options) =>
    options.UseNpgsql(DatabaseTls.VerifyServerCertificate(builder.Configuration.GetConnectionString("BudgetTrackerConnection")))
        // Warns on slow commands without logging SQL text or parameters (project-docs/observability.md).
        .AddInterceptors(services.GetRequiredService<SlowQueryInterceptor>()));

// Data Protection — PlaidItemAccessor and WebullConnectionAccessor encrypt access tokens at rest with it. Every Lambda
// instance (and every cold start) shares one key ring: in SSM on Lambda, with the database as a read fallback while the
// keys move there (deploy/README.md, "Data Protection keys"); in the database locally.
builder.Services.AddDataProtection()
    .PersistKeyRing(builder.Configuration)
    .SetApplicationName(DataProtectionKeyRing.ApplicationName);

// In-memory cache — PlaidAccessor caches webhook verification keys (JWK) to avoid a per-webhook
// round-trip to Plaid (closes the webhook-verification timing oracle).
builder.Services.AddMemoryCache();

// Plaid configuration + typed HttpClient (BaseAddress comes from Plaid:BaseUrl).
builder.Services.Configure<PlaidOptions>(builder.Configuration.GetSection(PlaidOptions.SectionName));
builder.Services.AddHttpClient<IPlaidAccessor, PlaidAccessor>((sp, client) =>
{
    var plaidOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PlaidOptions>>().Value;
    client.BaseAddress = new Uri(plaidOptions.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});

// Webull configuration + typed HttpClient. WebullAccessor builds URLs from Webull:BaseUrl itself, since that host is signed.
builder.Services.Configure<WebullOptions>(builder.Configuration.GetSection(WebullOptions.SectionName));
builder.Services.AddHttpClient<IWebullAccessor, WebullAccessor>(client => client.Timeout = TimeSpan.FromSeconds(10));
// Order history gets its own typed client, so the trades manager can never reach token creation (an SMS).
builder.Services.AddHttpClient<IWebullOrderHistoryAccessor, WebullAccessor>(client => client.Timeout = TimeSpan.FromSeconds(10));

// The user cap (deploy/README.md, "Sign-up").
builder.Services.Configure<SignUpOptions>(builder.Configuration.GetSection(SignUpOptions.SectionName));

// HTTP context accessor for Cognito claims extraction
builder.Services.AddHttpContextAccessor();

// Current user provider backed by Cognito
builder.Services.AddScoped<ICurrentUserProvider, CognitoCurrentUserProvider>();

// Accessors (data access). PlaidAccessor and WebullAccessor are excluded because they're registered above as typed HttpClients.
builder.Services.Scan(scan => scan
    .FromAssemblies(typeof(TransactionAccessor).Assembly)
        .AddClasses(classes => classes.Where(c =>
            c.Name.EndsWith("Accessor") && c != typeof(PlaidAccessor) && c != typeof(WebullAccessor)))
        .AsImplementedInterfaces()
        .WithScopedLifetime());

// Engines (business logic)
builder.Services.Scan(scan => scan
    .FromAssemblies(typeof(BudgetAnalysisEngine).Assembly)
        .AddClasses(classes => classes.Where(c => c.Name.EndsWith("Engine")))
        .AsImplementedInterfaces()
        .WithScopedLifetime());

// Managers (orchestration)
builder.Services.Scan(scan => scan
    .FromAssemblies(typeof(TransactionManager).Assembly)
        .AddClasses(classes => classes.Where(c => c.Name.EndsWith("Manager")))
        .AsImplementedInterfaces()
        .WithScopedLifetime());

// Background sweep — periodic backup re-sync of all active Plaid items (BUD-6). Lambda freezes the process
// between requests, so a timer-driven hosted service cannot run there; the client triggers
// POST /api/plaid/sync?staleAfterHours= instead. The Webull close snapshot runs from an EventBridge schedule there.
if (!isLambda)
{
    builder.Services.AddHostedService<PlaidSyncSweepService>();
    builder.Services.AddHostedService<WebullCloseSnapshotService>();
}

// Serialize enums as names rather than ordinals so API consumers get e.g. "Ahead", not 0.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddOutputCache();

// JWT Bearer authentication for Cognito
var cognitoConfig = builder.Configuration.GetSection("Cognito");
var authority = cognitoConfig["Authority"];
var audience = cognitoConfig["ClientId"];

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.Audience = audience;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = authority,
            ValidAudience = audience
        };
    });

// Admin-only endpoints (the feedback inbox): members of the Cognito user pool group "admin".
builder.Services.AddAuthorization(options =>
    options.AddPolicy(FeedbackEndpoints.AdminPolicy, policy => policy
        .RequireAuthenticatedUser()
        .RequireClaim(FeedbackEndpoints.GroupsClaim, FeedbackEndpoints.AdminGroup)));

var app = builder.Build();

// Scheduled Lambda invocation (EventBridge Scheduler): run the Webull market-close snapshot instead of serving HTTP.
if (isLambda && Environment.GetEnvironmentVariable("BUDGETTRACKER_ENTRY") == WebullCloseSnapshotService.LambdaEntry)
{
    await LambdaBootstrapBuilder.Create(async () =>
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWebullManager>().RunCloseSnapshotsAsync();
    }).Build().RunAsync();
    return;
}

// First in the pipeline: correlation ID + log scope, exception handler, denied-request logging, and /health.
app.UseBudgetTrackerObservability();

// Cloudflare's _headers covers what Cloudflare serves. These cover what the Lambda serves: /api, /health and the
// Function URL itself, which carries its own copy of the SPA.
app.Use((context, next) =>
{
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    return next(context);
});

// Only the Cloudflare Worker may call the Function URL. After observability, so a 403 is still logged and correlated.
app.UseCloudflareOriginGuard();

app.UseDefaultFiles();
app.MapStaticAssets();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Function URLs are HTTPS-only and terminate TLS before the function, so redirection there is meaningless.
if (!isLambda)
{
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseBudgetTrackerRequestUser();
app.UseAuthorization();
// After authorization, so a cached answer is never served past it. Only anonymous 200 GETs are cached by default.
app.UseOutputCache();

// AddOpenApi documents every endpoint on its own since .NET 10; WithOpenApi() is deprecated (ASPDEPR002).
var apiGroup = app.MapGroup("/api")
    .RequireAuthorization();

var transactionGroup = apiGroup.MapGroup("/transactions")
    .WithTags("Transactions");
transactionGroup.MapTransactionEndpoints();

var categoryGroup = apiGroup.MapGroup("/categories")
    .WithTags("Categories");
categoryGroup.MapCategoryEndpoints();

var categoryRuleGroup = apiGroup.MapGroup("/category-rules")
    .WithTags("Category Rules");
categoryRuleGroup.MapCategoryRuleEndpoints();

var budgetPlanGroup = apiGroup.MapGroup("/budget-plans")
    .WithTags("Budget Plans");
budgetPlanGroup.MapBudgetPlanEndpoints();

var userGroup = apiGroup.MapGroup("/users")
    .WithTags("Users");
userGroup.MapUserEndpoints();

var plaidGroup = apiGroup.MapGroup("/plaid")
    .WithTags("Plaid");
plaidGroup.MapPlaidEndpoints();

var budgetAnalysisGroup = apiGroup.MapGroup("/budget-analysis")
    .WithTags("Budget Analysis");
budgetAnalysisGroup.MapBudgetAnalysisEndpoints();

var moneyMapGroup = apiGroup.MapGroup("/money-map")
    .WithTags("Money Map");
moneyMapGroup.MapMoneyMapEndpoints();

var cashFlowGroup = apiGroup.MapGroup("/cash-flow")
    .WithTags("Cash Flow");
cashFlowGroup.MapCashFlowEndpoints();

var webullGroup = apiGroup.MapGroup("/webull")
    .WithTags("Webull");
webullGroup.MapWebullEndpoints();

apiGroup.MapGroup("/feedback")
    .WithTags("Feedback")
    .MapFeedbackEndpoints();

apiGroup.MapGroup("/data-version")
    .WithTags("Data Version")
    .MapDataVersionEndpoints();

// An unknown /api or /health path is a miss, not a page: 404, never the SPA.
app.MapFallback("/api/{**path}", () => Results.NotFound());
app.MapFallback("/health/{**path}", () => Results.NotFound());
app.MapFallbackToFile("/index.html");

app.Run();

/// <summary>Exposes the entry point to WebApplicationFactory in the wiring tests.</summary>
public partial class Program;
