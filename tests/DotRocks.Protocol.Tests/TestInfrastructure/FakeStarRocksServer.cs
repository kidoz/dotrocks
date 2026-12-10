using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotRocks.Data.Authentication;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Handshake;
using DotRocks.Data.Protocol.Serialization;
using Xunit;

namespace DotRocks.Protocol.Tests.TestInfrastructure;

/// <summary>
/// A scripted in-process StarRocks server. Each expected inbound connection is served by the
/// handler at the matching index, and any unexpected connection fails the test loudly. Compose
/// handlers from the static connection scripts below and the payloads in
/// <see cref="StarRocksPacketFactory"/>.
/// </summary>
internal sealed class FakeStarRocksServer : IDisposable
{
    /// <summary>The user name the fake server authenticates.</summary>
    public const string UserName = "alice";

    /// <summary>
    /// The password carried by <see cref="ConnectionString"/>; tests assert it never leaks into
    /// exceptions or public connection-string surfaces.
    /// </summary>
    public const string Secret = "fake-server-secret";

    /// <summary>Upper bound on a deliberate mid-result stall, so teardown cannot hang.</summary>
    private static readonly TimeSpan StallGracePeriod = TimeSpan.FromSeconds(30);

    private readonly TcpListener _listener;
    private readonly Func<NetworkStream, Task>[] _handlers;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _acceptLoop;
    private int _connectionCount;

