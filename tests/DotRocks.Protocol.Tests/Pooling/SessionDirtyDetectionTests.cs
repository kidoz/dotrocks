using DotRocks.Data.Protocol.Commands;
using Xunit;

namespace DotRocks.Protocol.Tests.Pooling;

public sealed class SessionDirtyDetectionTests
{
    [Theory]
    [InlineData("USE analytics")]
    [InlineData("use analytics")]
    [InlineData("  USE analytics")]
    [InlineData("\n\tUSE analytics")]
    [InlineData("SET SESSION query_timeout = 30")]
    [InlineData("set names utf8")]
    [InlineData("SET @marker = 1")]
    [InlineData("-- pick a database\nUSE analytics")]
    [InlineData("/* block */ USE analytics")]
    [InlineData("/* multi\nline */SET names utf8")]
    // User-variable assignment via ":=" mutates session state without a leading SET/USE keyword;
    // it must be flagged so the connection is retired instead of leaking the variable to the next
    // lease of a pooled connection.
    [InlineData("SELECT @tenant := 7")]
    [InlineData("SELECT @tenant := ?")]
    [InlineData("select @x:=@x+1 from t")]
    [InlineData("START TRANSACTION")]
    [InlineData(" /* transaction */ begin work")]
    [InlineData("-- done\nCOMMIT AND CHAIN")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVEPOINT tenant")]
    [InlineData("RELEASE SAVEPOINT tenant")]
    [InlineData("XA START 'tenant'")]
    [InlineData("/*! START TRANSACTION */")]
    [InlineData("EXECUTE AS alice WITH NO REVERT")]
    [InlineData("/* identity */ execute as alice with no revert")]
    [InlineData("PREPARE statement FROM 'SELECT 1'")]
    [InlineData("-- statement\nprepare statement from 'SELECT 1'")]
    [InlineData("DEALLOCATE PREPARE statement")]
    [InlineData("/* statement */ deallocate prepare statement")]
    [InlineData("CREATE TEMPORARY TABLE t (id INT)")]
    [InlineData("/* table */ create /* comment */ temporary table t (id int)")]
    [InlineData("DROP TEMPORARY TABLE t")]
    [InlineData("drop -- comment\ntemporary table t")]
    // Only the leading statement is classified, so a statement separator flags the text as a
    // whole rather than letting a session mutation hide behind a harmless first statement.
    [InlineData("SELECT 1; USE analytics")]
    [InlineData("INSERT INTO t VALUES (1); SET names utf8")]
    [InlineData("-- lead\nSELECT 1; EXECUTE AS alice WITH NO REVERT")]
    // StarRocks discards '#', backslash, control characters, and non-BMP characters instead of
    // reporting them, and unlike MySQL '#' is not a comment there: "#USE analytics" runs USE.
    [InlineData("#USE analytics")]
    [InlineData("## USE analytics")]
    [InlineData("\\USE analytics")]
    [InlineData("\u0001USE analytics")]
    [InlineData("\U0001F600USE analytics")]
    [InlineData("# -- note\nUSE analytics")]
    [InlineData("/* note */#SET names utf8")]
    [InlineData("SELECT 1 #; USE analytics")]
    public void IsSessionMutatingStatement_FlagsUseAndSet(string commandText) =>
        Assert.True(SqlStatementClassifier.IsSessionMutating(commandText));

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("INSERT INTO t (id) VALUES (1)")]
    [InlineData("UPDATE t SET value = 1 WHERE id = 1")]
    [InlineData("SELECT * FROM users WHERE name = 'SET'")]
    [InlineData("SELECT * FROM settings")]
    [InlineData("DELETE FROM t WHERE id = 1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- USE analytics")]
    [InlineData("SELECT execute_count, prepare FROM t")]
    [InlineData("CREATE TABLE temporary_data (id INT)")]
    [InlineData("DROP TABLE temporary_data")]
    [InlineData("SELECT 1;")]
    [InlineData("SELECT 1; -- trailing comment")]
    [InlineData("SELECT 1;\n/* trailing comment */")]
    [InlineData("INSERT INTO t (name) VALUES ('a;b')")]
    [InlineData("SELECT 1 # note")]
    [InlineData("SELECT '#'")]
    [InlineData("# comment\nSET names utf8")]
    public void IsSessionMutatingStatement_AllowsNonSessionStatements(string commandText) =>
        Assert.False(SqlStatementClassifier.IsSessionMutating(commandText));
}
