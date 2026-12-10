using System.Diagnostics.CodeAnalysis;
using DotRocks.Data;
using DotRocks.EntityFrameworkCore.Design;
using DotRocks.EntityFrameworkCore.Metadata;
using DotRocks.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotRocks.EntityFrameworkCore.Tests;

public sealed class DotRocksMigrationsTests
{
    private static readonly string[] IdColumn = ["id"];
    private static readonly string[] NameColumn = ["name"];
    private static readonly string[] MissingColumn = ["missing"];

    [Fact]
    public void Generate_CreateTable_ProducesStarRocksPrimaryKeyTableSql()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        string sql = GenerateSql(generator, CreateWidgetsTable());

        Assert.Contains("CREATE TABLE `unit_db`.`widgets`", sql, StringComparison.Ordinal);
        Assert.Contains("`id` int NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("`name` varchar(64) NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("DUPLICATE KEY(`id`)", sql, StringComparison.Ordinal);
        Assert.Contains("DISTRIBUTED BY HASH(`id`) BUCKETS 1", sql, StringComparison.Ordinal);
        Assert.Contains("PROPERTIES ('replication_num' = '1')", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTable_ProducesExactDuplicateKeyDdl()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        string sql = GenerateSql(generator, CreateWidgetsTable());

        AssertEqualDdl(
            """
            CREATE TABLE `unit_db`.`widgets` (
                `id` int NOT NULL,
                `name` varchar(64) NOT NULL
            ) DUPLICATE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            PROPERTIES ('replication_num' = '1')
            """,
            sql
        );
    }

    [Fact]
    public void Generate_CreateTable_ProducesExactPrimaryKeyDdlWithSortKey()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:KeyModel", DotRocksTableKeyModel.PrimaryKey);
        operation.AddAnnotation("DotRocks:KeyColumns", IdColumn);
        operation.AddAnnotation("DotRocks:DistributionColumns", NameColumn);
        operation.AddAnnotation("DotRocks:DistributionBuckets", 8);
        operation.AddAnnotation("DotRocks:SortKeyColumns", NameColumn);
        operation.AddAnnotation("DotRocks:ReplicationNum", 3);

        string sql = GenerateSql(generator, operation);

        AssertEqualDdl(
            """
            CREATE TABLE `unit_db`.`widgets` (
                `id` int NOT NULL,
                `name` varchar(64) NOT NULL
            ) PRIMARY KEY(`id`)
            DISTRIBUTED BY HASH(`name`) BUCKETS 8
            ORDER BY (`name`)
            PROPERTIES ('replication_num' = '3')
            """,
            sql
        );
    }

