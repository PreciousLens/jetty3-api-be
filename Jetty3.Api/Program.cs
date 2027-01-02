using System.IdentityModel.Tokens.Jwt;
using System.Threading.RateLimiting;
using Jetty3.Api.Data;
using Jetty3.Api.Endpoints;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Identity.Web;
using Microsoft.OpenApi;
using MongoDB.Driver;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// Render (and most PaaS) inject PORT; bind all interfaces.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// ---------- OpenAPI / Swagger ----------
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "T7 Commissioning & Start-Up API",
        Version = "v1",
        Description = "Backend API for T7 Commissioning & Start-Up (auth, state, users, files)."
    });
    o.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Paste a JWT from /api/auth/local, /api/auth/cas, or /api/auth/dev. Swagger sends it as Authorization: Bearer {token}.",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    o.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});

// ---------- MongoDB Atlas ----------
var mongoUri = cfg.GetConnectionString("Mongo")
    ?? cfg["MONGODB_URI"]
    ?? Environment.GetEnvironmentVariable("MONGODB_URI")
    ?? throw new InvalidOperationException("ConnectionStrings:Mongo (or MONGODB_URI) is not set");
var mongoDbName = cfg["Mongo:Database"] ?? "Jetty3StartUp";
builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoUri));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(mongoDbName));
builder.Services.AddSingleton<MongoStore>();

// ---------- authentication ----------
var entraEnabled = !string.IsNullOrWhiteSpace(cfg["AzureAd:ClientId"]);
var devLogin = builder.Environment.IsDevelopment() && cfg.GetValue("Auth:EnableDevLogin", false);
var localTokens = new LocalTokenService(cfg);
builder.Services.AddSingleton(localTokens);

var auth = builder.Services.AddAuthentication("Smart");
auth.AddJwtBearer("Local", o => { o.TokenValidationParameters = localTokens.Validation(); o.MapInboundClaims = false; });
if (entraEnabled)
    auth.AddMicrosoftIdentityWebApi(cfg.GetSection("AzureAd"), jwtBearerScheme: "Entra");
auth.AddPolicyScheme("Smart", "Entra ID or local token", o =>
{
    o.ForwardDefaultSelector = ctx =>
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        if (h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var t = h["Bearer ".Length..].Trim();
            var handler = new JwtSecurityTokenHandler();
            try
            {
                if (handler.CanReadToken(t))
                {
                    var jwt = handler.ReadJwtToken(t);
                    if (jwt.Issuer == LocalTokenService.Issuer) return "Local";
                }
            }
            catch { /* malformed → Local/Entra decide */ }
        }
        return entraEnabled ? "Entra" : "Local";
    };
});
builder.Services.AddAuthorization();
builder.Services.AddScoped<AccessService>();
builder.Services.AddSingleton<IMailer, SmtpMailer>();
builder.Services.AddSingleton<NotifyQueue>();
// the technical review (AI): only with the AI service's key in the host's environment (ANTHROPIC_API_KEY); a stand-in that sends
// nothing anywhere is for local tests only. With neither, the review is off whatever a company chooses.
var techKey = cfg["ANTHROPIC_API_KEY"];
ITechReviewer? techReviewer = !string.IsNullOrWhiteSpace(techKey)
    ? new ClaudeTechReviewer(techKey.Trim(), cfg["TechReview:Model"] is { Length: > 0 } tm ? tm : "claude-opus-5-6", cfg["TechReview:Effort"] is { Length: > 0 } te ? te : "medium")
    : builder.Environment.IsDevelopment() && cfg.GetValue("TechReview:StandIn", false) ? new StandInTechReviewer() : null;
builder.Services.AddSingleton(new TechHost(techReviewer));
builder.Services.AddHostedService<FollowUpWorker>();
builder.Services.AddHostedService<ChangeNotifyWorker>();
builder.Services.AddHostedService<Jetty3.Api.Endpoints.ProcNoticeWorker>(); // procedure reminders: due soon and overdue (in-app only)
builder.Services.AddDataProtection().SetApplicationName("Jetty3.Api");

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear(); o.KnownProxies.Clear();
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = cfg.GetValue("Files:MaxMB", 25) * 1024L * 1024L);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = Math.Max(cfg.GetValue("State:MaxDocumentMB", 25), cfg.GetValue("Files:MaxMB", 25)) * 1024L * 1024L + 1_000_000);
builder.Services.AddCors(o => o.AddPolicy("dev", p => p.WithOrigins(cfg.GetSection("Cors:Origins").Get<string[]>() ?? Array.Empty<string>()).AllowAnyHeader().AllowAnyMethod()
    .SetPreflightMaxAge(TimeSpan.FromHours(2)))); // browsers keep the answer to the pre-check, so each call is one trip, not two (1 Jan, speed)
builder.Services.AddHttpClient("cas", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddProblemDetails();

var app = builder.Build();

app.UseForwardedHeaders();
var swaggerEnabled = app.Environment.IsDevelopment() || cfg.GetValue("Swagger:Enabled", false);
if (swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI(o =>
    {
        o.SwaggerEndpoint("/swagger/v1/swagger.json", "T7 Commissioning & Start-Up API v1");
        o.DocumentTitle = "T7 Commissioning & Start-Up API";
    });
}
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
// Behind Render TLS terminator — don't force redirect inside the container.
if (cfg.GetValue("Https:Redirect", false)) app.UseHttpsRedirection();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    if (ctx.Request.Path.Equals("/settings.html", StringComparison.OrdinalIgnoreCase))
    {
        h["X-Frame-Options"] = "SAMEORIGIN";
        h["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; frame-ancestors 'self'; base-uri 'self'; form-action 'self'";
    }
    else
    {
        h["X-Frame-Options"] = "DENY";
        h["Content-Security-Policy"] = cfg["Security:ContentSecurityPolicy"] ??
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; " +
            "connect-src 'self' https://login.microsoftonline.com; frame-src 'self' https://login.microsoftonline.com; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    }
    await next();
});
app.UseCors("dev");
var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
var serveSpa = Directory.Exists(webRoot);
if (serveSpa)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (MongoStore db) =>
{
    try { await db.PingAsync(); return Results.Ok("ok"); }
    catch { return Results.Problem("database unreachable"); }
}).AllowAnonymous();
app.MapGet("/", () => swaggerEnabled
    ? Results.Redirect("/swagger")
    : Results.Ok(new { app = cfg["App:Name"] ?? "T7 Commissioning & Start-Up", health = "/healthz" })).AllowAnonymous();
app.MapAuthEndpoints(devLogin);
app.MapStateEndpoints();
app.MapUserEndpoints();
app.MapFileEndpoints();
app.MapWorkspaceEndpoints();
app.MapAccessEndpoints();
app.MapCadenceEndpoints();
app.MapDryRunEndpoints();
app.MapSpadeEndpoints();
app.MapValveEndpoints();
app.MapProcedureEndpoints();
app.MapFallback("/api/{**rest}", () => Results.NotFound());
if (serveSpa)
    app.MapFallbackToFile("index.html");

await Seeder.RunAsync(app.Services);
app.Run();
