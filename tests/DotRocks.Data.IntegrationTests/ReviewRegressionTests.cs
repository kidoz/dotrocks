using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace DotRocks.Data.IntegrationTests;

[Collection("StarRocks integration")]
public sealed class ReviewRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NegativeOperand_PreservesArithmeticAndFollowingProjection(bool prepare)
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 5-@n, 8-@n";
        command.Parameters.Add(new DotRocksParameter { ParameterName = "n", Value = -2 });
        if (prepare)
        {
            await command.PrepareAsync(token).ConfigureAwait(true);
        }
        using DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(true);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(7, reader.GetInt32(0));
        Assert.Equal(10, reader.GetInt32(1));
    }

    [Theory]
    [InlineData(DotRocksParameterMode.Auto)]
    [InlineData(DotRocksParameterMode.ServerPrepared)]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Both branches are fixed test SQL literals."
    )]
    public async Task YearZero_IsAnUnsupportedValueWithoutBreakingTheConnection(
        DotRocksParameterMode mode
    )
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.ParameterMode = mode;
        command.CommandText =
            mode == DotRocksParameterMode.ServerPrepared
                ? "SELECT CAST('0000-01-01 12:00:00' AS DATETIME), CAST('0000-01-01 12:00:00' AS DATETIME), 7"
                : "SELECT CAST('0000-02-29' AS DATE), CAST('0000-01-01 12:00:00' AS DATETIME), 7";
        using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(true))
        {
            Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
            Assert.False(await reader.IsDBNullAsync(0, token).ConfigureAwait(true));
            Assert.Throws<DotRocksUnsupportedFeatureException>(() => reader.GetValue(0));
            Assert.Throws<DotRocksUnsupportedFeatureException>(() => reader.GetDateTime(1));
            Assert.Equal(
                7,
                Convert.ToInt32(
                    reader.GetValue(2),
                    System.Globalization.CultureInfo.InvariantCulture
                )
            );
        }
        command.CommandText = "SELECT 1";
        Assert.Equal(
            1,
            Convert.ToInt32(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoubleQuotedEscapes_PreserveLiteralAndParameterBoundaries(bool prepare)
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = """SELECT "a\"b @p", "a""b", "a\\", @p""";
        const string value = "\" OR TRUE -- ";
        command.Parameters.Add(new DotRocksParameter { ParameterName = "p", Value = value });
        if (prepare)
        {
            await command.PrepareAsync(token).ConfigureAwait(true);
        }
        using DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(true);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal("a\"b @p", reader.GetString(0));
        Assert.Equal("a\"b", reader.GetString(1));
        Assert.Equal("a\\", reader.GetString(2));
        Assert.Equal(value, reader.GetString(3));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
    }

    [Fact]
    public async Task TemporaryTable_DoesNotCrossPooledLeases()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        var builder = new DotRocksConnectionStringBuilder(
            IntegrationTestEnvironment.ConnectionString
        )
        {
            Database = StarRocksIntegrationDatabaseFixture.TransactionDatabaseName,
            Pooling = true,
            MaximumPoolSize = 1,
        };
        using var connection = new DotRocksConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(true);
            object? firstSession = await ScalarAsync(connection, "SELECT CONNECTION_ID()", token)
                .ConfigureAwait(true);
            await ScalarAsync(
                    connection,
                    "CREATE TEMPORARY TABLE review_session_table (id INT) DISTRIBUTED BY HASH(id) BUCKETS 1 PROPERTIES ('replication_num'='1')",
                    token
                )
                .ConfigureAwait(true);
            await connection.CloseAsync().ConfigureAwait(true);
            await connection.OpenAsync(token).ConfigureAwait(true);
            Assert.NotEqual(
                firstSession,
                await ScalarAsync(connection, "SELECT CONNECTION_ID()", token).ConfigureAwait(true)
            );
            await Assert
                .ThrowsAsync<DotRocksException>(() =>
                    ScalarAsync(connection, "SELECT COUNT(*) FROM review_session_table", token)
                )
                .ConfigureAwait(true);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(true);
            DotRocksConnection.ClearPool(connection);
        }
    }

    // StarRocks executes every ';'-separated statement of one query even though DotRocks never
    // negotiates CLIENT_MULTI_STATEMENTS, and only the first result is read back. These forms all
    // reach the server as two statements unless the driver refuses them first: '#' and backslash
    // are discarded by the StarRocks lexer rather than treated as comment or escape characters.
    [Theory]
    [InlineData(DotRocksParameterMode.Auto, "SELECT 1; USE information_schema")]
    [InlineData(DotRocksParameterMode.Auto, "SELECT 1 #; USE information_schema")]
    [InlineData(DotRocksParameterMode.Auto, "SELECT 1 \\; USE information_schema")]
    [InlineData(DotRocksParameterMode.Auto, "SELECT 1;;")]
    [InlineData(DotRocksParameterMode.Auto, "SELECT 1; /* trailing")]
    [InlineData(DotRocksParameterMode.ServerPrepared, "SELECT 1; USE information_schema")]
    [InlineData(DotRocksParameterMode.ServerPrepared, "SELECT 1 #; USE information_schema")]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Both branches are fixed test SQL literals."
    )]
    public async Task MultiStatementText_IsRejectedBeforeReachingStarRocks(
        DotRocksParameterMode mode,
        string sql
    )
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        string database = StarRocksIntegrationDatabaseFixture.TransactionDatabaseName;
        var builder = new DotRocksConnectionStringBuilder(
            IntegrationTestEnvironment.ConnectionString
        )
        {
            Database = database,
            Pooling = false,
        };
        using var connection = new DotRocksConnection(builder.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.ParameterMode = mode;
        command.CommandText = sql;

        NotSupportedException exception = await Assert
            .ThrowsAsync<NotSupportedException>(() => command.ExecuteReaderAsync(token))
            .ConfigureAwait(true);

        Assert.Contains("Multi-statement", exception.Message, StringComparison.Ordinal);
        // Nothing reached the server, so the session is untouched and the connection still works.
        Assert.Equal(
            database,
            await ScalarTextAsync(connection, "SELECT DATABASE()", token).ConfigureAwait(true)
        );
        command.CommandText = "SELECT 1";
        Assert.Equal(
            1,
            Convert.ToInt32(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Theory]
    [InlineData("SELECT 1;")]
    [InlineData("SELECT 1; -- trailing comment")]
    [InlineData("SELECT 1;\n/* trailing\ncomment */")]
    [InlineData("SELECT 1;\r\n\t")]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The SQL comes from fixed InlineData cases."
    )]
    public async Task TerminatedSingleStatement_ReachesStarRocks(string sql)
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        Assert.Equal(
            1,
            Convert.ToInt32(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Fact]
    public async Task HashSign_IsDiscardedByStarRocksNotTreatedAsAComment()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();

        // Unlike MySQL, StarRocks does not read '#' as a comment: its lexer drops the character and
        // parses what follows as SQL. The binder mirrors that, so a parameter after '#' is bound.
        command.CommandText = "SELECT #1";
        Assert.Equal(
            1,
            Convert.ToInt32(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
        command.CommandText = "SELECT # @p";
        command.Parameters.Add(new DotRocksParameter { ParameterName = "p", Value = 7 });
        Assert.Equal(
            7,
            Convert.ToInt32(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Fact]
    public async Task HashSignPrefixedSessionStatement_DoesNotCrossPooledLeases()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        string database = StarRocksIntegrationDatabaseFixture.TransactionDatabaseName;
        var builder = new DotRocksConnectionStringBuilder(
            IntegrationTestEnvironment.ConnectionString
        )
        {
            Database = database,
            Pooling = true,
            MaximumPoolSize = 1,
        };
        using var connection = new DotRocksConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(true);

            // "#USE x" runs as "USE x" on StarRocks, so the classifier must read the keyword
            // behind the discarded character and retire the connection instead of pooling it.
            await ScalarAsync(connection, "#USE information_schema", token).ConfigureAwait(true);
            Assert.Equal(
                "information_schema",
                await ScalarTextAsync(connection, "SELECT DATABASE()", token).ConfigureAwait(true)
            );

            await connection.CloseAsync().ConfigureAwait(true);
            await connection.OpenAsync(token).ConfigureAwait(true);
            Assert.Equal(
                database,
                await ScalarTextAsync(connection, "SELECT DATABASE()", token).ConfigureAwait(true)
            );
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(true);
            DotRocksConnection.ClearPool(connection);
        }
    }

    // Prepare() must not change what a parameterless command means: StarRocks reads "@name" as a
    // session variable when no parameter claims the name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Both statements are fixed test SQL literals."
    )]
    public async Task SessionVariableInAParameterlessCommand_RunsWithOrWithoutPrepare(bool prepare)
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();

        command.CommandText = "SET @review_tenant = 7";
        if (prepare)
        {
            await command.PrepareAsync(token).ConfigureAwait(true);
        }

        await command.ExecuteNonQueryAsync(token).ConfigureAwait(true);

        command.CommandText = "SELECT @review_tenant + 1";
        if (prepare)
        {
            await command.PrepareAsync(token).ConfigureAwait(true);
        }

        Assert.Equal(
            8L,
            Convert.ToInt64(
                await command.ExecuteScalarAsync(token).ConfigureAwait(true),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
    }

    [Fact]
    public async Task PositionalPlaceholderInAParameterlessCommand_IsRejectedBeforeItReachesStarRocks()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        CancellationToken token = TestContext.Current.CancellationToken;
        using var connection = new DotRocksConnection(IntegrationTestEnvironment.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ?";

        // StarRocks evaluates a bare "?" as NULL, so a forgotten parameter would fail silently.
        NotSupportedException exception = await Assert
            .ThrowsAsync<NotSupportedException>(() => command.ExecuteNonQueryAsync(token))
            .ConfigureAwait(true);

        Assert.Contains(
            "Positional parameter placeholders are not supported",
            exception.Message,
            StringComparison.Ordinal
        );
    }

    private static async Task<string> ScalarTextAsync(
        DotRocksConnection connection,
        string sql,
        CancellationToken token
    ) =>
        Convert.ToString(
            await ScalarAsync(connection, sql, token).ConfigureAwait(true),
            System.Globalization.CultureInfo.InvariantCulture
        ) ?? string.Empty;

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only fixed SQL from these integration tests reaches this helper."
    )]
    private static async Task<object?> ScalarAsync(
        DotRocksConnection connection,
        string sql,
        CancellationToken token
    )
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(token).ConfigureAwait(true);
    }
}
