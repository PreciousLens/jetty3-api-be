using System.IdentityModel.Tokens.Jwt;
using System.Threading.RateLimiting;
using Jetty3.Api.Data;
using Jetty3.Api.Endpoints;
using Jetty3.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Identity.Web;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// ---------- OpenAPI / Swagger (Development) ----------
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

// ---------- database ----------
builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlServer(cfg.GetConnectionString("Default") ?? throw new InvalidOperationException("ConnectionStrings:Default is not set"),
        sql => sql.EnableRetryOnFailure(3)));

// ---------- authentication ----------
// "Smart" looks at the bearer token: our own tokens (partners, dev) go to "Local", everything else to Entra ID ("Entra").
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
                // If the bearer value isn't a valid JWT, JwtSecurityTokenHandler.ReadJwtToken throws.
                // We must not let that surface as HTTP 500; treat it as an auth failure instead.
                if (handler.CanReadToken(t))
                {
                    var jwt = handler.ReadJwtToken(t);
                    if (jwt.Issuer == LocalTokenService.Issuer) return "Local";
                }
            }
            catch
            {
                // Ignore malformed token; let the underlying auth handler decide the final 401/403.
            }
        }
        return entraEnabled ? "Entra" : "Local";
    };
});
builder.Services.AddAuthorization();
builder.Services.AddScoped<AccessService>();
// Cadence follow-up emails, nudges and notices (sent only once Mail:Host is set)
builder.Services.AddSingleton<IMailer, SmtpMailer>();
builder.Services.AddSingleton<NotifyQueue>();
builder.Services.AddHostedService<FollowUpWorker>();
builder.Services.AddHostedService<ChangeNotifyWorker>();
// encrypts contractors' two-step secrets; on App Service the key ring is kept in the site's storage (shared by all instances)
builder.Services.AddDataProtection().SetApplicationName("Jetty3.Api");

// ---------- hardening ----------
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
    o.KnownIPNetworks.Clear(); o.KnownProxies.Clear(); // behind IIS / App Gateway / reverse proxy on the company network
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = cfg.GetValue("Files:MaxMB", 25) * 1024L * 1024L);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = Math.Max(cfg.GetValue("State:MaxDocumentMB", 25), cfg.GetValue("Files:MaxMB", 25)) * 1024L * 1024L + 1_000_000);
builder.Services.AddCors(o => o.AddPolicy("dev", p => p.WithOrigins(cfg.GetSection("Cors:Origins").Get<string[]>() ?? Array.Empty<string>()).AllowAnyHeader().AllowAnyMethod()));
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
if (cfg.GetValue("Https:Redirect", true)) app.UseHttpsRedirection();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    // Settings (settings.html) is a self-contained page the app shows in a frame on the same site, so it may be framed by
    // this site only and runs its own inline script. Everything else keeps the strict policy.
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
    app.UseStaticFiles(); // React build lives in wwwroot when present
}
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (AppDbContext db) => await db.Database.CanConnectAsync() ? Results.Ok("ok") : Results.Problem("database unreachable")).AllowAnonymous();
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
app.MapFallback("/api/{**rest}", () => Results.NotFound());
if (serveSpa)
    app.MapFallbackToFile("index.html"); // client-side routes → React

await Seeder.RunAsync(app.Services);
app.Run();
