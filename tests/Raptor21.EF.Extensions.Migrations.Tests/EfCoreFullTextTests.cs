using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Raptor21.EF.Extensions.Migrations.Tests;

/// <summary>
/// Pins what EF Core 11's own full-text API writes next to what this package writes, which is the ground the
/// package's declarations were made obsolete on, and what a model that switches from one to the other gets from
/// <c>migrations add</c>.
/// </summary>
public class EfCoreFullTextTests
{
    [Fact]
    public void TheSameIndex_DeclaredWithEfCore_IsTheSameStatementWithoutTheGuard()
    {
        var ours = Commands<Plain, Ours>();
        var efCore = Commands<Plain, EfCore>();

        Assert.Equal(
            [
                "IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'ft_Account')\n    CREATE FULLTEXT CATALOG [ft_Account];",
                "IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[Customers]'))\n" +
                "    CREATE FULLTEXT INDEX ON [dbo].[Customers] ([FullName] LANGUAGE 1055, [Email] LANGUAGE 1055) KEY INDEX [PK_Customers] ON [ft_Account] WITH CHANGE_TRACKING AUTO;",
            ],
            ours.Select(c => c.Text));
        Assert.Equal(
            [
                "CREATE FULLTEXT CATALOG [ft_Account];",
                "CREATE FULLTEXT INDEX ON [dbo].[Customers]([FullName] LANGUAGE [Turkish], [Email] LANGUAGE [Turkish]) KEY INDEX [PK_Customers] ON [ft_Account];",
            ],
            efCore.Select(c => c.Text));

        // EF Core leaves change tracking to the server unless HasChangeTracking is called; the server's default is
        // AUTO, which is what this package spells out.

        // SQL Server refuses both statements inside a user transaction (error 574); both APIs leave it.
        Assert.All(ours.Concat(efCore), c => Assert.True(c.Suppressed));
    }

    [Fact]
    public void SwitchingADeclaredIndexToEfCore_ScaffoldsADropAndACreate()
    {
        // Why the README says to empty that one migration: the database already has this catalog and this index,
        // and the unguarded CREATE FULLTEXT CATALOG cannot run where the catalog exists.
        var commands = Commands<Ours, EfCore>();

        Assert.Equal(
            [
                "IF EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'[dbo].[Customers]'))\n    DROP FULLTEXT INDEX ON [dbo].[Customers];",
                "CREATE FULLTEXT CATALOG [ft_Account];",
                "CREATE FULLTEXT INDEX ON [dbo].[Customers]([FullName] LANGUAGE [Turkish], [Email] LANGUAGE [Turkish]) KEY INDEX [PK_Customers] ON [ft_Account];",
                "IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = N'ft_Account')\n    DROP FULLTEXT CATALOG [ft_Account];",
            ],
            commands.Select(c => c.Text));
    }

    private static List<(string Text, bool Suppressed)> Commands<TSource, TTarget>()
        where TSource : DbContext, new()
        where TTarget : DbContext, new()
    {
        using var source = new TSource();
        using var target = new TTarget();
        var targetModel = target.GetService<IDesignTimeModel>().Model;
        var operations = target.GetService<IMigrationsModelDiffer>().GetDifferences(
            source.GetService<IDesignTimeModel>().Model.GetRelationalModel(), targetModel.GetRelationalModel());

        return target.GetService<IMigrationsSqlGenerator>().Generate(operations, targetModel)
            .Select(c => (c.CommandText.ReplaceLineEndings("\n").TrimEnd(), c.TransactionSuppressed))
            .ToList();
    }

    // One subclass per variant: EF caches the built model per DbContext type.
    private abstract class Variant : DbContext
    {
        protected sealed override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder
                .UseSqlServer("Server=host-that-must-never-be-contacted;Database=none")
                .UseCodeFirstDatabaseObjects();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("dbo");
            Customers(modelBuilder);
        }

        public static EntityTypeBuilder<Customer> Customers(ModelBuilder modelBuilder)
        {
            var customers = modelBuilder.Entity<Customer>();
            customers.ToTable("Customers");
            customers.Property(c => c.FullName).HasColumnType("nvarchar(200)");
            customers.Property(c => c.EMAIL).HasColumnName("Email").HasColumnType("nvarchar(254)");
            return customers;
        }
    }

    private sealed class Plain : Variant
    {
    }

    private sealed class Ours : Variant
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            CodeFirstModelBuilderExtensions.HasFullTextCatalog(modelBuilder, "ft_Account");
            Customers(modelBuilder).HasFullTextIndex(
                "ft_Account", [new FullTextColumn(nameof(Customer.FullName), 1055), new FullTextColumn(nameof(Customer.EMAIL), 1055)]);
        }
    }

    private sealed class EfCore : Variant
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            SqlServerModelBuilderExtensions.HasFullTextCatalog(modelBuilder, "ft_Account");
            SqlServerEntityTypeBuilderExtensions.HasFullTextIndex(Customers(modelBuilder), c => new { c.FullName, c.EMAIL })
                .UseKeyIndex("PK_Customers")
                .UseCatalog("ft_Account")
                .UseLanguage(nameof(Customer.FullName), "Turkish")
                .UseLanguage(nameof(Customer.EMAIL), "Turkish");
        }
    }

    public sealed class Customer
    {
        public int Id { get; set; }

        public string FullName { get; set; } = string.Empty;

        public string EMAIL { get; set; } = string.Empty;
    }
}
