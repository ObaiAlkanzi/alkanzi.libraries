using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Alkanzi.Erp.DataAccess;

/// <summary>
/// Builds a context for the EF Core tools (<c>dotnet ef migrations add</c>, <c>database
/// update</c>) without starting a host.
/// <para>
/// The alternative — letting the tools boot one of the apps — fails on purpose: the API
/// refuses to start without <c>Jwt:SigningKey</c>, which is a runtime concern that has nothing
/// to do with generating a migration. This keeps the tooling working from the data-access
/// project alone, and keeps the naming convention identical to the one the apps register, so
/// scaffolded migrations come out in snake_case rather than PascalCase.
/// </para>
/// </summary>
public sealed class ErpDbContextFactory : IDesignTimeDbContextFactory<ErpDbContext>
{
    /// <summary>Overrides the connection used by the tools. Set it to point at another database.</summary>
    public const string ConnectionEnvironmentVariable = "ALKANZI_POSTGRES_CONNECTION";

    // Matches the template in the API's appsettings.json and the docker-compose service.
    // Design-time only: it is never the connection the running application uses.
    private const string DefaultConnection =
        "Host=localhost;Port=5432;Database=alkanzi_erp;Username=postgres;Include Error Detail=true";

    public ErpDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable) is { Length: > 0 } fromEnvironment
                ? fromEnvironment
                : DefaultConnection;

        var options = new DbContextOptionsBuilder<ErpDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options;

        return new ErpDbContext(options);
    }
}
