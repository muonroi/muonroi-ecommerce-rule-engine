using Microsoft.EntityFrameworkCore;
using Muonroi.Pdf.Extensions;
using Muonroi.RuleEngine.Core;
using Muonroi.RuleEngine.DecisionTable;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Rules;
using MuonroiRuleEngine.Api.Services;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Hosting platforms (Fly.io/Render/Railway/...) inject PORT. Bind 0.0.0.0:$PORT
// unless ASPNETCORE_URLS is explicitly configured.
string? port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddControllers();
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new() { Title = "Muonroi E-commerce Pricing Rule Engine", Version = "v1" });
});

// Persistence: EF Core + SQLite (zero-setup). Swap provider/connection string for Postgres in prod.
string connectionString = builder.Configuration.GetConnectionString("AppDb")
    ?? "Data Source=muonroi-rule-engine.db";
// SQLite by default (demo/ephemeral disk). Set ConnectionStrings__AppDb to a Postgres
// connection string ("Host=...;Database=...;Username=...;Password=...") to switch provider.
builder.Services.AddDbContext<AppDbContext>(o =>
{
    if (connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        o.UseNpgsql(connectionString);
    else
        o.UseSqlite(connectionString);
});

// Muonroi Rule Engine: orchestrator + compiled rules + source-generated rules + audit hook,
// discovered by assembly scan (Scrutor). Rules are scoped => ctor injection works.
builder.Services.AddRuleEngine<OrderContext>();
builder.Services.AddRulesFromAssemblies(typeof(Program).Assembly);
// (Adapters are picked up by the assembly scan above.)
// Source-generated rule classes carry a broken Dependencies metadata (IMLog) that makes
// RuleOrchestrator throw; replace them with adapters delegating to the generated logic.
foreach (Type generated in new[] { typeof(LOYALTY_DISCOUNTRule), typeof(SEASONAL_DISCOUNTRule), typeof(FIRST_ORDER_DISCOUNTRule) })
{
    foreach (ServiceDescriptor d in builder.Services
        .Where(d => d.ServiceType == typeof(Muonroi.RuleEngine.Abstractions.IRule<OrderContext>)
                    && d.ImplementationType == generated).ToList())
        builder.Services.Remove(d);
}
builder.Services.AddScoped<TraceCollector>();

// Muonroi Decision Table: FEEL executor + validator + detectors.
// No Postgres/SqlServer connection string => in-memory store registration;
// this app persists tables itself in SQLite and feeds the executor (see PLAN.md).
builder.Services.AddDecisionTableEngine();

// Muonroi PDF engine: HTML -> PDF pipeline, governance policy from PdfConfigs section.
builder.Services.AddPdf(builder.Configuration);

builder.Services.AddScoped<PricingService>();
builder.Services.AddScoped<PdfDocumentService>();

WebApplication app = builder.Build();

// Seed demo tenants/promotions/decision tables (idempotent).
using (IServiceScope scope = app.Services.CreateScope())
{
    AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await SeedData.SeedAsync(db);
}

app.UseCors();
app.UseSwagger();
app.UseSwaggerUI();

// Optional API-key protection for admin/mutating endpoints. Off by default for local
// demo; set ApiKey (env: ApiKey=...) when hosting publicly. Pricing/PDF stay open
// so the demo UI works; protect them too if you expose real data.
string? apiKey = builder.Configuration["ApiKey"];
if (!string.IsNullOrWhiteSpace(apiKey))
{
    app.Use(async (context, next) =>
    {
        bool isAdminMutation =
            (context.Request.Path.StartsWithSegments("/api/rule-definitions") &&
             context.Request.Method is "POST" or "DELETE") ||
            (context.Request.Path.StartsWithSegments("/api/decision-tables") &&
             context.Request.Method is "PUT");
        if (isAdminMutation &&
            !string.Equals(context.Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid X-Api-Key." });
            return;
        }
        await next();
    });
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "muonroi-rule-engine" }));
app.MapGet("/api/info", () => Results.Ok(new
{
    service = "Muonroi E-commerce Pricing Rule Engine",
    swagger = "/swagger",
    health = "/health",
    catalog = "/api/rules/catalog"
}));

await app.RunAsync();

/// <summary>Exposed for WebApplicationFactory integration tests.</summary>
public partial class Program;
