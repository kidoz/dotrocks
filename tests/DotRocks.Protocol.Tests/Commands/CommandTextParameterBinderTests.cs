using System.Data;
using System.Data.Common;
using DotRocks.Data;
using DotRocks.Data.Protocol.Commands;
using Xunit;

namespace DotRocks.Protocol.Tests.Commands;

public sealed class CommandTextParameterBinderTests
{
    [Fact]
    public void Bind_NegativeNumbersPreserveSubtraction()
    {
        using var command = new DotRocksCommand();
        foreach (object number in new object[] { -2, -2L, -2m, -2f, -2d, (Int128)(-2) })
        {
            command.Parameters.Clear();
            Add(command, "n", number);
            Assert.Equal(
                "SELECT 5- -2, 6 - -2, - -2, 7",
                CommandTextParameterBinder.Bind("SELECT 5-@n, 6 - @n, -@n, 7", command.Parameters)
            );
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void LineComment_EndsBeforeNextToken(string newline)
    {
        using var command = new DotRocksCommand();
        Add(command, "p", 7);
        string prefix = "-- note" + newline;
        Assert.Equal(
            prefix + "SELECT 7",
            CommandTextParameterBinder.Bind(prefix + "SELECT @p", command.Parameters)
        );
        Assert.True(SqlStatementClassifier.IsSessionMutating(prefix + "SET query_timeout=10"));
        Assert.True(
            CommandTextParameterBinder.ContainsStatementSeparator(
                "SELECT 1; " + prefix + "SELECT 2"
            )
        );
        Assert.Equal(
            2,
            CommandTextParameterBinder.SplitStatements("SELECT 1 " + prefix + "; SELECT 2").Count
        );
    }

    [Fact]
    public void Bind_ReplacesNamedParameters()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id, @name" };
        Add(command, "@id", 42);
        Add(command, "name", "O'Reilly");

        string sql = CommandTextParameterBinder.Bind(command.CommandText, command.Parameters);

        Assert.Equal("SELECT 42, 'O''Reilly'", sql);
    }

    [Fact]
    public void Bind_ReplacesRepeatedParameters()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @value + @value" };
        Add(command, "value", 5);

        string sql = CommandTextParameterBinder.Bind(command.CommandText, command.Parameters);

        Assert.Equal("SELECT 5 + 5", sql);
    }

    [Fact]
    public void Bind_DoesNotReplaceInsideStringsCommentsOrQuotedIdentifiers()
    {
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT '@value', `@value`, @value -- @value\n/* @value */",
        };
        Add(command, "value", 7);

        string sql = CommandTextParameterBinder.Bind(command.CommandText, command.Parameters);

