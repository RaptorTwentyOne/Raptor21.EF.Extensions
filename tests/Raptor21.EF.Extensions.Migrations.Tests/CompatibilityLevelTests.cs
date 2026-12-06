using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.SqlServer.Infrastructure.Internal;
using Xunit;

namespace Raptor21.EF.Extensions.Migrations.Tests;

/// <summary>
/// EF Core 11 assumes SQL Server compatibility level 160 (SQL Server 2022) unless it is told otherwise, and a
/// database on SQL Server 2019 runs at 150, so its context calls <c>UseCompatibilityLevel(150)</c>. These tests
/// pin that nothing this package writes into a migration depends on that setting: one model declaring every
/// object kind the package emits is diffed and generated at 150 and at EF's default, and the SQL must be the
/// same text, statement for statement, in every script mode and in both directions.
/// </summary>
/// <remarks>
/// Offline, like the rest of the suite: <see cref="IMigrationsModelDiffer.GetDifferences"/> and
/// <see cref="IMigrationsSqlGenerator.Generate"/> never open a connection. Equal text proves independence from
/// the setting; whether that text parses at level 150 only a server can prove, which is why the second test
/// also refuses the syntax SQL Server added at levels 160 and 170.
/// </remarks>
public class CompatibilityLevelTests
{
    private const string ProcedureName = "dbo.FindCustomers";
    private const string Procedure =
        "CREATE OR ALTER PROCEDURE dbo.FindCustomers @name nvarchar(200) AS\n" +
        "SELECT Id, FullName FROM dbo.Customers WHERE CONTAINS(FullName, @name) AND dbo.IsActive(Id) = 1\n";

    private const string FunctionName = "dbo.IsActive";
    private const string Function =
        "SET QUOTED_IDENTIFIER OFF\n" +
        "CREATE OR ALTER FUNCTION dbo.IsActive(@id int) RETURNS bit AS\nBEGIN RETURN 1 END\n";

    // What SQL Server added at compatibility level 160 (SQL Server 2022) and 170 (SQL Server 2025) that a
    // migration generator could plausibly write. Not a parser: a tripwire for the statement that would compile
    // on the default level and fail on the consumer's.
    private static readonly Regex NewerThanLevel150 = new(
        @"\b(GREATEST|LEAST|GENERATE_SERIES|DATE_BUCKET|DATETRUNC|JSON_OBJECT|JSON_ARRAY|JSON_OBJECTAGG|JSON_ARRAYAGG|" +
        @"JSON_PATH_EXISTS|LEFT_SHIFT|RIGHT_SHIFT|BIT_COUNT|GET_BIT|SET_BIT|APPROX_PERCENTILE_CONT|APPROX_PERCENTILE_DISC|" +
        @"REGEXP_\w+|VECTOR_\w+)\s*\(|\bIS\s+(NOT\s+)?DISTINCT\s+FROM\b|\bXML_COMPRESSION\b|\bWINDOW\s+\w+\s+AS\b|\b(json|vector)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Contexts_CompareTheConsumersLevelWithEfCore11sDefault()
    {
        // Without this the comparison below could pass by comparing a level with itself: if EF's default ever
        // moves back to 150, or UseCompatibilityLevel stops reaching the options, the two contexts are one.
        using var level150 = new EverythingAtLevel150();
        using var defaultLevel = new EverythingAtDefaultLevel();

        Assert.Equal(150, Level(level150));
        Assert.Equal(160, Level(defaultLevel));
    }

    [Theory]
    [InlineData(MigrationsSqlGenerationOptions.Default)]
    [InlineData(MigrationsSqlGenerationOptions.Script)]
    [InlineData(MigrationsSqlGenerationOptions.Script | MigrationsSqlGenerationOptions.Idempotent)]
    [InlineData(MigrationsSqlGenerationOptions.Script | MigrationsSqlGenerationOptions.NoTransactions)]
    public void UseCompatibilityLevel150_GeneratesTheSameMigrationSqlAsTheDefaultLevel(MigrationsSqlGenerationOptions options)
    {
        using var level150 = new EverythingAtLevel150();
        using var defaultLevel = new EverythingAtDefaultLevel();

        var up150 = GenerateUp(level150, options);
        var down150 = GenerateDown(level150, options);

        Assert.Equal(GenerateUp(defaultLevel, options), up150);
        Assert.Equal(GenerateDown(defaultLevel, options), down150);

        // And the model really did reach every object kind, so the equality is not between two empty scripts.
        Assert.Contains("CREATE PARTITION FUNCTION [pf_EventsMonth]", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE PARTITION SCHEME [ps_Events]", up150, StringComparison.Ordinal);
        Assert.Contains(") ON [ps_Events]([OccurredAt])", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE CLUSTERED COLUMNSTORE INDEX [cci_Events]", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE FULLTEXT CATALOG [ft_Account]", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE FULLTEXT INDEX ON [dbo].[Customers]", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE OR ALTER FUNCTION dbo.IsActive", up150, StringComparison.Ordinal);
        Assert.Contains("CREATE OR ALTER PROCEDURE dbo.FindCustomers", up150, StringComparison.Ordinal);
        Assert.Contains("DROP PROCEDURE IF EXISTS [dbo].[FindCustomers]", down150, StringComparison.Ordinal);
        Assert.Contains("DROP PARTITION FUNCTION [pf_EventsMonth]", down150, StringComparison.Ordinal);
    }

    [Fact]
    public void MigrationSqlAtLevel150_UsesNoSyntaxNewerThanLevel150()
    {
        using var level150 = new EverythingAtLevel150();

        foreach (var options in new[]
                 {
                     MigrationsSqlGenerationOptions.Default,
                     MigrationsSqlGenerationOptions.Script | MigrationsSqlGenerationOptions.Idempotent,
                 })
        {
            var sql = GenerateUp(level150, options) + GenerateDown(level150, options);
            var match = NewerThanLevel150.Match(sql);
            Assert.False(match.Success, $"'{match.Value}' needs a compatibility level above 150 ({options}).");
        }
    }

    private static int Level(DbContext context)
        => context.GetService<IDbContextOptions>().FindExtension<SqlServerOptionsExtension>()!.SqlServerCompatibilityLevel;

    // Up is a project with no snapshot yet against the model, which is the migration that creates everything; Down
    // is the same pair reversed. Each command is written out with its transaction flag, because a full-text
    // statement that moved into the migration's transaction would fail at database update with the text unchanged.
    private static string GenerateUp(DbContext context, MigrationsSqlGenerationOptions options)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        var operations = Differ(context).GetDifferences(null, model.GetRelationalModel());
        return Render(context.GetService<IMigrationsSqlGenerator>().Generate(operations, model, options));
    }

    private static string GenerateDown(DbContext context, MigrationsSqlGenerationOptions options)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        var operations = Differ(context).GetDifferences(model.GetRelationalModel(), null);
        return Render(context.GetService<IMigrationsSqlGenerator>().Generate(operations, null, options));
    }