    private FakeStarRocksServer(TcpListener listener, Func<NetworkStream, Task>[] handlers)
    {
        _listener = listener;
        _handlers = handlers;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>A plaintext connection string targeting this server with the fake credentials.</summary>
    public string ConnectionString =>
        $"Server=127.0.0.1;Port={Port};User ID={UserName};Password={Secret};Connection Timeout=5;Ssl Mode=Disabled";

    public static FakeStarRocksServer Start(params Func<NetworkStream, Task>[] handlers)
    {
        var listener = new TcpListener(IPAddress.Loopback, port: 0);
        listener.Start();
        return new FakeStarRocksServer(listener, handlers);
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _listener.Stop();
        try
        {
            _acceptLoop.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }

        _cancellation.Dispose();
    }

    /// <summary>
    /// Sends the greeting, reads the client handshake response without verifying it, and replies
    /// OK, leaving the connection authenticated and idle.
    /// </summary>
    public static async Task CompleteAuthenticationAsync(NetworkStream stream)
    {
        var writer = new PacketWriter(stream);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Handshake(MySqlNativePassword.PluginName),
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        var reader = new PacketReader(stream);
        reader.ResetSequence(writer.SequenceId);
        _ = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        writer.ResetSequence(reader.SequenceId);
        await writer
            .WritePayloadAsync(StarRocksPacketFactory.Ok(), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Sends the greeting and verifies the client's mysql_native_password scramble against
    /// <see cref="Secret"/>, replying OK only when the user name and scramble match.
    /// </summary>
    public static async Task CompleteAuthenticationVerifyingScrambleAsync(NetworkStream stream)
    {
        var writer = new PacketWriter(stream);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Handshake(MySqlNativePassword.PluginName),
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        var reader = new PacketReader(stream);
        reader.ResetSequence(writer.SequenceId);
        byte[] response = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        writer.ResetSequence(reader.SequenceId);
        byte[] reply = AuthResponseMatchesSecret(response)
            ? StarRocksPacketFactory.Ok()
            : StarRocksPacketFactory.Error("Access denied");
        await writer
            .WritePayloadAsync(reply, TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
    }

    /// <summary>Reads one command packet, replies OK, and returns the command's SQL text.</summary>
    public static async Task<string> ReadCommandAndReplyOkAsync(NetworkStream stream)
    {
        (string commandText, PacketWriter writer) = await ReadCommandAsync(stream)
            .ConfigureAwait(true);
        await writer
            .WritePayloadAsync(StarRocksPacketFactory.Ok(), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        return commandText;
    }

    /// <summary>
    /// Reads one command packet and answers it the way StarRocks answers multi-statement text
    /// whose first statement returns no rows: an OK packet carrying SERVER_MORE_RESULTS_EXISTS
    /// followed by the second statement's own OK packet.
    /// </summary>
    public static async Task<string> ReadCommandAndReplyOkWithMoreResultsAsync(NetworkStream stream)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string commandText, PacketWriter writer) = await ReadCommandAsync(stream)
            .ConfigureAwait(true);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Ok(statusFlags: StarRocksPacketFactory.MoreResultsStatus),
                ct
            )
            .ConfigureAwait(true);
        await writer.WritePayloadAsync(StarRocksPacketFactory.Ok(), ct).ConfigureAwait(true);
        return commandText;
    }

    /// <summary>Reads one command packet and returns its SQL text with a writer positioned for the reply.</summary>
    private static async Task<(string CommandText, PacketWriter Writer)> ReadCommandAsync(
        NetworkStream stream
    )
    {
        var reader = new PacketReader(stream);
        reader.ResetSequence(0);
        byte[] payload = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        var writer = new PacketWriter(stream);
        writer.ResetSequence(reader.SequenceId);

        // COM_QUERY payload is a 0x03 command byte followed by the SQL text.
        return (Encoding.UTF8.GetString(payload.AsSpan(1)), writer);
    }

    /// <summary>
    /// Reads one command packet, replies with an ERR packet, and returns the command's SQL text.
    /// </summary>
    public static async Task<string> ReadCommandAndReplyErrorAsync(NetworkStream stream)
    {
        (string commandText, PacketWriter writer) = await ReadCommandAsync(stream)
            .ConfigureAwait(true);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Error("Unknown column 'broken'"),
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        return commandText;
    }

    /// <summary>
    /// Reads one command packet, replies with a single text column named "value" containing the
    /// given rows, and returns the command's SQL text.
    /// </summary>
    public static async Task<string> ReadCommandAndReplyResultSetAsync(
        NetworkStream stream,
        params string[] rows
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string commandText, PacketWriter writer) = await ReadCommandAndReplyRowsAsync(stream, rows)
            .ConfigureAwait(true);
        await writer.WritePayloadAsync(StarRocksPacketFactory.Eof(), ct).ConfigureAwait(true);
        return commandText;
    }

    /// <summary>
    /// Reads one command packet and answers it the way StarRocks answers multi-statement text
    /// whose first statement is a query: the result set, an EOF carrying
    /// SERVER_MORE_RESULTS_EXISTS, and then the second statement's OK packet.
    /// </summary>
    public static async Task<string> ReadCommandAndReplyResultSetWithMoreResultsAsync(
        NetworkStream stream,
        params string[] rows
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string commandText, PacketWriter writer) = await ReadCommandAndReplyRowsAsync(stream, rows)
            .ConfigureAwait(true);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Eof(StarRocksPacketFactory.MoreResultsStatus),
                ct
            )
            .ConfigureAwait(true);
        await writer.WritePayloadAsync(StarRocksPacketFactory.Ok(), ct).ConfigureAwait(true);
        return commandText;
    }

    /// <summary>
    /// Reads one command packet, replies with a single text column named "value" containing the
    /// given rows, and then returns without the terminating EOF packet, so the connection closes
    /// with the result set cut short — the shape of a server that dies while streaming rows.
    /// </summary>
    public static async Task ReadCommandAndReplyTruncatedResultSetAsync(
        NetworkStream stream,
        params string[] rows
    ) => _ = await ReadCommandAndReplyRowsAsync(stream, rows).ConfigureAwait(true);

    /// <summary>
    /// Reads one command packet, replies with a single text column named "value" containing the
    /// given rows, and then stops sending while holding the connection open — leaving the result
    /// set unterminated so the client blocks waiting for the next row. The stall ends when
    /// <paramref name="release"/> completes, or after a bounded grace period so a failing test
    /// cannot hang server teardown.
    /// </summary>
    public static async Task ReadCommandAndStallMidResultSetAsync(
        NetworkStream stream,
        Task release,
        params string[] rows
    )
    {
        _ = await ReadCommandAndReplyRowsAsync(stream, rows).ConfigureAwait(true);

        // No terminating EOF packet: the result set stays open mid-stream.
        await Task.WhenAny(release, Task.Delay(StallGracePeriod, CancellationToken.None))
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Reads one command packet and replies with the column block and the given rows of a single
    /// text column named "value", leaving the result set unterminated. Returns the command's SQL
    /// text and the writer so the caller decides how the result set ends.
    /// </summary>
    private static async Task<(
        string CommandText,
        PacketWriter Writer
    )> ReadCommandAndReplyRowsAsync(NetworkStream stream, string[] rows)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string commandText, PacketWriter writer) = await ReadCommandAsync(stream)
            .ConfigureAwait(true);
        await writer.WritePayloadAsync(new byte[] { 0x01 }, ct).ConfigureAwait(true); // column count
        await writer
            .WritePayloadAsync(StarRocksPacketFactory.ColumnDefinition("value"), ct)
            .ConfigureAwait(true);
        await writer.WritePayloadAsync(StarRocksPacketFactory.Eof(), ct).ConfigureAwait(true);
        foreach (string row in rows)
        {
            await writer
                .WritePayloadAsync(StarRocksPacketFactory.TextRow(row), ct)
                .ConfigureAwait(true);
        }

        return (commandText, writer);
    }

    /// <summary>Authenticates the connection and then keeps it idle briefly.</summary>
    public static async Task HandleOpenOnlyConnectionAsync(NetworkStream stream)
    {
        await CompleteAuthenticationAsync(stream).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Advertises TLS, upgrades the connection with a self-signed certificate, completes
    /// authentication over TLS, and then keeps the connection idle briefly.
    /// </summary>
    public static async Task HandleTlsOpenOnlyConnectionAsync(NetworkStream stream)
    {
        var writer = new PacketWriter(stream);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Handshake(MySqlNativePassword.PluginName, supportsTls: true),
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        var reader = new PacketReader(stream);
        reader.ResetSequence(writer.SequenceId);
        byte[] sslRequestPayload = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        AssertSslRequest(sslRequestPayload);
        byte authSequence = reader.SequenceId;

        using X509Certificate2 certificate = CreateSelfSignedCertificate();
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.None,
                    ClientCertificateRequired = false,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        reader = new PacketReader(tls);
        reader.ResetSequence(authSequence);
        _ = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        writer = new PacketWriter(tls);
        writer.ResetSequence(reader.SequenceId);
        await writer
            .WritePayloadAsync(StarRocksPacketFactory.Ok(), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Advertises TLS and presents a self-signed certificate, expecting the client to reject it
    /// and abort the handshake.
    /// </summary>
    public static async Task HandleTlsRejectingConnectionAsync(NetworkStream stream)
    {
        var writer = new PacketWriter(stream);
        await writer
            .WritePayloadAsync(
                StarRocksPacketFactory.Handshake(MySqlNativePassword.PluginName, supportsTls: true),
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        var reader = new PacketReader(stream);
        reader.ResetSequence(writer.SequenceId);
        _ = await reader
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        using X509Certificate2 certificate = CreateSelfSignedCertificate();
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.None,
                        ClientCertificateRequired = false,
                    },
                    TestContext.Current.CancellationToken
                )
                .ConfigureAwait(true);
        }
        catch (AuthenticationException)
        {
            // Expected: the client rejects the untrusted certificate and aborts the handshake.
        }
        catch (IOException)
        {
            // Expected: the client closes the socket once it rejects the certificate.
        }
    }

    private static bool AuthResponseMatchesSecret(byte[] handshakeResponse)
    {
        // The 20-byte challenge is part 1 plus part 2 without its trailing NUL.
        byte[] part1 = StarRocksPacketFactory.AuthPart1;
        byte[] part2 = StarRocksPacketFactory.AuthPart2;
        byte[] challenge = new byte[part1.Length + part2.Length - 1];
        part1.CopyTo(challenge, 0);
        part2.AsSpan(0, part2.Length - 1).CopyTo(challenge.AsSpan(part1.Length));
        byte[] expected = MySqlNativePassword.CreateAuthenticationResponse(Secret, challenge);

        var reader = new ProtocolReader(handshakeResponse);
        _ = reader.ReadFixedInteger(4); // capabilities
        _ = reader.ReadFixedInteger(4); // max packet size
        _ = reader.ReadByte(); // character set
        _ = reader.ReadBytes(23); // reserved
        string user = reader.ReadNullTerminatedString(Encoding.UTF8);
        ReadOnlySpan<byte> authResponse = reader.ReadLengthEncodedBytes(out _);
        return user == UserName && authResponse.SequenceEqual(expected);
    }

    private static void AssertSslRequest(ReadOnlySpan<byte> payload)
    {
        var reader = new ProtocolReader(payload);
        var capabilities = (CapabilityFlags)reader.ReadFixedInteger(4);
        Assert.True(capabilities.HasFlag(CapabilityFlags.Ssl));
        Assert.True(capabilities.HasFlag(CapabilityFlags.Protocol41));
        Assert.True(capabilities.HasFlag(CapabilityFlags.SecureConnection));
        Assert.Equal(0UL, reader.ReadFixedInteger(4));
        Assert.Equal(StarRocksPacketFactory.Utf8GeneralCiCollation, reader.ReadByte());
        reader.ReadBytes(23);
        Assert.True(reader.IsAtEnd);
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=127.0.0.1",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        subjectAlternativeNames.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(subjectAlternativeNames.Build());
        using X509Certificate2 ephemeral = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        // Windows Schannel cannot use an ephemeral private key for server authentication.
        // Reimport through PFX so the key is backed by a platform key container.
        return X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            password: null,
            X509KeyStorageFlags.Exportable
        );
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient acceptedClient;
            try
            {
                acceptedClient = await _listener
                    .AcceptTcpClientAsync(_cancellation.Token)
                    .ConfigureAwait(true);
            }
            catch (SocketException exception)
                when (_cancellation.IsCancellationRequested
                    && exception.SocketErrorCode
                        is SocketError.OperationAborted
                            or SocketError.Interrupted
                )
            {
                // Stopping the listener can win the race with cancellation on macOS.
                // Only suppress accept shutdown errors; scripted handler failures must surface.
                return;
            }

            using TcpClient client = acceptedClient;
            int index = Interlocked.Increment(ref _connectionCount) - 1;
            Func<NetworkStream, Task> handler =
                index < _handlers.Length
                    ? _handlers[index]
                    : throw new InvalidOperationException(
                        "The fake StarRocks server received an unexpected connection."
                    );
            using NetworkStream stream = client.GetStream();
            try
            {
                await handler(stream).ConfigureAwait(true);
            }
            catch (Exception exception) when (IsExpectedClientDisconnect(exception))
            {
                // A test may intentionally close a connection while its result set is still being
                // written. That surfaces as a broken pipe or reset; it is client teardown, not a
                // scripted handler failure. Keep accepting so later connections are still served.
            }
        }
    }

    // Only connection-level teardown is suppressed here. Assertion and InvalidOperationException
    // failures raised by scripted handlers still fault the accept loop and surface from Dispose.
    private static bool IsExpectedClientDisconnect(Exception exception) =>
        exception
            is IOException
                or SocketException
                or ObjectDisposedException
                or OperationCanceledException;
}
