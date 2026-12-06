using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Kinodex.Api.Data;
using Kinodex.Api.Endpoints;
using Kinodex.Api.Services;
using Kinodex.Api.OpenApi;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
// The description (served at /openapi/v1.json in development) is what the frontend's TypeScript
// types are generated from (npm run gen:api); the transformer keeps those types strict.
builder.Services.AddOpenApi(options => options.AddSchemaTransformer<StrictSchemaTransformer>());

// Add HttpClient for TMDB service
builder.Services.AddHttpClient();
builder.Services.AddScoped<TmdbMatchingService>();

// Jellyfin (docs/design/jellyfin-compare.md): the user's server is a user-typed address, so its
// connections only go to public addresses, except in local development, or self-hosted with
// Jellyfin:AllowPrivateAddresses on (a Jellyfin on the home network; docs/self-hosting.md). Data
// Protection encrypts the saved API keys, its own keys kept in the database.
var allowPrivateJellyfin = PublicAddress.AllowsPrivate(builder.Environment, builder.Configuration);
builder.Services.AddHttpClient<JellyfinClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => PublicAddress.Handler(allowPrivate: allowPrivateJellyfin));
builder.Services.AddDataProtection()
    .SetApplicationName("Kinodex")
    .PersistKeysToDbContext<MovieDbContext>();
// ...and its keys are themselves encrypted with DATA_PROTECTION_SECRET, which isn't in the
// database (Services/DataProtectionSecret.cs). Read when first needed, not here, so the tests'
// settings apply.
builder.Services.AddSingleton(services =>
    new DataProtectionSecret(services.GetRequiredService<IConfiguration>()[DataProtectionSecret.SettingName]));
builder.Services.AddOptions<KeyManagementOptions>().Configure<DataProtectionSecret, IHostEnvironment>((options, secret, environment) =>
{
    if (secret.Key is not null)
        options.XmlEncryptor = new SecretXmlEncryptor(secret.Key);
    // Without the secret (outside local development) no new keys at all: unable to read the locked
    // ones, Data Protection would otherwise make a fresh key and save it unlocked
    else if (!environment.IsDevelopment())
        options.AutoGenerateKeys = false;
});

// Configure JSON serialization to use camelCase and handle circular references
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
});

// Database - handle both Railway URL format and standard connection string
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrEmpty(connectionString))
{
    // Try DATABASE_URL (Railway default)
    var databaseUrl = builder.Configuration["DATABASE_URL"];
    if (!string.IsNullOrEmpty(databaseUrl))
    {
        try
        {
            // Convert postgresql:// URL to Npgsql format with connection pooling
            var uri = new Uri(databaseUrl);
            connectionString = $"Host={uri.Host};Port={uri.Port};Database={uri.AbsolutePath.TrimStart('/')};Username={uri.UserInfo.Split(':')[0]};Password={uri.UserInfo.Split(':')[1]};SSL Mode=Require;Trust Server Certificate=true;Minimum Pool Size=0;Maximum Pool Size=10;Connection Idle Lifetime=60;Connection Pruning Interval=10";
            Console.WriteLine($"DB source: DATABASE_URL → Host={uri.Host};Port={uri.Port};Database={uri.AbsolutePath.TrimStart('/')}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error parsing DATABASE_URL: {ex.Message}");
            throw new InvalidOperationException("Failed to parse DATABASE_URL. Please check the format.", ex);
        }
    }
}

if (string.IsNullOrEmpty(connectionString))
{
    throw new InvalidOperationException("No database connection string found. Please set ConnectionStrings:DefaultConnection or DATABASE_URL.");
}

// Extract and log host from whichever connection string was used, without leaking credentials
try
{
    var hostMatch = System.Text.RegularExpressions.Regex.Match(connectionString, @"Host=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    var dbMatch = System.Text.RegularExpressions.Regex.Match(connectionString, @"Database=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    Console.WriteLine($"DB connection: Host={hostMatch.Groups[1].Value}, Database={dbMatch.Groups[1].Value}");
}
catch { Console.WriteLine("DB connection: SET (could not parse for logging)"); }

builder.Services.AddDbContext<MovieDbContext>(options =>
{
    options.UseNpgsql(connectionString);
    // Enable connection resiliency
    options.EnableSensitiveDataLogging(builder.Environment.IsDevelopment());
}, ServiceLifetime.Scoped);

// Add CORS - reads from environment variable or appsettings.{Environment}.json
var corsOriginsEnv = Environment.GetEnvironmentVariable("CORS_ORIGINS");
string[] corsOrigins;

if (!string.IsNullOrEmpty(corsOriginsEnv))
{
    // Split comma-separated environment variable
    corsOrigins = corsOriginsEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
else
{
    // Fallback to JSON configuration
    var corsOriginsSection = builder.Configuration.GetSection("CorsOrigins");
    corsOrigins = corsOriginsSection.Get<string[]>() 
        ?? new[] { "http://localhost:5173", "https://localhost:5173", "http://localhost:5174", "https://localhost:5174" }; // Final fallback for local dev
}

Console.WriteLine($"Environment: {builder.Environment.EnvironmentName}");
Console.WriteLine($"CORS Origins: {string.Join(", ", corsOrigins)}");

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(corsOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .WithExposedHeaders("x-ratelimit-limit", "x-ratelimit-remaining", "x-ratelimit-reset");
    });
});

// Clerk JWT Authentication
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = $"https://{builder.Configuration["Clerk:Domain"]}";
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = $"https://{builder.Configuration["Clerk:Domain"]}",
            ValidateAudience = false,
            ValidateLifetime = true
        };
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// Run migrations automatically on startup
await app.MigrateDbAsync();

// Configure the HTTP request pipeline.
// The OpenAPI description is never served in production; the tests ("Testing") check it against
// the copy the frontend's types were generated from
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
{
    app.MapOpenApi();
}

// Behind a proxy or tunnel (Railway, a Cloudflare Tunnel when self-hosted) requests arrive as
// plain HTTP; the proxy's X-Forwarded-Proto says they were HTTPS, so they aren't redirected again.
// The proxy's address isn't known ahead of time, so any is trusted.
var forwardedHeaders = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
forwardedHeaders.KnownIPNetworks.Clear();
forwardedHeaders.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeaders);

// Self-hosted (docs/self-hosting.md), the API serves the web app too, built into wwwroot by the
// Dockerfile, so both share one address. Absent otherwise (local development, Railway, the tests).
var servesWebApp = File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html"));
if (servesWebApp)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

// CORS must come before UseHttpsRedirection
app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();

// Only redirect to HTTPS in production
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Map movie endpoints
app.MapWebhookEndpoints();
app.MapMovieEndpoints();
app.MapTvShowEndpoints();
app.MapTitleEndpoints();
app.MapLibraryCsvEndpoints();
app.MapSettingsEndpoints();
app.MapMoviePresetEndpoints();
app.MapCollectionEndpoints();
app.MapShelfSectionEndpoints();
app.MapUpcEndpoints();
app.MapTmdbEndpoints();
app.MapCollectionListItemEndpoints();
app.MapJellyfinEndpoints();

// The web app's own pages (/library, /collections?collection=…) are all index.html, which then
// shows the right one; an unknown /api address stays a 404
if (servesWebApp)
{
    app.MapFallback("/api/{**path}", () => Results.NotFound());
    app.MapFallbackToFile("index.html");
}

app.Run();

// Lets the test project start the API in memory (WebApplicationFactory<Program>)
public partial class Program;
