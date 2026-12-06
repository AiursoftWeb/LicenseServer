using System.Data.Common;
using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.MySql;
using Aiursoft.LicenseServer.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

/// <summary>
/// This test class ensures that the Entity Framework migrations are up-to-date for all supported database providers
/// and enforces online-DDL safety rules for the 2.1M-row LicenseCodes table.
/// </summary>
[TestClass]
public class MigrationTests
{
    private sealed class CommandTimeoutCaptureInterceptor : DbCommandInterceptor
    {
        public List<int> ObservedTimeouts { get; } = [];

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            ObservedTimeouts.Add(command.CommandTimeout);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ObservedTimeouts.Add(command.CommandTimeout);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [TestMethod]
    public void TestSqliteMigrations()
    {
        var options = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var context = new SqliteContext(options);
        var hasPendingChanges = context.Database.HasPendingModelChanges();
        Assert.IsFalse(hasPendingChanges, "There are pending model changes for Sqlite. Please run 'dotnet ef migrations add' for Sqlite.");
    }

    [TestMethod]
    public void TestMySqlMigrations()
    {
        var options = new DbContextOptionsBuilder<MySqlContext>()
            .UseMySql("Server=localhost;Database=test;Uid=root;Pwd=password;", new MySqlServerVersion(new Version(8, 0, 31)))
            .Options;
        using var context = new MySqlContext(options);
        var hasPendingChanges = context.Database.HasPendingModelChanges();
        Assert.IsFalse(hasPendingChanges, "There are pending model changes for MySql. Please run 'dotnet ef migrations add' for MySql.");
    }

    [TestMethod]
    public void TestMySqlMigrationsGuardLicenseCodesForeignKeysForInplaceDdl()
    {
        var options = new DbContextOptionsBuilder<MySqlContext>()
            .UseMySql("Server=localhost;Database=test;Uid=root;Pwd=password;", new MySqlServerVersion(new Version(9, 7, 0)))
            .Options;
        using var context = new MySqlContext(options);
        var migrator = context.GetService<IMigrator>();
        var script = migrator.GenerateScript(fromMigration: "20261201163751_AddLicensePoolAndActivations");

        var fkMatches = Regex.Matches(
            script,
            @"ALTER TABLE `LicenseCodes`\s+ADD CONSTRAINT `[^`]+`\s+FOREIGN KEY",
            RegexOptions.IgnoreCase);

        Assert.IsGreaterThan(0, fkMatches.Count, "Expected at least one post-pool LicenseCodes foreign key migration to validate.");

        foreach (Match match in fkMatches)
        {
            var before = script[..match.Index];
            var after = script[match.Index..];

            var lastDisable = before.LastIndexOf("SET SESSION foreign_key_checks = 0;", StringComparison.OrdinalIgnoreCase);
            var lastEnableBefore = before.LastIndexOf("SET SESSION foreign_key_checks = 1;", StringComparison.OrdinalIgnoreCase);
            Assert.IsTrue(
                lastDisable >= 0 && lastDisable > lastEnableBefore,
                "LicenseCodes holds ~2.1M rows in production. Adding a MySQL foreign key to LicenseCodes must disable " +
                "SET SESSION foreign_key_checks = 0; immediately beforehand so InnoDB uses ALGORITHM=INPLACE instead of a blocking COPY rebuild.");

            var firstEnableAfter = after.IndexOf("SET SESSION foreign_key_checks = 1;", StringComparison.OrdinalIgnoreCase);
            Assert.IsGreaterThanOrEqualTo(
                0,
                firstEnableAfter,
                "Every SET SESSION foreign_key_checks = 0; guard around a LicenseCodes foreign key must be paired with SET SESSION foreign_key_checks = 1; afterwards.");
        }
    }

    [TestMethod]
    public async Task TestMigrateAsyncRaisesCommandTimeoutDuringMigrationAndRestoresAfter()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var interceptor = new CommandTimeoutCaptureInterceptor();
        var options = new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite(connection, o => o.CommandTimeout(30))
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new SqliteContext(options);

        Assert.AreEqual(30, context.Database.GetCommandTimeout());

        await context.MigrateAsync(CancellationToken.None);

        Assert.AreEqual(30, context.Database.GetCommandTimeout());
        Assert.IsTrue(
            interceptor.ObservedTimeouts.Contains(TemplateDbContext.MigrationCommandTimeoutSeconds),
            $"Expected migration commands to execute with timeout {TemplateDbContext.MigrationCommandTimeoutSeconds}s, observed: {string.Join(", ", interceptor.ObservedTimeouts.Distinct())}");
    }
}
