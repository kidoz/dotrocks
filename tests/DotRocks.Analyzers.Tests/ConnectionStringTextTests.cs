using DotRocks.Analyzers.Infrastructure;
using Xunit;

namespace DotRocks.Analyzers.Tests;

public sealed class ConnectionStringTextTests
{
    // Every form the driver's DbConnectionStringBuilder accepts for the password entry.
    [Theory]
    [InlineData("Password=secret", "secret")]
    [InlineData("Pwd=secret", "secret")]
    [InlineData("password=SECRET", "SECRET")]
    [InlineData("Password = secret", "secret")]
    [InlineData("\tPWD\t=\tsecret ", "secret")]
    [InlineData("Password=\"secret\"", "secret")]
    [InlineData("Password='secret'", "secret")]
    [InlineData("Password=\"a;b\"", "a;b")]
    [InlineData("Password=\"\"\"hello\"\"\"", "\"hello\"")]
    [InlineData("Password='''hello'''", "'hello'")]
    [InlineData("Password=' s e c '", " s e c ")]
    [InlineData("Server=x;Database=y=password=;Password=secret;Port=9030", "secret")]
    [InlineData("Password=;Pwd=secret", "secret")]
    [InlineData("Password=old;Password=", "")]
    [InlineData("Password=", "")]
    [InlineData("Password= ", "")]
    [InlineData("Password=\"\"", "")]
    public void TryGetPassword_ReturnsTheValueAsTheDriverSeesIt(
        string connectionString,
        string expected
    )
    {
        Assert.True(ConnectionStringText.TryGetPassword(connectionString, out string password));

        Assert.Equal(expected, password);
    }

    [Theory]
    [InlineData("Database=Password=notsecret")]
    [InlineData("PasswordX=secret")]
    [InlineData("User Password=secret")]
    [InlineData("Server=x;User ID=root")]
    public void TryGetPassword_IgnoresEntriesThatAreNotThePasswordKeyword(
        string connectionString
    ) => Assert.False(ConnectionStringText.TryGetPassword(connectionString, out _));

    [Theory]
    [InlineData("Password=")]
    [InlineData("Password= ")]
    [InlineData("Password=\"\"")]
    [InlineData("Password=\"  \"")]
    public void HasNonWhitespace_IsFalseForAnEmptyPassword(string connectionString)
    {
        Assert.True(ConnectionStringText.TryGetPassword(connectionString, out string password));

        Assert.False(ConnectionStringText.HasNonWhitespace(password));
    }

    [Theory]
    [InlineData("Stream Load Endpoint=http://127.0.0.1:8030", "http://127.0.0.1:8030", 21)]
    [InlineData("Http Endpoint = \"http://127.0.0.1:8030\"", "http://127.0.0.1:8030", 17)]
    [InlineData("StreamLoadEndpoint='http://h/p;x=1'", "http://h/p;x=1", 20)]
    [InlineData("Stream Load URL = http://127.0.0.1:8030", "http://127.0.0.1:8030", 18)]
    [InlineData(
        "Stream Load Endpoint=https://old;Http Endpoint=http://127.0.0.1:8030",
        "http://127.0.0.1:8030",
        47
    )]
    public void TryGetStreamLoadEndpoint_LocatesTheValueInsideTheText(
        string connectionString,
        string expectedValue,
        int expectedIndex
    )
    {
        ArgumentNullException.ThrowIfNull(connectionString);

        Assert.True(
            ConnectionStringText.TryGetStreamLoadEndpoint(
                connectionString,
                out ConnectionStringEntry entry
            )
        );

        Assert.Equal(ConnectionStringText.StreamLoadEndpointKeyword, entry.Keyword);
        Assert.Equal(expectedValue, entry.Value);
        Assert.Equal(expectedIndex, entry.ValueIndex);
        Assert.Equal(
            expectedValue,
            connectionString.Substring(entry.ValueIndex, entry.Value.Length)
        );
    }

    [Theory]
    [InlineData("Password=secret;Stream Load Endpoint=http://127.0.0.1:8030")]
    [InlineData("Pwd=secret;Http Endpoint=HTTP://127.0.0.1:8030")]
    [InlineData("Password = \"secret\";Stream Load Endpoint = \"http://127.0.0.1:8030\"")]
    // The password entry counts even when it is empty; that has always been reported.
    [InlineData("Password=;Stream Load Endpoint=http://127.0.0.1:8030")]
    public void IsInsecureStreamLoadConnectionString_RequiresHttpEndpointAndPasswordEntry(
        string connectionString
    ) => Assert.True(ConnectionStringText.IsInsecureStreamLoadConnectionString(connectionString));

    [Theory]
    [InlineData("Password=secret;Stream Load Endpoint=https://127.0.0.1:8030")]
    [InlineData("Password=http://not-the-endpoint;Stream Load Endpoint=https://127.0.0.1:8030")]
    [InlineData("User ID=root;Stream Load Endpoint=http://127.0.0.1:8030")]
    // The old substring match reported this: the text sits in the value of another keyword.
    [InlineData("User ID=root;Database=stream load endpoint=http://127.0.0.1:8030")]
    public void IsInsecureStreamLoadConnectionString_IsFalseWithoutTheCombination(
        string connectionString
    ) => Assert.False(ConnectionStringText.IsInsecureStreamLoadConnectionString(connectionString));

    [Theory]
    [InlineData("password", ConnectionStringText.PasswordKeyword)]
    [InlineData(" PWD ", ConnectionStringText.PasswordKeyword)]
    [InlineData("Stream Load URL", ConnectionStringText.StreamLoadEndpointKeyword)]
    [InlineData("http endpoint", ConnectionStringText.StreamLoadEndpointKeyword)]
    public void TryResolveKeyword_MapsEveryAcceptedSpelling(string spelling, string canonical)
    {
        Assert.True(ConnectionStringText.TryResolveKeyword(spelling, out string resolved));

        Assert.Equal(canonical, resolved);
    }

    [Theory]
    [InlineData("Server")]
    [InlineData("")]
    [InlineData("PasswordHash")]
    public void TryResolveKeyword_RejectsUnknownKeywords(string spelling) =>
        Assert.False(ConnectionStringText.TryResolveKeyword(spelling, out _));
}