        Assert.Equal("SELECT '@value', `@value`, 7 -- @value\n/* @value */", sql);
    }

    [Theory]
    [InlineData("SELECT \"a\\\"b\", @p", "SELECT \"a\\\"b\", 7")]
    [InlineData("SELECT \"a\\\\\", @p", "SELECT \"a\\\\\", 7")]
    [InlineData("SELECT \"a\"\"b @p\", @p", "SELECT \"a\"\"b @p\", 7")]
    [InlineData("SELECT `a``b @p`, @p", "SELECT `a``b @p`, 7")]
    public void Bind_RespectsDoubleQuotedEscapes(string sql, string expected)
    {
        using var command = new DotRocksCommand();
        Add(command, "p", 7);
        Assert.Equal(expected, CommandTextParameterBinder.Bind(sql, command.Parameters));
        Assert.Equal(
            expected,
            CommandTextParameterBinder.BindPrepared(
                CommandTextParameterBinder.Prepare(sql, command.Parameters),
                command.Parameters
            )
        );
    }

    [Fact]
    public void Bind_DoesNotSubstituteInsideEscapedDoubleQuotedLiteral()
    {
        using var command = new DotRocksCommand();
        Add(command, "p", "\" OR TRUE -- ");
        Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Bind("SELECT \"a\\\"b @p\"", command.Parameters)
        );
    }

    [Fact]
    public void Bind_RejectsMissingParameters()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @missing" };
        Add(command, "other", 1);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );

        Assert.Contains("@missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Bind_RejectsUnusedParameters()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1" };
        Add(command, "unused", 1);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );

        Assert.Contains("@unused", exception.Message, StringComparison.Ordinal);
    }

    // StarRocks executes every ';'-separated statement of one query while DotRocks reads back a
    // single result, so a second statement must be refused before anything reaches the wire. A ';'
    // is a separator unless only whitespace and complete comments follow it, which is exactly what
    // StarRocks skips before end of input.
    [Theory]
    [InlineData("SELECT @p; USE other")]
    [InlineData("SELECT @p;SET query_timeout = 1")]
    [InlineData("INSERT INTO t VALUES (@p); EXECUTE AS alice WITH NO REVERT")]
    [InlineData("SELECT @p;;")]
    [InlineData("SELECT @p;\u00a0USE other")]
    [InlineData("SELECT @p; #\nUSE other")]
    [InlineData("-- ;\n# ;\nSELECT @p")]
    [InlineData("SELECT @p # ; USE other")]
    [InlineData("SELECT @p; /* trivia */ USE other")]
    [InlineData("SELECT @p; /* unterminated")]
    [InlineData("-- ; in a comment\nSELECT @p; USE other")]
    [InlineData("/* ; */ SELECT @p; USE other")]
    [InlineData("SELECT 'a;b', @p; USE other")]
    [InlineData("SELECT `a;b`, \"c;d\", @p; USE other")]
    public void Bind_RejectsMultipleStatements(string sql)
    {
        using var command = new DotRocksCommand();
        Add(command, "p", 7);

        NotSupportedException bindException = Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(sql, command.Parameters)
        );
        NotSupportedException prepareException = Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Prepare(sql, command.Parameters)
        );

        Assert.Contains("Multi-statement", bindException.Message, StringComparison.Ordinal);
        Assert.Contains("Multi-statement", prepareException.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT @p", "SELECT 7")]
    [InlineData("SELECT @p;", "SELECT 7;")]
    [InlineData("SELECT @p ; \r\n\t", "SELECT 7 ; \r\n\t")]
    [InlineData("SELECT @p;\u00a0\u3000", "SELECT 7;\u00a0\u3000")]
    [InlineData("SELECT @p; -- trailing comment", "SELECT 7; -- trailing comment")]
    [InlineData("SELECT @p; /* trivia */ -- USE other", "SELECT 7; /* trivia */ -- USE other")]
    [InlineData(
        "SELECT @p;\n/* trailing\ncomment */\n-- last line",
        "SELECT 7;\n/* trailing\ncomment */\n-- last line"
    )]
    [InlineData("INSERT INTO t VALUES ('a;b', @p);", "INSERT INTO t VALUES ('a;b', 7);")]
    [InlineData("SELECT `a;b`, \"c;d\", @p", "SELECT `a;b`, \"c;d\", 7")]
    [InlineData("SELECT @p -- a;b", "SELECT 7 -- a;b")]
    [InlineData("SELECT @p /* a;b */", "SELECT 7 /* a;b */")]
    [InlineData("/* ; */ SELECT @p", "/* ; */ SELECT 7")]
    [InlineData("-- ;\n# note\nSELECT @p", "-- ;\n# note\nSELECT 7")]
    public void Bind_AllowsASingleStatement(string sql, string expected)
    {
        using var command = new DotRocksCommand();
        Add(command, "p", 7);

        Assert.Equal(expected, CommandTextParameterBinder.Bind(sql, command.Parameters));
        Assert.Equal(
            expected,
            CommandTextParameterBinder.BindPrepared(
                CommandTextParameterBinder.Prepare(sql, command.Parameters),
                command.Parameters
            )
        );
    }

    [Fact]
    public void Bind_RejectsMultipleStatementsForParameterlessCommands()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1; USE other" };

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    // StarRocks does not treat '#' as a comment (MySQL does). Its lexer discards the character and
    // parses what follows as SQL, so the binder must keep scanning there: a placeholder after '#'
    // is still a placeholder, and a ';' after '#' still separates statements.
    [Fact]
    public void Bind_SubstitutesParametersAfterHashSign()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @p # note @p" };
        Add(command, "p", 7);

        Assert.Equal(
            "SELECT 7 # note 7",
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_ReportsParametersAfterHashSignAsMissing()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1 # @missing" };
        Add(command, "p", 7);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );

        Assert.Contains("@missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Bind_RejectsStatementSeparatorAfterHashSign()
    {
        // StarRocks runs this as "SELECT 1" followed by "USE other".
        using var command = new DotRocksCommand { CommandText = "SELECT 1 #; USE other" };

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Theory]
    [InlineData("CREATE TABLE a (id INT)", new[] { "CREATE TABLE a (id INT)" })]
    [InlineData("CREATE TABLE a (id INT);", new[] { "CREATE TABLE a (id INT)" })]
    [InlineData(
        "DROP TABLE a;\nCREATE TABLE b (id INT);\n-- done\n/* note */",
        new[] { "DROP TABLE a", "CREATE TABLE b (id INT)" }
    )]
    [InlineData("/* setup */; CREATE TABLE b (id INT);;", new[] { "CREATE TABLE b (id INT)" })]
    [InlineData(
        "INSERT INTO t VALUES ('a;b'); UPDATE t SET c = ';' WHERE x = \"a;b\"",
        new[] { "INSERT INTO t VALUES ('a;b')", "UPDATE t SET c = ';' WHERE x = \"a;b\"" }
    )]
    [InlineData(
        "-- ; note\nCREATE TABLE b (id INT)",
        new[] { "-- ; note\nCREATE TABLE b (id INT)" }
    )]
    [InlineData(
        "CREATE TABLE b (id INT) #; DROP TABLE c",
        new[] { "CREATE TABLE b (id INT) #", "DROP TABLE c" }
    )]
    [InlineData(";;", new string[0])]
    public void SplitStatements_SplitsAtTopLevelSeparators(string sql, string[] expected) =>
        Assert.Equal(expected, CommandTextParameterBinder.SplitStatements(sql));

    [Fact]
    public void Bind_LeavesHashSignInsideStringsAndCommentsAlone()
    {
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT '#;', '#', '#', '# @p' -- # @p\n, @p",
        };
        Add(command, "p", 7);

        Assert.Equal(
            "SELECT '#;', '#', '#', '# @p' -- # @p\n, 7",
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_RejectsDuplicateParameterNames()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id" };
        Add(command, "@id", 1);
        Add(command, "id", 2);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );

        Assert.Contains("@id", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Bind_RejectsUnsupportedDirections()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id" };
        command.Parameters.Add(
            new DotRocksParameter
            {
                ParameterName = "id",
                Value = 1,
                Direction = ParameterDirection.Output,
            }
        );

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_RejectsUnsupportedPositionalPlaceholders()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT ?" };
        Add(command, "value", 1);

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_RejectsInvalidParameterNames()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @1" };
        Add(command, "1", 1);

        Assert.Throws<ArgumentException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_RejectsUnsupportedParameterValues()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @value" };
        Add(command, "value", new object());

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Bind_LeavesServerVariablesUntouched()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @@version, @value" };
        Add(command, "value", 1);

        string sql = CommandTextParameterBinder.Bind(command.CommandText, command.Parameters);

        Assert.Equal("SELECT @@version, 1", sql);
    }

    [Fact]
    public void Prepare_ValidatesNamedParameterShapeWithoutFormattingValues()
    {
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT @id, '@ignored', `@ignored`, @@version -- @ignored",
        };
        Add(command, "id", new object());

        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(
            command.CommandText,
            command.Parameters
        );

        Assert.Equal(command.CommandText, prepared.CommandText);
        Assert.Equal(["id"], prepared.ParameterNames);
        Assert.True(prepared.HasPlaceholders);
    }

    [Fact]
    public void Prepare_WithNoParameters_LeavesAtNamesAsWritten()
    {
        using var command = new DotRocksCommand { CommandText = "SET @tenant = 7" };

        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(
            command.CommandText,
            command.Parameters
        );

        // With nothing to bind, "@name" is a StarRocks session variable, exactly as it is for a
        // command that was never prepared. Demanding a parameter for it made Prepare() change
        // what the command means.
        Assert.Equal("SET @tenant = 7", prepared.CommandText);
        Assert.Empty(prepared.ParameterNames);
        Assert.False(prepared.HasPlaceholders);
        Assert.Equal(
            "SET @tenant = 7",
            CommandTextParameterBinder.BindPrepared(prepared, command.Parameters)
        );
    }

    [Fact]
    public void Prepare_RejectsAMissingParameterWhenOthersAreProvided()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id, @missing" };
        Add(command, "id", 1);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Prepare(command.CommandText, command.Parameters)
        );

        Assert.Contains("@missing", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT ?")]
    [InlineData("SELECT 1; SELECT ?")]
    [InlineData("SET @tenant = 7; SELECT ?")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test command text comes from inline test data, not user input."
    )]
    public void Bind_WithoutParameters_RejectsAPositionalPlaceholder(string sql)
    {
        using var command = new DotRocksCommand { CommandText = sql };

        // The text protocol cannot bind a "?", and StarRocks evaluates a bare one as NULL, so a
        // forgotten parameter would otherwise fail without an error.
        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Bind(command.CommandText, command.Parameters)
        );
    }

    [Theory]
    [InlineData("SELECT '?'")]
    [InlineData("SELECT \"?\"")]
    [InlineData("SELECT `a?b`")]
    [InlineData("SELECT 1 -- ?")]
    [InlineData("SELECT 1 /* ? */")]
    [InlineData("SELECT * FROM t WHERE a = 'is it?' AND b = @rank")]
    [InlineData("SELECT @@version, @rank")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test command text comes from inline test data, not user input."
    )]
    public void Bind_WithoutParameters_SendsTextWithNoPlaceholderAsWritten(string sql)
    {
        using var command = new DotRocksCommand { CommandText = sql };

        Assert.Equal(sql, CommandTextParameterBinder.Bind(command.CommandText, command.Parameters));
    }

    [Fact]
    public void Prepare_RejectsUnusedParameters()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1" };
        Add(command, "unused", 1);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.Prepare(command.CommandText, command.Parameters)
        );

        Assert.Contains("@unused", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prepare_RejectsUnsupportedDirections()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id" };
        command.Parameters.Add(
            new DotRocksParameter
            {
                ParameterName = "id",
                Value = 1,
                Direction = ParameterDirection.ReturnValue,
            }
        );

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Prepare(command.CommandText, command.Parameters)
        );
    }

    [Fact]
    public void Prepare_RejectsPositionalPlaceholders()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT ?" };

        Assert.Throws<NotSupportedException>(() =>
            CommandTextParameterBinder.Prepare(command.CommandText, command.Parameters)
        );
    }

    [Theory]
    [InlineData("SELECT @id, @name", "@id", 42, "name", "O'Reilly")]
    [InlineData("SELECT @value + @value FROM t", "value", 5, null, null)]
    [InlineData(
        "SELECT @id /* @ignored */, '@ignored', `@ignored`, @@version WHERE x = @id",
        "id",
        7,
        null,
        null
    )]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test command text comes from inline test data, not user input."
    )]
    public void BindPrepared_MatchesBind(
        string sql,
        string firstName,
        object firstValue,
        string? secondName,
        object? secondValue
    )
    {
        using var command = new DotRocksCommand { CommandText = sql };
        Add(command, firstName, firstValue);
        if (secondName is not null)
        {
            Add(command, secondName, secondValue);
        }

        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(sql, command.Parameters);
        string bound = CommandTextParameterBinder.Bind(sql, command.Parameters);
        string boundPrepared = CommandTextParameterBinder.BindPrepared(
            prepared,
            command.Parameters
        );

        Assert.Equal(bound, boundPrepared);
    }

    [Fact]
    public void BindPrepared_RejectsMissingParameterAtBindTime()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id" };
        Add(command, "id", 1);
        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(
            command.CommandText,
            command.Parameters
        );

        using var rebound = new DotRocksCommand { CommandText = "SELECT @id" };
        Add(rebound, "other", 2);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.BindPrepared(prepared, rebound.Parameters)
        );
        Assert.Contains("@id", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindPrepared_WithClearedParameters_ThrowsInsteadOfEmittingRawPlaceholder()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id" };
        Add(command, "id", 1);
        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(
            command.CommandText,
            command.Parameters
        );
        command.Parameters.Clear();

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            CommandTextParameterBinder.BindPrepared(prepared, command.Parameters)
        );
        Assert.Contains("@id", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindPrepared_WithNoPlaceholdersAndNoParameters_ReturnsCommandText()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1" };
        PreparedCommandText prepared = CommandTextParameterBinder.Prepare(
            command.CommandText,
            command.Parameters
        );

        Assert.Equal(
            "SELECT 1",
            CommandTextParameterBinder.BindPrepared(prepared, command.Parameters)
        );
    }

    private static void Add(DbCommand command, string name, object? value)
    {
        command.Parameters.Add(new DotRocksParameter { ParameterName = name, Value = value });
    }
}