    private static IMigrationsModelDiffer Differ(DbContext context)
        => Assert.IsAssignableFrom<CodeFirstDatabaseObjectsModelDiffer>(context.GetService<IMigrationsModelDiffer>());

    private static string Render(IReadOnlyList<MigrationCommand> commands)
    {
        var text = new StringBuilder();
        foreach (var command in commands)
        {
            text.Append("-- suppressed: ").Append(command.TransactionSuppressed).Append('\n');
            text.Append(command.CommandText.ReplaceLineEndings("\n")).Append('\n');
        }

        return text.ToString();
    }

    // Two subclasses rather than one context with a constructor argument: EF caches the built model per DbContext
    // type, and the level is part of the options EF builds its internal service provider from.
    private abstract class Everything : DbContext
    {
        protected abstract int? CompatibilityLevel { get; }

        protected sealed override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseSqlServer(
                    "Server=host-that-must-never-be-contacted;Database=none",
                    sqlServer =>
                    {
                        if (CompatibilityLevel is int level)
                            sqlServer.UseCompatibilityLevel(level);
                    })
                .UseCodeFirstDatabaseObjects();

        // Every object kind this package writes into a migration, next to an ordinary table EF writes on its own:
        // a partition function and scheme, a table placed on the scheme with a clustered columnstore index, a
        // full-text catalog and index, a user-defined function with a module preamble, and a procedure.
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("dbo");
            modelBuilder.Entity<Widget>();

            modelBuilder.HasPartitionFunction(
                "pf_EventsMonth", "datetime2(3)", PartitionRange.Right, PartitionBoundaries.Monthly(new DateOnly(2026, 8, 1), 3));
            modelBuilder.HasPartitionScheme("ps_Events", "pf_EventsMonth");

            var events = modelBuilder.Entity<Event>();
            events.ToTable("Events");
            events.Property(e => e.OccurredAt).HasColumnType("datetime2(3)");
            events.HasKey(e => new { e.Id, e.OccurredAt }).IsClustered(false);
            events.HasIndex(e => e.Kind);
            events.OnPartitionScheme("ps_Events", e => e.OccurredAt).HasClusteredColumnstoreIndex("cci_Events");

            modelBuilder.HasFullTextCatalog("ft_Account");
            var customers = modelBuilder.Entity<Customer>();
            customers.ToTable("Customers");
            customers.Property(c => c.FullName).HasColumnType("nvarchar(200)");
            customers.HasFullTextIndex("ft_Account", c => c.FullName);

            modelBuilder.Model.SetAnnotation(FunctionScript.AnnotationPrefix + FunctionName, Function);
            modelBuilder.Model.SetAnnotation(StoredProcedureScript.AnnotationPrefix + ProcedureName, Procedure);
        }
    }

    private sealed class EverythingAtLevel150 : Everything
    {
        protected override int? CompatibilityLevel => 150;
    }

    private sealed class EverythingAtDefaultLevel : Everything
    {
        protected override int? CompatibilityLevel => null;
    }

    private sealed class Widget
    {
        public int Id { get; set; }

        public string? Name { get; set; }
    }

    private sealed class Event
    {
        public long Id { get; set; }

        public DateTime OccurredAt { get; set; }

        public string? Kind { get; set; }
    }

    private sealed class Customer
    {
        public int Id { get; set; }

        public string? FullName { get; set; }
    }
}
