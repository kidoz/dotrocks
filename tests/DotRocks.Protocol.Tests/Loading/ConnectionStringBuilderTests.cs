using System.Diagnostics;
using DotRocks.Data;
using DotRocks.Data.Loading;
using DotRocks.Data.Protocol.Handshake;
using Xunit;

namespace DotRocks.Protocol.Tests.Loading;

public sealed class ConnectionStringBuilderTests
{
    [Fact]
    public void TimerOptions_RejectUnsupportedDurationsBeforeOpening()
    {
        using var connection = new DotRocksConnection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            connection.ConnectionString = "Connection Timeout=4294968"
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            connection.ConnectionString = "Connection Idle Timeout=4294968"
        );
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
        connection.ConnectionString = "Connection Timeout=4294967";
        var builder = new DotRocksConnectionStringBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConnectionTimeout = 4294968);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConnectionIdleTimeout = 4294968);
    }

    [Theory]
    [InlineData("Server=::1", "http://[::1]:8030/")]
    [InlineData(
        "Server=::1;Stream Load Endpoint=https://example.test:8443",
        "https://example.test:8443/"
    )]
    public void Ipv6Server_ParsesWithoutBreakingStreamLoadDefault(string value, string endpoint)
    {
        Assert.Equal(
            endpoint,
            DotRocksConnectionOptions.Parse(value).StreamLoadEndpoint.AbsoluteUri
        );
    }

    [Theory]
    [InlineData("Ssl Mode=Disabled;SslMode=Required")]
    [InlineData("SSL REVOCATION CHECK=Online;revocation=Offline")]
    [InlineData("HOST=a;data source=b")]
    [InlineData("Server=a;Host=b")]
    [InlineData("Password=private-one;Pwd=private-two")]
    [InlineData("Connection Timeout=1;Timeout=2")]
    public void ConflictingAliases_AreRejectedWithoutEchoingValues(string value)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            DotRocksConnectionOptions.Parse(value)
        );
        Assert.DoesNotContain("private-", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TlsKeywords_DifferingOnlyByCaseUseTheLastValue()
    {
        var options = DotRocksConnectionOptions.Parse(
            "Ssl Mode=Disabled;SSL MODE=Required;Ssl Revocation Check=Offline;SSL REVOCATION CHECK=Online"
        );
        Assert.Equal(DotRocksSslMode.Required, options.SslMode);
        Assert.Equal(
            System.Security.Cryptography.X509Certificates.X509RevocationMode.Online,
            options.SslRevocationMode
        );
    }

    [Fact]
    public void SslMode_DefaultsToPreferredAcrossConstructionAndParsing()
    {
        Assert.Equal(DotRocksSslMode.Preferred, DotRocksConnectionOptions.Default.SslMode);
        Assert.Equal(
            DotRocksSslMode.Preferred,
            DotRocksConnectionOptions.Parse(null as string).SslMode
        );
        Assert.Equal(
            DotRocksSslMode.Preferred,
            DotRocksConnectionOptions.Parse("Server=h").SslMode
        );
        Assert.Equal(DotRocksSslMode.Preferred, new DotRocksConnectionStringBuilder().SslMode);

        var builder = new DotRocksConnectionStringBuilder("Server=h");
        Assert.Equal(DotRocksSslMode.Preferred, builder.SslMode);
        builder.SslMode = DotRocksSslMode.Required;
        builder.Remove("Ssl Mode");
        Assert.Equal(DotRocksSslMode.Preferred, builder.SslMode);
        Assert.Equal(DotRocksSslMode.Preferred, DotRocksConnectionOptions.Parse(builder).SslMode);
        Assert.Equal(
            DotRocksSslMode.Preferred,
            DotRocksConnectionOptions.Parse(builder.ConnectionString).SslMode
        );
    }

    [Fact]
    public void StreamLoadEndpoint_QueryAndFragment_AreRedactedFromDiagnosticStrings()
    {
        const string connectionString =
            "Server=h;Password=secret;Stream Load Endpoint=https://load.example.com:8443/?token=querysecret#fragmentsecret";
        var options = DotRocksConnectionOptions.Parse(connectionString);
        using var connection = new DotRocksConnection(connectionString);
        using var source = new DotRocksDataSource(connectionString);
        var builder = new DotRocksConnectionStringBuilder(connectionString);

        foreach (
            string diagnostic in new[]
            {
                options.ToString(),
                options.ToSanitizedString(),
                options.ToRedactedConnectionString(),
                connection.ConnectionString,
                source.ConnectionString,
                builder.ToString(),
            }
        )
        {
            Assert.DoesNotContain("querysecret", diagnostic, StringComparison.Ordinal);
            Assert.DoesNotContain("fragmentsecret", diagnostic, StringComparison.Ordinal);
            Assert.Contains("https://load.example.com:8443/", diagnostic, StringComparison.Ordinal);
        }

        Assert.Equal(
            "?token=querysecret",
            DotRocksConnectionOptions.Parse(options.ConnectionString).StreamLoadEndpoint.Query
        );
        Assert.Equal("#fragmentsecret", options.StreamLoadEndpoint.Fragment);
    }

    [Fact]
    public void StreamLoadRedirectOrigins_RoundTripsAndDefaultsToEmpty()
    {
        Assert.Empty(new DotRocksConnectionStringBuilder().StreamLoadRedirectOrigins);
        Assert.Empty(DotRocksConnectionOptions.Default.StreamLoadRedirectOrigins);
        var builder = new DotRocksConnectionStringBuilder
        {
            StreamLoadRedirectOrigins = "https://be1.example.com:8040,https://be2.example.com:8040",
        };

        DotRocksConnectionOptions options = builder.BuildOptions();
        DotRocksConnectionOptions reparsed = DotRocksConnectionOptions.Parse(
            options.ConnectionString
        );
        Assert.Equal(options.StreamLoadRedirectOrigins, reparsed.StreamLoadRedirectOrigins);
        Assert.Equal(2, reparsed.StreamLoadRedirectOrigins.Length);
        Assert.Equal(
            "https://be1.example.com:8040/",
            reparsed.StreamLoadRedirectOrigins[0].AbsoluteUri
        );
    }

    [Theory]
    [InlineData("https://user:secret@be.example.com")]
    [InlineData("https://be.example.com/path")]
    [InlineData("https://be.example.com/?token=secret")]
    [InlineData("https://be.example.com/#secret")]
    [InlineData("https://be.example.com,")]
    [InlineData("*.example.com")]
    [InlineData("https://*.example.com")]
    [InlineData("ftp://be.example.com")]
    public void StreamLoadRedirectOrigins_InvalidOrigin_RejectsWithoutDisclosure(string origins)
    {
        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            DotRocksConnectionOptions.Parse("StreamLoadRedirectOrigins=" + origins)
        );
        Assert.DoesNotContain(origins, exception.Message, StringComparison.Ordinal);
        var builder = new DotRocksConnectionStringBuilder();
        Assert.Throws<ArgumentException>(() => builder.StreamLoadRedirectOrigins = origins);
    }

    [Fact]
    public void PoolKey_ToString_RedactsPassword()
    {
        DotRocksConnectionPoolKey key = DotRocksConnectionOptions
            .Parse("Server=h;User ID=alice;Password=topsecret;Database=db")
            .CreatePoolKey();

        string text = key.ToString();

        Assert.DoesNotContain("topsecret", text, StringComparison.Ordinal);
        Assert.Contains("Password = ***", text, StringComparison.Ordinal);
        // Equality must still use the real password (pool identity is unaffected by redaction).
        Assert.Equal(
            key,
            DotRocksConnectionOptions
                .Parse("Server=h;User ID=alice;Password=topsecret;Database=db")
                .CreatePoolKey()
        );
    }

    [Fact]
    public void Connection_ConnectionStringGetter_OmitsPassword()
    {
        using var connection = new DotRocksConnection(
            "Server=h;User ID=alice;Password=topsecret;Database=db"
        );

        // The ADO ConnectionString getter follows PersistSecurityInfo=false: the password is
        // omitted entirely (not even masked), so logging or echoing it cannot leak the secret.
        string roundTripped = connection.ConnectionString;

        Assert.DoesNotContain("topsecret", roundTripped, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", roundTripped, StringComparison.OrdinalIgnoreCase);
        // Non-secret settings survive the round trip so the getter stays useful for diagnostics.
        Assert.Contains("alice", roundTripped, StringComparison.Ordinal);
        Assert.Contains("db", roundTripped, StringComparison.Ordinal);
    }

    [Fact]
    public void CanonicalConnectionString_ReflectsCopiedOptionsAndPreservesQuoting()
    {
        var original = DotRocksConnectionOptions.Parse(
            "Server=host;Password=old-secret;Database=original;Ssl Mode=Required"
        );
        var copy = original with
        {
            Password = "new;secret",
            Database = "warehouse;Ssl Mode=Disabled",
        };

        var parsed = DotRocksConnectionOptions.Parse(copy.ConnectionString);
        Assert.Equal(copy.Database, parsed.Database);
        Assert.Equal(copy.Password, parsed.Password);
        Assert.Equal(DotRocksSslMode.Required, parsed.SslMode);
        Assert.DoesNotContain(
            "secret",
            copy.ToRedactedConnectionString(),
            StringComparison.Ordinal
        );
        Assert.Equal(
            "original",
            DotRocksConnectionOptions.Parse(original.ConnectionString).Database
        );
    }

    [Fact]
    public void ConnectionOptions_ToString_RedactsPasswordAndConnectionString()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=h;User ID=alice;Password=topsecret;Database=db"
        );

        // The default record ToString would print Password and the cleartext ConnectionString;
        // the override must redact so neither leaks through interpolation, logging, or a debugger.
        string text = options.ToString();

        Assert.DoesNotContain("topsecret", text, StringComparison.Ordinal);
        Assert.Contains("Password=***", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ToString_RedactsPassword()
    {
        var builder = new DotRocksConnectionStringBuilder(
            "Host=starrocks.local;Port=9031;User=alice;Password=secret;Database=warehouse;Timeout=7"
        );

        string sanitized = builder.ToString();

        Assert.DoesNotContain("secret", sanitized, StringComparison.Ordinal);
        Assert.Contains("Password=***", sanitized, StringComparison.Ordinal);
        Assert.Equal("starrocks.local", builder.Server);
        Assert.Equal(9031, builder.Port);
        Assert.Equal("alice", builder.UserId);
        Assert.Equal("warehouse", builder.Database);
        Assert.Equal(7, builder.ConnectionTimeout);
        Assert.False(builder.Pooling);
        Assert.Equal(0, builder.MinimumPoolSize);
        Assert.Equal(100, builder.MaximumPoolSize);
        Assert.Equal(300, builder.ConnectionIdleTimeout);
        Assert.Equal(DotRocksSslMode.Preferred, builder.SslMode);
        Assert.False(builder.TrustServerCertificate);
        Assert.False(builder.AllowInsecureStreamLoad);
        Assert.Equal("http://starrocks.local:8030/", builder.StreamLoadEndpoint);
        Assert.Contains(
            "Stream Load Endpoint=http://starrocks.local:8030/",
            builder.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void ToString_RedactsPasswordAliasAndConnectionDebugSurfaceHasNoSecretDisplay()
    {
        const string secret = "debug-secret-value";
        var builder = new DotRocksConnectionStringBuilder(
            "Host=starrocks.local;User=alice;Pwd=" + secret
        );
        using var connection = new DotRocksConnection(builder.ConnectionString);

        Assert.Contains("Password=***", builder.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, builder.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, connection.ToString(), StringComparison.Ordinal);
        Assert.Null(
            Attribute.GetCustomAttribute(
                typeof(DotRocksConnection),
                typeof(DebuggerDisplayAttribute)
            )
        );
        Assert.Null(
            Attribute.GetCustomAttribute(
                typeof(DotRocksConnectionStringBuilder),
                typeof(DebuggerDisplayAttribute)
            )
        );
    }

    [Fact]
    public void PoolingOptions_ParseAliases()
    {
        var builder = new DotRocksConnectionStringBuilder(
            "Pooling=true;Min Pool Size=1;Max Pool Size=2;Idle Timeout=3"
        );

        Assert.True(builder.Pooling);
        Assert.Equal(1, builder.MinimumPoolSize);
        Assert.Equal(2, builder.MaximumPoolSize);
        Assert.Equal(3, builder.ConnectionIdleTimeout);
        Assert.Contains("Pooling=True", builder.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidPort_Throws()
    {
        var builder = new DotRocksConnectionStringBuilder();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Port = 0);
    }

    [Fact]
    public void InvalidPoolSizes_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new DotRocksConnectionStringBuilder(
                "Minimum Pool Size=2;Maximum Pool Size=1"
            ).BuildOptions()
        );
    }

    [Fact]
    public void InvalidPoolPropertyValues_Throw()
    {
        var builder = new DotRocksConnectionStringBuilder();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.MinimumPoolSize = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaximumPoolSize = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ConnectionIdleTimeout = 0);
        // The setter mirrors the parse-time cap so an oversized value fails immediately (like Port),
        // not later during Open/parse.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.MaximumPoolSize = DotRocksConnectionOptions.MaximumAllowedPoolSize + 1
        );
        builder.MaximumPoolSize = DotRocksConnectionOptions.MaximumAllowedPoolSize;
        Assert.Equal(DotRocksConnectionOptions.MaximumAllowedPoolSize, builder.MaximumPoolSize);
    }

    [Theory]
    [InlineData("Ssl Mode=3")]
    [InlineData("Ssl Mode=99")]
    [InlineData("Ssl Mode=-1")]
    public void UndefinedNumericSslMode_FailsClosed(string sslModeSetting)
    {
        // An undefined numeric enum value (e.g. copied from another driver's numbering) parses via
        // Enum.TryParse but names no defined member. It must throw rather than silently resolving to
        // an undefined mode that falls back to plaintext — security config fails closed.
        Assert.Throws<ArgumentException>(() =>
            _ = DotRocksConnectionOptions.Parse("Server=h;User ID=alice;" + sslModeSetting)
        );
    }

    [Fact]
    public void UndefinedTypedSslMode_FailsClosed()
    {
        // The typed setter rejects an undefined value (cast from an arbitrary int) up front.
        var builder = new DotRocksConnectionStringBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SslMode = (DotRocksSslMode)99);

        // And if an undefined boxed enum is injected past the typed setter (raw indexer), building
        // the options must still fail closed rather than resolving to an undefined mode that the
        // TLS switch treats as plaintext.
        builder["Ssl Mode"] = (DotRocksSslMode)99;
        Assert.Throws<ArgumentException>(() => _ = builder.BuildOptions());
    }

    [Theory]
    [InlineData("Server=h;User ID=alice;Ssl Mdoe=Required", "ssl mdoe")]
    [InlineData("Server=h;User ID=alice;Trust Server Certifcate=true", "trust server certifcate")]
    [InlineData("Server=h;User ID=alice;Application Name=app", "application name")]
    public void UnknownKeyword_FailsClosed(string connectionString, string reportedKeyword)
    {
        // A keyword the parser does not resolve was previously ignored and its option fell back
        // to the default. For a misspelled security keyword ("Ssl Mdoe=Required") that fails
        // open: Ssl Mode silently becomes Preferred with plaintext fallback. Unknown keywords
        // must fail explicitly instead.
        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            _ = DotRocksConnectionOptions.Parse(connectionString)
        );

        Assert.Contains("is not supported", exception.Message, StringComparison.Ordinal);
        Assert.Contains(reportedKeyword, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownKeyword_FailsAtConnectionConstruction()
    {
        Assert.Throws<ArgumentException>(() =>
            _ = new DotRocksConnection("Server=h;User ID=alice;Ssl Mdoe=Required")
        );
    }

    [Fact]
    public void MaximumPoolSize_AboveCap_Throws()
    {
        // An oversized Maximum Pool Size would let a single pool open an effectively unbounded
        // number of sockets/file descriptors; it is bounded to resist resource-exhaustion.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = DotRocksConnectionOptions.Parse(
                "Server=h;User ID=alice;Maximum Pool Size="
                    + (DotRocksConnectionOptions.MaximumAllowedPoolSize + 1).ToString(
                        System.Globalization.CultureInfo.InvariantCulture
                    )
            )
        );

        // The cap itself remains accepted.
        DotRocksConnectionOptions atCap = DotRocksConnectionOptions.Parse(
            "Server=h;User ID=alice;Maximum Pool Size="
                + DotRocksConnectionOptions.MaximumAllowedPoolSize.ToString(
                    System.Globalization.CultureInfo.InvariantCulture
                )
        );
        Assert.Equal(DotRocksConnectionOptions.MaximumAllowedPoolSize, atCap.MaximumPoolSize);
    }

    [Fact]
    public void TlsOptions_ParseAliases()
    {
        var builder = new DotRocksConnectionStringBuilder(
            "SSL Mode=Required;TrustServerCertificate=true"
        );

        Assert.Equal(DotRocksSslMode.Required, builder.SslMode);
        Assert.True(builder.TrustServerCertificate);
        Assert.Contains("Ssl Mode=Required", builder.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            "Trust Server Certificate=True",
            builder.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void SslRevocationCheck_DefaultsToOfflineAndParsesAliases()
    {
        var defaults = new DotRocksConnectionStringBuilder();
        Assert.Equal(
            System.Security.Cryptography.X509Certificates.X509RevocationMode.Offline,
            defaults.SslRevocationCheck
        );

        var builder = new DotRocksConnectionStringBuilder("SSL Revocation Check=Online");
        Assert.Equal(
            System.Security.Cryptography.X509Certificates.X509RevocationMode.Online,
            builder.SslRevocationCheck
        );
        Assert.Equal(
            System.Security.Cryptography.X509Certificates.X509RevocationMode.Online,
            builder.BuildOptions().SslRevocationMode
        );
    }

    [Fact]
    public void ConnectionRetries_DefaultsAndParses()
    {
        var defaults = new DotRocksConnectionStringBuilder();
        Assert.Equal(0, defaults.ConnectionRetries);

        var builder = new DotRocksConnectionStringBuilder(
            "Connection Retries=3;Connection Retry Delay=75"
        );
        Assert.Equal(3, builder.ConnectionRetries);
        Assert.Equal(3, builder.BuildOptions().MaxConnectionRetries);
        Assert.Equal(TimeSpan.FromMilliseconds(75), builder.BuildOptions().ConnectionRetryDelay);
    }

    [Fact]
    public void ConnectionLifetime_DefaultsParsesAliasesAndRoundTrips()
    {
        var defaults = new DotRocksConnectionStringBuilder();
        Assert.Equal(0, defaults.ConnectionLifetime);
        Assert.Equal(TimeSpan.Zero, defaults.BuildOptions().ConnectionLifetime);

        var builder = new DotRocksConnectionStringBuilder("Lifetime=120");
        Assert.Equal(120, builder.ConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(120), builder.BuildOptions().ConnectionLifetime);

        DotRocksConnectionOptions roundTripped = DotRocksConnectionOptions.Parse(
            builder.BuildOptions().ConnectionString
        );
        Assert.Equal(TimeSpan.FromSeconds(120), roundTripped.ConnectionLifetime);
    }

    [Fact]
    public void NegativeConnectionLifetime_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new DotRocksConnectionStringBuilder("Connection Lifetime=-1").BuildOptions()
        );
    }

    [Fact]
    public void TrustServerCertificateWithSslDisabled_Throws()
    {
        // Trusting a certificate is meaningless when TLS is disabled; it must be rejected.
        Assert.Throws<ArgumentException>(() =>
            _ = new DotRocksConnectionStringBuilder(
                "Ssl Mode=Disabled;Trust Server Certificate=true"
            ).BuildOptions()
        );
    }

    [Fact]
    public void TrustServerCertificateWithPreferredSsl_Throws()
    {
        // Under Preferred the trust flag would be a silent no-op on plaintext fallback, so bypassing
        // certificate validation must commit to TLS via Ssl Mode=Required.
        Assert.Throws<ArgumentException>(() =>
            _ = new DotRocksConnectionStringBuilder(
                "Ssl Mode=Preferred;Trust Server Certificate=true"
            ).BuildOptions()
        );
    }

    [Fact]
    public void StreamLoadEndpoint_ParsesAliases()
    {
        var builder = new DotRocksConnectionStringBuilder(
            "Host=starrocks.local;Http Endpoint=https://load.starrocks.local:8443;AllowInsecureStreamLoad=true"
        );

        Assert.Equal("https://load.starrocks.local:8443/", builder.StreamLoadEndpoint);
        Assert.True(builder.AllowInsecureStreamLoad);
        Assert.Contains(
            "Stream Load Endpoint=https://load.starrocks.local:8443/",
            builder.ToString(),
            StringComparison.Ordinal
        );
        Assert.Contains(
            "Allow Insecure Stream Load=True",
            builder.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void StreamLoadEndpoint_DefaultFollowsServerUntilExplicitEndpointConfigured()
    {
        var builder = new DotRocksConnectionStringBuilder();

        Assert.Equal("http://127.0.0.1:8030/", builder.StreamLoadEndpoint);

        builder.Server = "fe.starrocks.local";

        Assert.Equal("http://fe.starrocks.local:8030/", builder.StreamLoadEndpoint);

        builder.StreamLoadEndpoint = "https://load.starrocks.local:8443";
        builder.Server = "other-fe.starrocks.local";

        Assert.Equal("https://load.starrocks.local:8443/", builder.StreamLoadEndpoint);
    }

    [Fact]
    public void Parse_StreamLoadEndpointAliases_RoundTripThroughCanonicalConnectionString()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Host=starrocks.local;Http Endpoint=https://load.starrocks.local:8443;AllowInsecureStreamLoad=true"
        );

        DotRocksConnectionOptions reparsed = DotRocksConnectionOptions.Parse(
            options.ConnectionString
        );

        Assert.Equal(new Uri("https://load.starrocks.local:8443/"), options.StreamLoadEndpoint);
        Assert.True(options.AllowInsecureStreamLoad);
        Assert.Equal(options.StreamLoadEndpoint, reparsed.StreamLoadEndpoint);
        Assert.Equal(options.AllowInsecureStreamLoad, reparsed.AllowInsecureStreamLoad);
        Assert.Contains(
            "Stream Load Endpoint=https://load.starrocks.local:8443/",
            options.ConnectionString,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "Allow Insecure Stream Load=True",
            options.ConnectionString,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("ftp://starrocks.local:8030")]
    [InlineData("http://alice@starrocks.local:8030")]
    // DotRocks builds the API paths itself, so a path on the endpoint would be silently dropped.
    [InlineData("http://starrocks.local:8030/starrocks")]
    [InlineData("https://starrocks.local:8443/api")]
    public void InvalidStreamLoadEndpoint_Throws(string endpoint)
    {
        var builder = new DotRocksConnectionStringBuilder();

        Assert.Throws<ArgumentException>(() => builder.StreamLoadEndpoint = endpoint);
    }

    [Theory]
    [InlineData("ftp://starrocks.local:8030")]
    [InlineData("http://alice@starrocks.local:8030")]
    [InlineData("http://starrocks.local:8030/starrocks")]
    [InlineData("https://starrocks.local:8443/api")]
    public void Parse_InvalidStreamLoadEndpoint_Throws(string endpoint)
    {
        Assert.Throws<ArgumentException>(() =>
            DotRocksConnectionOptions.Parse($"Stream Load Endpoint={endpoint}")
        );
    }

    [Theory]
    [InlineData("http://starrocks.local:8030")]
    [InlineData("http://starrocks.local:8030/")]
    // A query is forwarded with every request; only the path is built by DotRocks.
    [InlineData("http://starrocks.local:8030/?token=querysecret")]
    public void Parse_StreamLoadEndpointAsOrigin_IsAccepted(string endpoint)
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            $"Stream Load Endpoint={endpoint}"
        );

        Assert.Equal(new Uri(endpoint), options.StreamLoadEndpoint);
    }

    [Fact]
    public void Parse_NoCompatibilityLevel_IsNull()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse("Server=h;User ID=a");

        Assert.Null(options.ServerCompatibilityLevel);
    }

    [Theory]
    [InlineData("Server=h;User ID=a;Server Compatibility Level=4.0")]
    [InlineData("Server=h;User ID=a;ServerCompatibilityLevel=4.0")]
    [InlineData("Server=h;User ID=a;Compatibility Level=4.0")]
    public void Parse_CompatibilityLevel_AcceptsCanonicalAndAliases(string connectionString)
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);

        Assert.Equal(DotRocksServerVersion.ForStarRocks(4, 0, 0), options.ServerCompatibilityLevel);
    }

    [Fact]
    public void Parse_InvalidCompatibilityLevel_Throws()
    {
        ArgumentException exception = Assert.Throws<ArgumentException>(() =>
            DotRocksConnectionOptions.Parse("Server=h;User ID=a;Server Compatibility Level=four")
        );

        Assert.Contains("Server Compatibility Level", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_CompatibilityLevel_RoundTripsThroughCanonicalString()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=h;User ID=a;Server Compatibility Level=3.5.4"
        );

        DotRocksConnectionOptions reparsed = DotRocksConnectionOptions.Parse(
            options.ConnectionString
        );

        Assert.Equal(
            DotRocksServerVersion.ForStarRocks(3, 5, 4),
            reparsed.ServerCompatibilityLevel
        );
    }

    [Fact]
    public void PoolKey_DiffersByCompatibilityLevel()
    {
        DotRocksConnectionPoolKey withOverride = DotRocksConnectionOptions
            .Parse("Server=h;User ID=a;Server Compatibility Level=4.0")
            .CreatePoolKey();
        DotRocksConnectionPoolKey withoutOverride = DotRocksConnectionOptions
            .Parse("Server=h;User ID=a")
            .CreatePoolKey();

        Assert.NotEqual(withoutOverride, withOverride);
        Assert.Contains("(auto)", withoutOverride.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            withOverride,
            DotRocksConnectionOptions
                .Parse("Server=h;User ID=a;Server Compatibility Level=4.0")
                .CreatePoolKey()
        );
    }

    // The canonical string must reparse to the exact same values: serialization delegates quoting
    // to DbConnectionStringBuilder, which is also the parser. A hand-rolled escape (the old "\;")
    // is not a DbConnectionStringBuilder construct and reparsed as separate keywords.
    [Theory]
    [InlineData("pass;word")]
    [InlineData("pass\"word")]
    [InlineData("pass'word")]
    [InlineData("pass=word")]
    [InlineData(" pass word ")]
    [InlineData("x;Ssl Mode=Disabled")]
    public void CanonicalConnectionString_RoundTripsSpecialCharacterValues(string password)
    {
        var builder = new System.Data.Common.DbConnectionStringBuilder
        {
            ["Server"] = "h",
            ["User ID"] = "alice",
            ["Password"] = password,
        };
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(builder);

        DotRocksConnectionOptions reparsed = DotRocksConnectionOptions.Parse(
            options.ConnectionString
        );

        Assert.Equal(password, reparsed.Password);
        Assert.Equal(options.CreatePoolKey(), reparsed.CreatePoolKey());
    }

    [Fact]
    public void CanonicalConnectionString_ValueWithEmbeddedKeywords_DoesNotInjectOptions()
    {
        // A value smuggling ";Ssl Mode=Disabled" must survive the serialize/reparse cycle as a
        // single value; splitting it would inject keywords (here: a silent TLS downgrade).
        var builder = new System.Data.Common.DbConnectionStringBuilder
        {
            ["Server"] = "h",
            ["User ID"] = "alice",
            ["Database"] = "x;Ssl Mode=Disabled",
        };
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(builder);

        DotRocksConnectionOptions reparsed = DotRocksConnectionOptions.Parse(
            options.ConnectionString
        );

        Assert.Equal("x;Ssl Mode=Disabled", reparsed.Database);
        Assert.Equal(DotRocksSslMode.Preferred, reparsed.SslMode);
    }
}