    [Fact]
    public void Generate_CreateTable_ProducesExactUniqueKeyDdlWithRandomDistribution()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:KeyModel", DotRocksTableKeyModel.UniqueKey);
        operation.AddAnnotation("DotRocks:KeyColumns", IdColumn);
        operation.AddAnnotation("DotRocks:RandomDistribution", true);
        operation.AddAnnotation("DotRocks:DistributionBuckets", 3);
        operation.AddAnnotation(
            "DotRocks:Properties",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["compression"] = "LZ4" }
        );

        string sql = GenerateSql(generator, operation);

        AssertEqualDdl(
            """
            CREATE TABLE `unit_db`.`widgets` (
                `id` int NOT NULL,
                `name` varchar(64) NOT NULL
            ) UNIQUE KEY(`id`)
            DISTRIBUTED BY RANDOM BUCKETS 3
            PROPERTIES ('compression' = 'LZ4', 'replication_num' = '1')
            """,
            sql
        );
    }

    [Fact]
    public void Generate_CreateTableWithRandomDistribution_ProducesRandomBucketsSql()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:RandomDistribution", true);
        operation.AddAnnotation("DotRocks:DistributionBuckets", 3);

        string sql = GenerateSql(generator, operation);

        Assert.Contains("DISTRIBUTED BY RANDOM BUCKETS 3", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DISTRIBUTED BY HASH", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithSortKey_ProducesOrderByClause()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:SortKeyColumns", NameColumn);

        string sql = GenerateSql(generator, operation);

        Assert.Contains("ORDER BY (`name`)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithProperty_MergesIntoPropertiesClause()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation(
            "DotRocks:Properties",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bloom_filter_columns"] = "name",
            }
        );

        string sql = GenerateSql(generator, operation);

        Assert.Contains("'bloom_filter_columns' = 'name'", sql, StringComparison.Ordinal);
        Assert.Contains("'replication_num' = '1'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithQuoteInProperty_EscapesInsteadOfInjecting()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation(
            "DotRocks:Properties",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "a' DROP" }
        );

        string sql = GenerateSql(generator, operation);

        // The single quote is doubled inside the literal, so it cannot break out of the value.
        Assert.Contains("'x' = 'a'' DROP'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithBackslashInProperty_EscapesBackslash()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation(
            "DotRocks:Properties",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = "a\\" }
        );

        string sql = GenerateSql(generator, operation);

        // StarRocks treats backslash as an escape character, so a trailing backslash must be
        // doubled; otherwise 'a\' would consume the closing quote and corrupt the DDL.
        Assert.Contains("'path' = 'a\\\\'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithEmptyPropertyName_Throws()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation(
            "DotRocks:Properties",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["  "] = "value" }
        );

        Assert.Throws<NotSupportedException>(() => GenerateSql(generator, operation));
    }

    [Fact]
    public void Generate_CreateTableWithPrimaryKeyShape_ProducesPrimaryKeyTableSql()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:KeyModel", DotRocksTableKeyModel.PrimaryKey);
        operation.AddAnnotation("DotRocks:KeyColumns", IdColumn);

        string sql = GenerateSql(generator, operation);

        Assert.Contains("PRIMARY KEY(`id`)", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DUPLICATE KEY", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithUniqueKeyShape_ProducesUniqueKeyTableSql()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:KeyModel", DotRocksTableKeyModel.UniqueKey);
        operation.AddAnnotation("DotRocks:KeyColumns", IdColumn);

        string sql = GenerateSql(generator, operation);

        Assert.Contains("UNIQUE KEY(`id`)", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DUPLICATE KEY", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIMARY KEY(", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithFloatingPointKeyColumn_Throws()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new CreateTableOperation { Name = "metrics", Schema = "unit_db" };
        operation.Columns.Add(
            new AddColumnOperation
            {
                Name = "ratio",
                Table = operation.Name,
                Schema = operation.Schema,
                ClrType = typeof(double),
                ColumnType = "double",
                IsNullable = false,
            }
        );
        operation.PrimaryKey = new AddPrimaryKeyOperation
        {
            Name = "PK_metrics",
            Table = operation.Name,
            Schema = operation.Schema,
            Columns = ["ratio"],
        };

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );
        Assert.Contains("FLOAT and DOUBLE", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CreateTableWithDistributionAndReplicationShape_UsesConfiguredValues()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation("DotRocks:DistributionColumns", NameColumn);
        operation.AddAnnotation("DotRocks:DistributionBuckets", 8);
        operation.AddAnnotation("DotRocks:ReplicationNum", 3);

        string sql = GenerateSql(generator, operation);

        Assert.Contains("DISTRIBUTED BY HASH(`name`) BUCKETS 8", sql, StringComparison.Ordinal);
        Assert.Contains("PROPERTIES ('replication_num' = '3')", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_EnsureSchema_ProducesCreateDatabaseIfNotExistsSql()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        string sql = GenerateSql(generator, new EnsureSchemaOperation { Name = "unit_db" });

        Assert.Contains("CREATE DATABASE IF NOT EXISTS `unit_db`", sql, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(UnsupportedTableShapeAnnotations))]
    public void Generate_CreateTableWithUnsupportedTableShapeAnnotation_ThrowsNotSupportedException(
        string annotation,
        object value,
        string expectedMessage
    )
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.AddAnnotation(annotation, value);

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EntityTypeBuilderExtensions_SetStarRocksTableShapeAnnotations()
    {
        var optionsBuilder = new DbContextOptionsBuilder<TableShapeContext>();
        optionsBuilder.UseStarRocks("Server=127.0.0.1;Port=9030;User ID=root");

        using var context = new TableShapeContext(optionsBuilder.Options);
        var entityType = context.Model.FindEntityType(typeof(TableShapeWidget));

        Assert.NotNull(entityType);
        Assert.Equal(
            DotRocksTableKeyModel.PrimaryKey,
            entityType.FindAnnotation("DotRocks:KeyModel")?.Value
        );
        Assert.Equal(
            IdColumn,
            Assert.IsType<string[]>(entityType.FindAnnotation("DotRocks:KeyColumns")?.Value)
        );
        Assert.Equal(
            IdColumn,
            Assert.IsType<string[]>(
                entityType.FindAnnotation("DotRocks:DistributionColumns")?.Value
            )
        );
        Assert.Equal(4, entityType.FindAnnotation("DotRocks:DistributionBuckets")?.Value);
        Assert.Equal(2, entityType.FindAnnotation("DotRocks:ReplicationNum")?.Value);
    }

    [Fact]
    public void MigrationsModelDiffer_CarriesTableShapeAnnotationsFromModel()
    {
        var optionsBuilder = new DbContextOptionsBuilder<TableShapeContext>();
        optionsBuilder.UseStarRocks("Server=127.0.0.1;Port=9030;User ID=root");
        using var context = new TableShapeContext(optionsBuilder.Options);
        var differ = context.GetService<IMigrationsModelDiffer>();
        IRelationalModel model = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        CreateTableOperation operation = Assert.Single(
            differ.GetDifferences(null, model).OfType<CreateTableOperation>()
        );

        Assert.Equal(
            DotRocksTableKeyModel.PrimaryKey,
            operation.FindAnnotation("DotRocks:KeyModel")?.Value
        );
        Assert.Equal(
            IdColumn,
            Assert.IsType<string[]>(operation.FindAnnotation("DotRocks:KeyColumns")?.Value)
        );
        Assert.Equal(
            IdColumn,
            Assert.IsType<string[]>(operation.FindAnnotation("DotRocks:DistributionColumns")?.Value)
        );
        Assert.Equal(4, operation.FindAnnotation("DotRocks:DistributionBuckets")?.Value);
        Assert.Equal(2, operation.FindAnnotation("DotRocks:ReplicationNum")?.Value);
    }

    [Fact]
    public void CSharpMigrationGenerator_PreservesTableShapeAnnotationsInGeneratedCode()
    {
        using var context = CreateTableShapeContext();
        var differ = context.GetService<IMigrationsModelDiffer>();
        IRelationalModel model = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        CreateTableOperation operation = Assert.Single(
            differ.GetDifferences(null, model).OfType<CreateTableOperation>()
        );
        IMigrationsCodeGenerator generator = SelectCSharpMigrationsGenerator();

        string migration = generator.GenerateMigration(
            "DotRocks.EntityFrameworkCore.Tests.Migrations",
            "CreateTableShape",
            [operation],
            []
        );
        string snapshot = generator.GenerateSnapshot(
            "DotRocks.EntityFrameworkCore.Tests.Migrations",
            typeof(TableShapeContext),
            "TableShapeContextModelSnapshot",
            context.GetService<IDesignTimeModel>().Model
        );

        Assert.Contains(
            ".Annotation(\"DotRocks:KeyModel\", DotRocksTableKeyModel.PrimaryKey)",
            migration,
            StringComparison.Ordinal
        );
        Assert.Contains(
            ".Annotation(\"DotRocks:KeyColumns\", new[] { \"id\" })",
            migration,
            StringComparison.Ordinal
        );
        Assert.Contains(
            ".Annotation(\"DotRocks:DistributionColumns\", new[] { \"id\" })",
            migration,
            StringComparison.Ordinal
        );
        Assert.Contains(
            ".Annotation(\"DotRocks:DistributionBuckets\", 4)",
            migration,
            StringComparison.Ordinal
        );
        Assert.Contains(
            ".Annotation(\"DotRocks:ReplicationNum\", 2)",
            migration,
            StringComparison.Ordinal
        );
        Assert.Contains(".HasStarRocksPrimaryKey(\"id\")", snapshot, StringComparison.Ordinal);
        Assert.Contains(
            ".HasStarRocksHashDistribution(4, \"id\")",
            snapshot,
            StringComparison.Ordinal
        );
        Assert.Contains(".HasStarRocksReplicationNum(2)", snapshot, StringComparison.Ordinal);
    }

    [Fact]
    public void EntityTypeBuilderExtensions_RejectInvalidTableShapeValues()
    {
        var builder = new ModelBuilder();

        Assert.Throws<ArgumentException>(() =>
            builder.Entity<TableShapeWidget>().HasStarRocksPrimaryKey([])
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.Entity<TableShapeWidget>().HasStarRocksHashDistribution(0, "id")
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.Entity<TableShapeWidget>().HasStarRocksReplicationNum(0)
        );
    }

    [Fact]
    public void DistributedRandomly_ReplacesHashDistributionColumns()
    {
        var builder = new ModelBuilder();
        var entity = builder.Entity<TableShapeWidget>();

        entity.HasStarRocksHashDistribution(4, "id");
        entity.DistributedRandomly(7);

        Assert.True(entity.Metadata.FindAnnotation("DotRocks:RandomDistribution")?.Value as bool?);
        Assert.Equal(7, entity.Metadata.FindAnnotation("DotRocks:DistributionBuckets")?.Value);
        Assert.Null(entity.Metadata.FindAnnotation("DotRocks:DistributionColumns"));
    }

    [Fact]
    public void HasStarRocksRandomDistribution_DefaultsToOneBucket()
    {
        var builder = new ModelBuilder();
        var entity = builder.Entity<TableShapeWidget>();

        entity.HasStarRocksHashDistribution(4, "id");
        entity.HasStarRocksRandomDistribution();

        Assert.True(entity.Metadata.FindAnnotation("DotRocks:RandomDistribution")?.Value as bool?);
        Assert.Equal(1, entity.Metadata.FindAnnotation("DotRocks:DistributionBuckets")?.Value);
        Assert.Null(entity.Metadata.FindAnnotation("DotRocks:DistributionColumns"));
    }

    [Fact]
    public void HasStarRocksSortKey_SetsSortKeyColumns()
    {
        var builder = new ModelBuilder();
        var entity = builder.Entity<TableShapeWidget>();

        entity.HasStarRocksSortKey("name");

        Assert.Equal(
            NameColumn,
            Assert.IsType<string[]>(
                entity.Metadata.FindAnnotation("DotRocks:SortKeyColumns")?.Value
            )
        );
    }

    [Fact]
    public void MigrationsModelDiffer_CarriesSortKeyRandomDistributionAndProperties()
    {
        var optionsBuilder = new DbContextOptionsBuilder<RandomShapeContext>();
        optionsBuilder.UseStarRocks("Server=127.0.0.1;Port=9030;User ID=root");
        using var context = new RandomShapeContext(optionsBuilder.Options);
        var differ = context.GetService<IMigrationsModelDiffer>();
        IRelationalModel model = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        CreateTableOperation operation = Assert.Single(
            differ.GetDifferences(null, model).OfType<CreateTableOperation>()
        );

        Assert.Equal(true, operation.FindAnnotation("DotRocks:RandomDistribution")?.Value);
        Assert.Equal(
            IdColumn,
            Assert.IsType<string[]>(operation.FindAnnotation("DotRocks:SortKeyColumns")?.Value)
        );
        Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(
            operation.FindAnnotation("DotRocks:Properties")?.Value
        );

        string sql = GenerateSql(context.GetService<IMigrationsSqlGenerator>(), operation);
        Assert.Contains("DISTRIBUTED BY RANDOM BUCKETS 3", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY (`id`)", sql, StringComparison.Ordinal);
        Assert.Contains("'compression' = 'LZ4'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void EntityTypeBuilderExtensions_SetSortKeyAndMergeTableProperties()
    {
        var builder = new ModelBuilder();
        var entity = builder.Entity<TableShapeWidget>();

        entity.HasSortKey("name");
        entity.HasStarRocksProperty("compression", "LZ4");
        entity.HasStarRocksProperty("bloom_filter_columns", "name");

        Assert.Equal(
            NameColumn,
            Assert.IsType<string[]>(
                entity.Metadata.FindAnnotation("DotRocks:SortKeyColumns")?.Value
            )
        );
        IReadOnlyDictionary<string, string> properties = Assert.IsAssignableFrom<
            IReadOnlyDictionary<string, string>
        >(entity.Metadata.FindAnnotation("DotRocks:Properties")?.Value);
        Assert.Equal("LZ4", properties["compression"]);
        Assert.Equal("name", properties["bloom_filter_columns"]);
    }

    [Theory]
    [MemberData(nameof(UnsupportedOperations))]
    public void Generate_UnsupportedMigrationOperation_ThrowsNotSupportedException(
        MigrationOperation operation,
        string expectedMessage
    )
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            generator.Generate([operation], context.Model)
        );

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_CreateTableWithDefault_ThrowsNotSupportedException()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.Columns[1].DefaultValue = "created";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            generator.Generate([operation], context.Model)
        );

        Assert.Contains("generated/default", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_CreateTableWithComputedColumn_ThrowsNotSupportedException()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.Columns[1].ComputedColumnSql = "concat(name, '_computed')";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            generator.Generate([operation], context.Model)
        );

        Assert.Contains("generated/default", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HistoryRepository_GeneratesStarRocksHistorySql()
    {
        using var context = CreateContext();
        var history = context.GetService<IHistoryRepository>();

        string createSql = history.GetCreateIfNotExistsScript();
        string insertSql = history.GetInsertScript(new HistoryRow("202606190001_Create", "10.0.9"));
        string deleteSql = history.GetDeleteScript("202606190001_Create");

        Assert.Contains(
            "CREATE TABLE IF NOT EXISTS `__EFMigrationsHistory`",
            createSql,
            StringComparison.Ordinal
        );
        Assert.Contains("DUPLICATE KEY(`MigrationId`)", createSql, StringComparison.Ordinal);
        Assert.Contains(
            "DISTRIBUTED BY HASH(`MigrationId`) BUCKETS 1",
            createSql,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "INSERT INTO `__EFMigrationsHistory` (`MigrationId`, `ProductVersion`) VALUES ('202606190001_Create', '10.0.9')",
            insertSql,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "DELETE FROM `__EFMigrationsHistory` WHERE `MigrationId` = '202606190001_Create'",
            deleteSql,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void HistoryRepository_MigrationLock_RequiresExternalSerialization()
    {
        using var context = CreateContext();
        var history = context.GetService<IHistoryRepository>();

        Assert.Throws<NotSupportedException>(() => history.AcquireDatabaseLock());
    }

    [Fact]
    public void HistoryRepository_ExternalMigrationLockPolicy_ProducesToken()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnitContext>();
        optionsBuilder.UseStarRocks(
            "Server=127.0.0.1;User ID=root",
            starRocks => starRocks.ExternallySerializedMigrations()
        );
        using var context = new UnitContext(optionsBuilder.Options);
        var history = context.GetService<IHistoryRepository>();

        using IMigrationsDatabaseLock synchronous = history.AcquireDatabaseLock();
        Assert.Same(
            history,
            Assert.IsType<DotRocksMigrationDatabaseLock>(synchronous).HistoryRepository
        );
    }

    [Fact]
    public async Task HistoryRepository_AsyncMigrationLock_RequiresExternalSerialization()
    {
        using var context = CreateContext();
        var history = context.GetService<IHistoryRepository>();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            history.AcquireDatabaseLockAsync(TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task HistoryRepository_ExternalMigrationLockPolicy_HonorsAsyncDisposalAndCancellation()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnitContext>();
        optionsBuilder.UseStarRocks(
            "Server=127.0.0.1;User ID=root",
            starRocks => starRocks.ExternallySerializedMigrations()
        );
        using var context = new UnitContext(optionsBuilder.Options);
        var history = context.GetService<IHistoryRepository>();
        IMigrationsDatabaseLock token = await history
            .AcquireDatabaseLockAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        await using var tokenScope = token.ConfigureAwait(true);
        Assert.Same(history, Assert.IsType<DotRocksMigrationDatabaseLock>(token).HistoryRepository);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            history.AcquireDatabaseLockAsync(cancellation.Token)
        );
    }

    [Theory]
    [InlineData(1049, true)]
    [InlineData(5501, true)]
    [InlineData(5502, false)]
    [InlineData(1045, false)]
    [InlineData(null, false)]
    public void HistoryRepository_IsUnknownDatabase_MatchesOnlyMissingDatabaseCodes(
        int? serverErrorCode,
        bool isUnknownDatabase
    )
    {
        Assert.Equal(
            isUnknownDatabase,
            DotRocksHistoryRepository.IsUnknownDatabase(serverErrorCode)
        );
    }

    [Fact]
    [SuppressMessage(
        "Usage",
        "CA1849:Call async methods when in an async method",
        Justification = "Tests synchronous and asynchronous database existence contracts."
    )]
    public async Task DatabaseCreator_Exists_PropagatesConnectionFailures()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnitContext>();
        optionsBuilder.UseStarRocks(
            "Server=127.0.0.1;Port=1;User ID=root;Connection Timeout=1;Pooling=false"
        );
        using var context = new UnitContext(optionsBuilder.Options);
        var creator = context.GetService<IRelationalDatabaseCreator>();
        Assert.Throws<DotRocksException>(() => creator.Exists());
        await Assert
            .ThrowsAsync<DotRocksException>(() =>
                creator.ExistsAsync(TestContext.Current.CancellationToken)
            )
            .ConfigureAwait(true);
        Assert.False(creator.CanConnect());
    }

    [Fact]
    public void HistoryRepository_Exists_DoesNotTreatConnectionFailureAsMissingDatabase()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnitContext>();
        optionsBuilder.UseStarRocks(
            "Server=127.0.0.1;Port=1;User ID=root;Connection Timeout=1;Pooling=false"
        );
        using var context = new UnitContext(optionsBuilder.Options);
        var history = context.GetService<IHistoryRepository>();

        Assert.Throws<DotRocksException>(() => history.Exists());
    }

    [Fact]
    public void HistoryRepository_IdempotentScripts_ThrowNotSupportedException()
    {
        using var context = CreateContext();
        var history = context.GetService<IHistoryRepository>();

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            history.GetBeginIfNotExistsScript("202606190001_Create")
        );

        Assert.Contains("idempotent", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<MigrationOperation, string> UnsupportedOperations() =>
        new()
        {
            { CreateAddColumnOperation(), "ADD COLUMN" },
            { CreateDropColumnOperation(), "DROP COLUMN" },
            { CreateAlterColumnOperation(), "ALTER COLUMN" },
            { CreateRenameTableOperation(), "RENAME TABLE" },
            { CreateRenameColumnOperation(), "RENAME COLUMN" },
            { CreateIndexOperation(), "CREATE INDEX" },
            { CreateDropIndexOperation(), "DROP INDEX" },
            { CreateAddPrimaryKeyOperation(), "ADD PRIMARY KEY" },
            { CreateDropPrimaryKeyOperation(), "DROP PRIMARY KEY" },
            { CreateForeignKeyOperation(), "ADD FOREIGN KEY" },
            {
                new DropSchemaOperation { Name = "unit_db" },
                "DROP DATABASE"
            },
            {
                new SqlOperation { Sql = "TRUNCATE TABLE `widgets`" },
                "TRUNCATE TABLE"
            },
            {
                new AlterTableOperation { Name = "widgets", Schema = "unit_db" },
                "ALTER TABLE"
            },
            {
                new SqlOperation { Sql = "SELECT 1;\nTRUNCATE TABLE `widgets`" },
                "TRUNCATE TABLE"
            },
        };

    public static TheoryData<string, object, string> UnsupportedTableShapeAnnotations() =>
        new()
        {
            { "DotRocks:KeyModel", "AGGREGATE KEY", "table key model" },
            { "DotRocks:KeyColumns", Array.Empty<string>(), "table key column" },
            { "DotRocks:KeyColumns", MissingColumn, "unknown column" },
            { "DotRocks:DistributionColumns", MissingColumn, "unknown column" },
            { "DotRocks:DistributionBuckets", 0, "bucket" },
            { "DotRocks:SortKeyColumns", MissingColumn, "unknown column" },
            { "DotRocks:ReplicationNum", 0, "replication" },
        };

    [Fact]
    public void Generate_Sql_SplitsHandWrittenBatchesIntoOneCommandPerStatement()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        // StarRocks executes every ';'-separated statement of one command while DotRocks reads back
        // a single result, so a hand-written batch must not travel as one command.
        var operation = new SqlOperation
        {
            Sql =
                "/* setup */; DROP TABLE `a`;\nINSERT INTO `b` VALUES ('x;y'); -- done\n/* note */ UPDATE `c` SET `v` = 1;;",
        };

        Assert.Equal(
            [
                "DROP TABLE `a`;",
                "INSERT INTO `b` VALUES ('x;y');",
                "-- done\n/* note */ UPDATE `c` SET `v` = 1;",
            ],
            generator
                .Generate([operation], model: null)
                .Select(command => command.CommandText.Trim())
        );
    }

    [Theory]
    [InlineData("/* setup */; DROP TABLE `a`", "DROP TABLE `a`;")]
    [InlineData("UPDATE `t` SET `v` = 1;;", "UPDATE `t` SET `v` = 1;")]
    public void Generate_Sql_DropsEmptyStatementsAroundOneRealStatement(string sql, string expected)
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new SqlOperation { Sql = sql };

        MigrationCommand command = Assert.Single(generator.Generate([operation], model: null));

        Assert.Equal(expected, command.CommandText.Trim());
    }

    [Fact]
    public void Generate_Sql_KeepsSingleStatementTextAsOneCommand()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        const string sql = "-- note ; here\nSELECT `id` FROM `widgets` WHERE `name` = ';'";
        var operation = new SqlOperation { Sql = sql, SuppressTransaction = true };

        IReadOnlyList<MigrationCommand> commands = generator.Generate([operation], model: null);

        Assert.Equal(sql, Assert.Single(commands).CommandText.Trim());
        Assert.True(commands[0].TransactionSuppressed);
    }

    // StarRocks accepts a table comment only after the key clause, and a column comment after the
    // nullability. Before this the provider dropped both silently.
    [Fact]
    public void Generate_CreateTable_EmitsTableAndColumnComments()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.Comment = "Order widgets";
        operation.Columns[1].Comment = "Display name";

        string sql = GenerateSql(generator, operation);

        AssertEqualDdl(
            """
            CREATE TABLE `unit_db`.`widgets` (
                `id` int NOT NULL,
                `name` varchar(64) NOT NULL COMMENT 'Display name'
            ) DUPLICATE KEY(`id`)
            COMMENT 'Order widgets'
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            PROPERTIES ('replication_num' = '1')
            """,
            sql
        );
    }

    [Fact]
    public void Generate_CreateTableWithQuoteAndBackslashInComment_EscapesComment()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.Comment = "it's \\ done; DROP TABLE widgets; -- \nsecond line";

        string sql = GenerateSql(generator, operation);

        Assert.Contains(
            "COMMENT 'it''s \\\\ done; DROP TABLE widgets; -- \\nsecond line'",
            sql,
            StringComparison.Ordinal
        );
        // The semicolons stay inside the literal: none terminates the statement early.
        Assert.Equal(0, CountStatementTerminators(sql));
    }

    // HasData reaches the provider as InsertData/UpdateData/DeleteData operations. Their rows are
    // not tracked, so they carry literal values rather than parameters.
    [Fact]
    [SuppressMessage(
        "Performance",
        "CA1814:Prefer jagged arrays over multidimensional",
        Justification = "EF Core data operations carry their row values in a rectangular array."
    )]
    public void Generate_InsertData_EmitsOneLiteralInsertPerRow()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new InsertDataOperation
        {
            Schema = "unit_db",
            Table = "widgets",
            Columns = ["id", "name", "updated_at", "notes"],
            ColumnTypes = ["int", "varchar(64)", "datetime", "varchar(64)"],
            Values = new object[,]
            {
                // EF-generated migrations write a C# null for a null seed value.
                { 1, "it's \\ done", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), null! },
                {
                    2,
                    @"two\three",
                    new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddMicroseconds(123456),
                    null!,
                },
            },
        };

        IReadOnlyList<MigrationCommand> commands = generator.Generate([operation], model: null);

        Assert.Equal(2, commands.Count);
        // StarRocks refuses a second write to a table inside one transaction.
        Assert.All(commands, command => Assert.True(command.TransactionSuppressed));
        AssertEqualDdl(
            "INSERT INTO `unit_db`.`widgets` (`id`, `name`, `updated_at`, `notes`) "
                + "VALUES (1, 'it''s \\\\ done', DATETIME '2026-01-02 03:04:05.000000', NULL);",
            commands[0].CommandText.Trim()
        );
        AssertEqualDdl(
            "INSERT INTO `unit_db`.`widgets` (`id`, `name`, `updated_at`, `notes`) "
                + "VALUES (2, 'two\\\\three', DATETIME '2026-01-02 03:04:05.123456', NULL);",
            commands[1].CommandText.Trim()
        );
        Assert.DoesNotContain("@p", commands[0].CommandText, StringComparison.Ordinal);
    }

    [Fact]
    [SuppressMessage(
        "Performance",
        "CA1814:Prefer jagged arrays over multidimensional",
        Justification = "EF Core data operations carry their row values in a rectangular array."
    )]
    public void Generate_UpdateData_EmitsOneLiteralUpdatePerRow()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new UpdateDataOperation
        {
            Schema = "unit_db",
            Table = "widgets",
            KeyColumns = ["id"],
            KeyColumnTypes = ["int"],
            KeyValues = new object[,]
            {
                { 1 },
                { 2 },
            },
            Columns = ["name"],
            ColumnTypes = ["varchar(64)"],
            Values = new object[,]
            {
                { "renamed" },
                { "renamed too" },
            },
        };

        IReadOnlyList<MigrationCommand> commands = generator.Generate([operation], model: null);

        Assert.Equal(
            [
                "UPDATE `unit_db`.`widgets` SET `name` = 'renamed' WHERE `id` = 1;",
                "UPDATE `unit_db`.`widgets` SET `name` = 'renamed too' WHERE `id` = 2;",
            ],
            commands.Select(command => command.CommandText.Trim())
        );
    }

    [Fact]
    [SuppressMessage(
        "Performance",
        "CA1814:Prefer jagged arrays over multidimensional",
        Justification = "EF Core data operations carry their row values in a rectangular array."
    )]
    public void Generate_DeleteData_EmitsOneLiteralDeletePerRow()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new DeleteDataOperation
        {
            Schema = "unit_db",
            Table = "widgets",
            KeyColumns = ["id"],
            KeyColumnTypes = ["int"],
            KeyValues = new object[,]
            {
                { 1 },
                { 2 },
                { 3 },
            },
        };

        IReadOnlyList<MigrationCommand> commands = generator.Generate([operation], model: null);

        Assert.Equal(
            [
                "DELETE FROM `unit_db`.`widgets` WHERE `id` = 1;",
                "DELETE FROM `unit_db`.`widgets` WHERE `id` = 2;",
                "DELETE FROM `unit_db`.`widgets` WHERE `id` = 3;",
            ],
            commands.Select(command => command.CommandText.Trim())
        );
    }

    [Fact]
    [SuppressMessage(
        "Performance",
        "CA1814:Prefer jagged arrays over multidimensional",
        Justification = "EF Core data operations carry their row values in a rectangular array."
    )]
    public void Generate_DeleteData_ComparesANullKeyWithIsNull()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var operation = new DeleteDataOperation
        {
            Schema = "unit_db",
            Table = "widgets",
            KeyColumns = ["id", "code"],
            KeyColumnTypes = ["int", "varchar(64)"],
            KeyValues = new object[,]
            {
                { 1, null! },
            },
        };

        MigrationCommand command = Assert.Single(generator.Generate([operation], model: null));

        AssertEqualDdl(
            "DELETE FROM `unit_db`.`widgets` WHERE `id` = 1 AND `code` IS NULL;",
            command.CommandText.Trim()
        );
    }

    // Counts ';' outside single-quoted literals: StarRocks would run one statement per count.
    private static int CountStatementTerminators(string sql)
    {
        int count = 0;
        bool quoted = false;
        for (int index = 0; index < sql.Length; index++)
        {
            char current = sql[index];
            if (current == '\\' && quoted)
            {
                index++;
            }
            else if (current == '\'')
            {
                quoted = !quoted;
            }
            else if (current == ';' && !quoted)
            {
                count++;
            }
        }

        return count;
    }

    // Compares full DDL with line endings normalized so the golden strings are platform-stable.
    private static void AssertEqualDdl(string expected, string actual) =>
        Assert.Equal(expected.ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));

    [Fact]
    public void Generate_CreateTableWithUniqueConstraint_Throws()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.UniqueConstraints.Add(
            new AddUniqueConstraintOperation
            {
                Name = "AK_widgets_name",
                Table = operation.Name,
                Schema = operation.Schema,
                Columns = ["name"],
            }
        );

        // StarRocks has no unique constraints; the table must not be created without it silently.
        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );

        Assert.Contains(
            "unique constraint 'AK_widgets_name'",
            exception.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Generate_CreateTableWithCheckConstraint_Throws()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.CheckConstraints.Add(
            new AddCheckConstraintOperation
            {
                Name = "CK_widgets_id",
                Table = operation.Name,
                Schema = operation.Schema,
                Sql = "`id` > 0",
            }
        );

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );

        Assert.Contains(
            "check constraint 'CK_widgets_id'",
            exception.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Generate_CreateTableWithInlineForeignKey_Throws()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        CreateTableOperation operation = CreateWidgetsTable();
        operation.ForeignKeys.Add(
            new AddForeignKeyOperation
            {
                Name = "FK_widgets_owners",
                Table = operation.Name,
                Schema = operation.Schema,
                Columns = ["id"],
                PrincipalTable = "owners",
                PrincipalColumns = ["id"],
            }
        );

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );

        Assert.Contains(
            "foreign key 'FK_widgets_owners'",
            exception.Message,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("AddUniqueConstraint")]
    [InlineData("DropUniqueConstraint")]
    [InlineData("AddCheckConstraint")]
    [InlineData("DropCheckConstraint")]
    [InlineData("DropForeignKey")]
    public void Generate_StandaloneConstraintOperation_ThrowsNotSupportedException(string kind)
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        MigrationOperation operation = kind switch
        {
            "AddUniqueConstraint" => new AddUniqueConstraintOperation
            {
                Name = "AK_widgets_name",
                Table = "widgets",
                Columns = ["name"],
            },
            "DropUniqueConstraint" => new DropUniqueConstraintOperation
            {
                Name = "AK_widgets_name",
                Table = "widgets",
            },
            "AddCheckConstraint" => new AddCheckConstraintOperation
            {
                Name = "CK_widgets_id",
                Table = "widgets",
                Sql = "`id` > 0",
            },
            "DropCheckConstraint" => new DropCheckConstraintOperation
            {
                Name = "CK_widgets_id",
                Table = "widgets",
            },
            _ => new DropForeignKeyOperation { Name = "FK_widgets_owners", Table = "widgets" },
        };

        // The base generator would emit ALTER TABLE … CONSTRAINT SQL that StarRocks rejects at
        // runtime; the provider refuses up front with its usual message.
        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            GenerateSql(generator, operation)
        );

        Assert.Contains("do not support", exception.Message, StringComparison.Ordinal);
    }

    private static string GenerateSql(
        IMigrationsSqlGenerator generator,
        params MigrationOperation[] operations
    ) =>
        string.Concat(
            generator.Generate(operations, model: null).Select(command => command.CommandText)
        );

    private static CreateTableOperation CreateWidgetsTable()
    {
        var operation = new CreateTableOperation { Name = "widgets", Schema = "unit_db" };
        operation.Columns.Add(
            new AddColumnOperation
            {
                Name = "id",
                Table = operation.Name,
                Schema = operation.Schema,
                ClrType = typeof(int),
                ColumnType = "int",
                IsNullable = false,
            }
        );
        operation.Columns.Add(
            new AddColumnOperation
            {
                Name = "name",
                Table = operation.Name,
                Schema = operation.Schema,
                ClrType = typeof(string),
                ColumnType = "varchar(64)",
                IsNullable = false,
            }
        );
        operation.PrimaryKey = new AddPrimaryKeyOperation
        {
            Name = "PK_widgets",
            Table = operation.Name,
            Schema = operation.Schema,
            Columns = ["id"],
        };
        return operation;
    }

    private static AddColumnOperation CreateAddColumnOperation() =>
        new()
        {
            Name = "name",
            Table = "widgets",
            Schema = "unit_db",
            ClrType = typeof(string),
            ColumnType = "varchar(64)",
        };

    private static AlterColumnOperation CreateAlterColumnOperation() =>
        new()
        {
            Name = "name",
            Table = "widgets",
            Schema = "unit_db",
            ClrType = typeof(string),
            ColumnType = "varchar(128)",
            OldColumn = new AddColumnOperation
            {
                Name = "name",
                Table = "widgets",
                Schema = "unit_db",
                ClrType = typeof(string),
                ColumnType = "varchar(64)",
            },
        };

    private static DropColumnOperation CreateDropColumnOperation() =>
        new()
        {
            Name = "name",
            Table = "widgets",
            Schema = "unit_db",
        };

    private static RenameTableOperation CreateRenameTableOperation() =>
        new()
        {
            Name = "widgets",
            Schema = "unit_db",
            NewName = "widgets_renamed",
            NewSchema = "unit_db",
        };

    private static RenameColumnOperation CreateRenameColumnOperation() =>
        new()
        {
            Name = "name",
            Table = "widgets",
            Schema = "unit_db",
            NewName = "display_name",
        };

    private static CreateIndexOperation CreateIndexOperation() =>
        new()
        {
            Name = "IX_widgets_name",
            Table = "widgets",
            Schema = "unit_db",
            Columns = ["name"],
        };

    private static DropIndexOperation CreateDropIndexOperation() =>
        new()
        {
            Name = "IX_widgets_name",
            Table = "widgets",
            Schema = "unit_db",
        };

    private static AddPrimaryKeyOperation CreateAddPrimaryKeyOperation() =>
        new()
        {
            Name = "PK_widgets",
            Table = "widgets",
            Schema = "unit_db",
            Columns = ["id"],
        };

    private static DropPrimaryKeyOperation CreateDropPrimaryKeyOperation() =>
        new()
        {
            Name = "PK_widgets",
            Table = "widgets",
            Schema = "unit_db",
        };

    private static AddForeignKeyOperation CreateForeignKeyOperation() =>
        new()
        {
            Name = "FK_widgets_parent",
            Table = "widgets",
            Schema = "unit_db",
            Columns = ["parent_id"],
            PrincipalTable = "parents",
            PrincipalSchema = "unit_db",
            PrincipalColumns = ["id"],
        };

    private static UnitContext CreateContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnitContext>();
        optionsBuilder.UseStarRocks("Server=127.0.0.1;Port=9030;User ID=root");
        return new UnitContext(optionsBuilder.Options);
    }

    private static TableShapeContext CreateTableShapeContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<TableShapeContext>();
        optionsBuilder.UseStarRocks("Server=127.0.0.1;Port=9030;User ID=root");
        return new TableShapeContext(optionsBuilder.Options);
    }

    private static IMigrationsCodeGenerator SelectCSharpMigrationsGenerator()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkDesignTimeServices();
        new DotRocksDesignTimeServices().ConfigureDesignTimeServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IMigrationsCodeGeneratorSelector>().Select("C#");
    }

    private sealed class UnitContext(DbContextOptions<UnitContext> options) : DbContext(options)
    {
        public DbSet<UnitWidget> Widgets => Set<UnitWidget>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder
                .Entity<UnitWidget>()
                .ToTable("widgets", "unit_db")
                .HasKey(widget => widget.Id);
            modelBuilder.Entity<UnitWidget>().HasStarRocksPrimaryKey("Id");
            modelBuilder.Entity<UnitWidget>().Property(widget => widget.Id).ValueGeneratedNever();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "EF Core uses this entity type through DbSet metadata."
    )]
    private sealed class UnitWidget
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class TableShapeContext(DbContextOptions<TableShapeContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TableShapeWidget>(entity =>
            {
                entity.ToTable("table_shape_widgets", "unit_db");
                entity.HasKey(widget => widget.Id);
                entity.Property(widget => widget.Id).ValueGeneratedNever().HasColumnName("id");
                entity.HasStarRocksPrimaryKey("id");
                entity.HasStarRocksHashDistribution(4, "id");
                entity.HasStarRocksReplicationNum(2);
            });
        }
    }

    private sealed class RandomShapeContext(DbContextOptions<RandomShapeContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TableShapeWidget>(entity =>
            {
                entity.ToTable("random_shape_widgets", "unit_db");
                entity.HasKey(widget => widget.Id);
                entity.Property(widget => widget.Id).ValueGeneratedNever().HasColumnName("id");
                entity.HasStarRocksPrimaryKey("id");
                entity.HasStarRocksRandomDistribution(3);
                entity.HasStarRocksSortKey("id");
                entity.HasStarRocksProperty("compression", "LZ4");
            });
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1812:Avoid uninstantiated internal classes",
        Justification = "EF Core uses this entity type through DbContext model metadata."
    )]
    private sealed class TableShapeWidget
    {
        public int Id { get; set; }
    }
}
