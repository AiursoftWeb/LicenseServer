using System.Diagnostics.CodeAnalysis;
using Aiursoft.LicenseServer.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Sqlite;

[ExcludeFromCodeCoverage]

public class SqliteContext(DbContextOptions<SqliteContext> options) : TemplateDbContext(options)
{
    public override Task<bool> CanConnectAsync()
    {
        return Task.FromResult(true);
    }
}
