using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotRocks.FlightSql;
using Grpc.Core;
using Xunit;

namespace DotRocks.FlightSql.Tests;

public sealed class FlightSqlSecurityTests
{
    [Fact]
    public void Options_ToString_RedactsPassword()
    {
        var options = new DotRocksFlightSqlOptions(
            new Uri("grpc+tls://starrocks.internal:9408"),
            "app",
            "top-secret"
        );

        string text = options.ToString();

        Assert.DoesNotContain("top-secret", text, StringComparison.Ordinal);
        Assert.Contains("Password=<redacted>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_ToString_RedactsEndpointUserInformationBeforeValidation()
    {
        var options = new DotRocksFlightSqlOptions(
            new Uri("grpc+tls://endpoint-user:endpoint-secret@starrocks.internal:9408"),
            "app",
            "option-secret"
        );

        string text = options.ToString();

        Assert.DoesNotContain("endpoint-user", text, StringComparison.Ordinal);
        Assert.DoesNotContain("endpoint-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("option-secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public void BasicAuthorization_UsesUtf8Credentials()
    {
        string header = FlightSqlConnection.CreateBasicAuthorizationValue("üser", "päss");
        string encoded = header["Basic ".Length..];

        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));

        Assert.Equal("üser:päss", decoded);
    }

    [Fact]
    public void HttpHandler_UsesOfflineCertificateRevocationChecks()
    {
        using SocketsHttpHandler handler = FlightSqlConnection.CreateHttpHandler();

        Assert.Equal(X509RevocationMode.Offline, handler.SslOptions.CertificateRevocationCheckMode);
    }

    [Fact]
    public void DataSource_RejectsColonInUserName()
    {
        var options = new DotRocksFlightSqlOptions(
            new Uri("grpc+tls://starrocks.internal:9408"),
            "invalid:user",
            "password"
        );

        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            new DotRocksFlightSqlDataSource(options)
        );

        Assert.DoesNotContain("password", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\u2028")] // line separator
    [InlineData("\u202E")] // right-to-left override
    [InlineData("\u200B")] // zero-width space
    public void Sanitize_RpcDetail_StripsLineSeparatorsAndBidiControls(string character)
    {
        var original = new RpcException(
            new Status(StatusCode.Internal, "before" + character + "after")
        );

        RpcException sanitized = Assert.IsType<RpcException>(FlightSqlErrors.Sanitize(original));

        Assert.Equal("before after", sanitized.Data["DotRocks.ServerMessage"]);
        Assert.Equal("The Flight SQL operation failed.", sanitized.Status.Detail);
    }

    [Fact]
    public void Sanitize_RpcDetail_TruncatesWithoutSplittingASurrogatePair()
    {
        // The bound of 4096 characters falls between the two halves of the emoji.
        string detail = new string('a', 4095) + "😀tail";
        var original = new RpcException(new Status(StatusCode.Internal, detail));

        RpcException sanitized = Assert.IsType<RpcException>(FlightSqlErrors.Sanitize(original));

        string bounded = Assert.IsType<string>(sanitized.Data["DotRocks.ServerMessage"]);
        Assert.Equal(4095, bounded.Length);
        Assert.Equal(new string('a', 4095), bounded);
    }
}
