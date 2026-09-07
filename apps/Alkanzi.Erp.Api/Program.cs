using System.Data.Common;
using System.Text;
using Alkanzi.Erp.Api.Infrastructure;
using Alkanzi.Erp.Application.Abstractions;
using Alkanzi.Erp.DataAccess;
using Alkanzi.Erp.Domain.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddHttpContextAccessor();
builder.Services.AddOpenApi();

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

// The same context, Identity stores and ports the MVC app composes. The API is another
// delivery mechanism over one application, not a second copy of it.
builder.Services.AddErpDataAccess<HttpAuditUserProvider>(connectionString);
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.AddScoped<TokenService>();

var jwt = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();

// Refused at startup rather than at the first request: a missing key would otherwise surface
// as a confusing 500 during a login attempt, and a weak one would quietly weaken every token.
// 32 bytes is the minimum for HMAC-SHA256 to carry its nominal strength.
if (string.IsNullOrWhiteSpace(jwt.SigningKey) || Encoding.UTF8.GetByteCount(jwt.SigningKey) < 32)
{
    throw new InvalidOperationException(
        "Jwt:SigningKey is missing or shorter than 32 bytes. Set it with: " +
        "dotnet user-secrets set \"Jwt:SigningKey\" \"<a long random string>\" --project apps/Alkanzi.Erp.Api");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ValidateLifetime = true,

            // No grace period on expiry. The default allows five minutes of clock skew, which
            // silently extends every token's life; server clocks here are synchronised.
            ClockSkew = TimeSpan.Zero,
        };
    });

builder.Services.AddAuthorization();

// The AngularJS front end is served from the MVC app on a different port, which makes every
// call cross-origin. Named and explicit rather than AllowAnyOrigin, because credentials
// cannot be sent to a wildcard origin.
const string CorsPolicy = "ErpClients";
builder.Services.AddCors(o => o.AddPolicy(CorsPolicy, p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5210"])
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

var app = builder.Build();

// The one place an unhandled exception becomes a response. Without it the API had none at
// all: an unreachable database left AuthController's first query throwing raw Npgsql detail
// as text/plain, which the web client then failed to parse as JSON and reported as "cannot
// reach the ERP service" — pointing at the wrong tier entirely.
app.UseExceptionHandler(errors => errors.Run(async context =>
{
    var ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var log = context.RequestServices.GetRequiredService<ILogger<Program>>();

    // A connection that never opened is an availability problem, not a bad request. 503 tells
    // the caller to retry and the operator to look at the database rather than at the code.
    var databaseDown = ex is DbException || ex?.InnerException is DbException;

    if (databaseDown)
    {
        log.LogError(ex, "Request to {Path} failed: the database is unreachable.", context.Request.Path);
    }
    else
    {
        log.LogError(ex, "Unhandled exception for {Path}.", context.Request.Path);
    }

    context.Response.StatusCode = databaseDown
        ? StatusCodes.Status503ServiceUnavailable
        : StatusCodes.Status500InternalServerError;

    await context.Response.WriteAsJsonAsync(new
    {
        error = databaseDown ? "database_unavailable" : "server_error",
        message = databaseDown
            ? "The service cannot reach its database. This is not a problem with your credentials."
            : "The service failed to handle the request.",
        // Detail only where a developer is the one reading it; anywhere else this is exactly
        // the internal shape an attacker would like to see.
        detail = app.Environment.IsDevelopment() ? ex?.Message : null,
    });
}));

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors(CorsPolicy);

// Authentication before authorization: reversed, every [Authorize] would see an anonymous caller.
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// Schema and seed data belong to whichever process owns the connection, and that is this one:
// the web project is a pure API client. Development only — anywhere else the schema is applied
// deliberately, by `dotnet ef database update` or a generated script, not by a starting app.
if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var log = sp.GetRequiredService<ILogger<Program>>();
    try
    {
        var db = sp.GetRequiredService<ErpDbContext>();
        await db.Database.MigrateAsync();

        await SecuritySeeder.SeedAsync(
            db,
            sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<RoleManager<ApplicationRole>>(),
            log,
            adminEmail: builder.Configuration["Seed:AdminEmail"] ?? "obaialkanzi@gmail.com",
            adminPassword: builder.Configuration["Seed:AdminPassword"] ?? "123",
            adminFullName: builder.Configuration["Seed:AdminFullName"] ?? "Obai");

        await DevSeed.SeedAsync(db);
    }
    catch (Exception ex)
    {
        // A database that is not reachable must not stop the API from starting: the failure
        // stays in the log rather than becoming a startup crash with nowhere to read it.
        log.LogError(ex, "Database initialisation failed. Is PostgreSQL running?");
    }
}

app.Run();
