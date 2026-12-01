using System.Diagnostics.CodeAnalysis;
using Aiursoft.LicenseServer.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.MySql;

[ExcludeFromCodeCoverage]

public class MySqlContext(DbContextOptions<MySqlContext> options) : TemplateDbContext(options);
