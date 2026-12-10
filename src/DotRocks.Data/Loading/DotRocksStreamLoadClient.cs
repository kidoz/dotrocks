using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using DotRocks.Data.Diagnostics;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol.Handshake;

namespace DotRocks.Data.Loading;

/// <summary>
/// Executes StarRocks Stream Load requests over the FE HTTP endpoint.
/// </summary>
public sealed class DotRocksStreamLoadClient : IDisposable
{
    private const int MaximumRedirects = 5;
    internal const int MaximumResponseBytes = 1024 * 1024;
    private readonly DotRocksConnectionOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _disposeHttpClient;
    private readonly Func<
        DotRocksConnectionOptions,
        CancellationToken,
        ValueTask<DotRocksServerCapabilities?>
    > _capabilityProbe;
    private readonly Lock _capabilityProbeSync = new();

    // A completed task also caches a null (unknown) result. Sharing the in-flight task
    // avoids opening several control connections for concurrent multi-table begins.
    private Task<DotRocksServerCapabilities?>? _capabilityProbeTask;
    private CancellationToken _capabilityProbeToken;
    private bool _isDisposed;

    // Classification of a connect target. A connection is refused if ANY resolved address is
    // disallowed: Blocked targets (link-local/metadata, multicast, unspecified, IPv6 unique-local)
    // are never a legitimate BE and are refused unconditionally; Loopback is refused unless the
    // configured endpoint is itself loopback (single-node / local development).
    private enum HostClass
    {
        Public = 0,
        Loopback = 1,
        Blocked = 2,
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DotRocksStreamLoadClient"/> class.
    /// </summary>
    /// <param name="connectionString">The DotRocks connection string.</param>
    public DotRocksStreamLoadClient(string connectionString)
        : this(
            DotRocksConnectionOptions.Parse(connectionString),
            httpClient: null,
            disposeHttpClient: true
        ) { }

    internal DotRocksStreamLoadClient(
        DotRocksConnectionOptions options,
        HttpClient? httpClient,
        bool disposeHttpClient,
        Func<
            DotRocksConnectionOptions,
            CancellationToken,
            ValueTask<DotRocksServerCapabilities?>
        >? capabilityProbe = null
    )
    {
        _options = options;
        _disposeHttpClient = disposeHttpClient;
        // A caller-supplied client keeps the caller's transport; the default client installs the
        // connect-time SSRF gate (ConnectCallback), which needs instance state and so cannot be
        // built statically before the instance exists.
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _capabilityProbe = capabilityProbe ?? ProbeServerCapabilitiesAsync;
        ValidateTransportSecurity(options);
    }

    /// <summary>
    /// Gets the configured StarRocks Stream Load HTTP endpoint.
    /// </summary>
    public Uri StreamLoadEndpoint => _options.StreamLoadEndpoint;

    /// <summary>
    /// Loads a CSV payload stream into a StarRocks table.
    /// </summary>
    /// <param name="databaseName">The destination database name.</param>
    /// <param name="tableName">The destination table name.</param>
    /// <param name="payload">The CSV payload stream.</param>
    /// <param name="options">The optional Stream Load request options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The successful Stream Load result.</returns>
    public Task<DotRocksStreamLoadResult> LoadCsvAsync(
        string databaseName,
        string tableName,
        Stream payload,
        DotRocksStreamLoadOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        LoadAsync(
            DotRocksStreamLoadFormat.Csv,
            databaseName,
            tableName,
            payload,
            options,
            "text/csv",
            cancellationToken
        );

    /// <summary>
    /// Loads a JSON payload stream into a StarRocks table.
    /// </summary>
    /// <param name="databaseName">The destination database name.</param>
    /// <param name="tableName">The destination table name.</param>
    /// <param name="payload">The JSON payload stream.</param>
    /// <param name="options">The optional Stream Load request options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The successful Stream Load result.</returns>
    public Task<DotRocksStreamLoadResult> LoadJsonAsync(
        string databaseName,
        string tableName,
        Stream payload,
        DotRocksStreamLoadOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        LoadAsync(
            DotRocksStreamLoadFormat.Json,
            databaseName,
            tableName,
            payload,
            options,
            "application/json",
            cancellationToken
        );

    /// <summary>
    /// Begins a StarRocks Stream Load transaction.
    /// </summary>
    /// <param name="databaseName">The database name for the transaction.</param>
    /// <param name="tableName">The default table name for the transaction.</param>
    /// <param name="options">The transaction options. A label is required.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The active Stream Load transaction.</returns>
    public async Task<DotRocksStreamLoadTransaction> BeginTransactionAsync(
        string databaseName,
        string tableName,
        DotRocksStreamLoadTransactionOptions options,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ValidateIdentifier(databaseName, nameof(databaseName));
        ValidateIdentifier(tableName, nameof(tableName));
        ArgumentNullException.ThrowIfNull(options);

        if (options.IsMultiTable)
        {
            await EnsureMultiTableTransactionSupportedAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        DotRocksStreamLoadResult result = await SendTransactionOperationAsync(
                "begin",
                options.BuildBeginHeaders(databaseName, tableName),
                cancellationToken
            )
            .ConfigureAwait(false);
        return new DotRocksStreamLoadTransaction(this, databaseName, tableName, options, result);
    }

    // Multi-table Stream Load transactions are a StarRocks 4.0+ capability; earlier lines are
    // single-table only. Probe the server version once (lazily, only for the multi-table path) and
    // reject before any HTTP call when the version is known to predate support. When the version
    // cannot be determined, defer to the server's own rejection rather than blocking a valid setup.
    private async ValueTask EnsureMultiTableTransactionSupportedAsync(
        CancellationToken cancellationToken
    )
    {
        DotRocksServerCapabilities? capabilities;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<DotRocksServerCapabilities?> probe;
            CancellationToken probeToken;
            lock (_capabilityProbeSync)
            {
                if (
                    _capabilityProbeTask is null
                    || _capabilityProbeTask.IsCanceled
                    || _capabilityProbeTask.IsFaulted
                    || (
                        !_capabilityProbeTask.IsCompleted
                        && _capabilityProbeToken.IsCancellationRequested
                    )
                )
                {
                    // A canceled probe is not a resolved capability result and may be retried.
                    _capabilityProbeToken = cancellationToken;
                    _capabilityProbeTask = _capabilityProbe(_options, cancellationToken).AsTask();
                }
                probe = _capabilityProbeTask;
                probeToken = _capabilityProbeToken;
            }
            try
            {
                capabilities = await probe.WaitAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested
                    && probeToken.IsCancellationRequested
                )
            {
                // The caller that started the shared probe canceled. Other begins retain
                // their own cancellation semantics and resolve capabilities with a fresh probe.
            }
        }

        if (
            capabilities is
            { EffectiveVersion.IsStarRocks: true, SupportsMultiTableStreamLoadTransaction: false }
        )
        {
            throw new DotRocksStreamLoadException(
                $"Multi-table Stream Load transactions require StarRocks 4.0 or later; the effective StarRocks version is '{capabilities.EffectiveVersion.Raw}'. Use single-table transactions on this server."
            );
        }
    }

    private static async ValueTask<DotRocksServerCapabilities?> ProbeServerCapabilitiesAsync(
        DotRocksConnectionOptions options,
        CancellationToken cancellationToken
    )
    {
        // A pinned compatibility level is authoritative and avoids opening a control connection
        // (which the query port may not even accept in a Stream-Load-only deployment).
        if (options.ServerCompatibilityLevel is { } level)
        {
            return DotRocksServerCapabilities.For(level);
        }

        try
        {
            using DotRocksPhysicalConnection probe = await DotRocksPhysicalConnection
                .OpenAsync(options, cancellationToken)
                .ConfigureAwait(false);
            // The StarRocks version is not in the handshake; query it (SELECT current_version()).
            DotRocksServerVersion version = await probe
                .QueryServerVersionAsync(cancellationToken)
                .ConfigureAwait(false);
            return version.IsStarRocks ? DotRocksServerCapabilities.For(version) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The control connection's own timeout means unknown capabilities, not caller
            // cancellation. Cache that unknown outcome just like other probe failures.
            return null;
        }
        catch (DotRocksException)
        {
            // The query port may be unreachable from a Stream-Load-only deployment; fall back to
            // server-side enforcement instead of failing a load that might be valid.
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<DotRocksStreamLoadResult> LoadAsync(
        DotRocksStreamLoadFormat format,
        string databaseName,
        string tableName,
        Stream payload,
        DotRocksStreamLoadOptions? options,
        string mediaType,
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ValidateIdentifier(databaseName, nameof(databaseName));
        ValidateIdentifier(tableName, nameof(tableName));
        ArgumentNullException.ThrowIfNull(payload);

        options ??= new DotRocksStreamLoadOptions();
        IReadOnlyDictionary<string, string> headers = options.BuildHeaders(format);
        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            DotRocksStreamLoadResult result = await SendPayloadRequestAsync(
                    BuildStreamLoadUri(databaseName, tableName),
                    headers,
                    payload,
                    mediaType,
                    cancellationToken
                )
                .ConfigureAwait(false);
            RecordStreamLoadMetrics(startTimestamp, result);
            return result;
        }
        catch
        {
            // Bounded labels only: outcome in {success, error}. Never label, table, or SQL text.
            DotRocksTelemetry.StreamLoadDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                new TagList { { "outcome", "error" } }
            );
            throw;
        }
    }

    private static void RecordStreamLoadMetrics(
        long startTimestamp,
        DotRocksStreamLoadResult result
    )
    {
        var tags = new TagList { { "outcome", result.IsSuccess ? "success" : "error" } };
        DotRocksTelemetry.StreamLoadDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            tags
        );
        if (result.IsSuccess)
        {
            DotRocksTelemetry.StreamLoadRowsLoaded.Add(result.NumberLoadedRows, tags);
            DotRocksTelemetry.StreamLoadRowsFiltered.Add(result.NumberFilteredRows, tags);
            DotRocksTelemetry.StreamLoadBytes.Add(result.LoadBytes, tags);
        }
    }

    internal Task<DotRocksStreamLoadResult> SendTransactionLoadAsync(
        string databaseName,
        string tableName,
        Stream payload,
        IReadOnlyDictionary<string, string> headers,
        string mediaType,
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ValidateIdentifier(databaseName, nameof(databaseName));
        ValidateIdentifier(tableName, nameof(tableName));
        ArgumentNullException.ThrowIfNull(payload);
        return SendPayloadRequestAsync(
            BuildTransactionUri("load"),
            headers,
            payload,
            mediaType,
            cancellationToken
        );
    }

    internal Task<DotRocksStreamLoadResult> SendTransactionOperationAsync(
        string operation,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken,
        Action? onRequestDispatch = null
    )
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        return SendRequestAsync(
            HttpMethod.Post,
            BuildTransactionUri(operation),
            headers,
            payload: null,
            mediaType: null,
            onRequestDispatch,
            cancellationToken
        );
    }

    private Task<DotRocksStreamLoadResult> SendPayloadRequestAsync(
        Uri requestUri,
        IReadOnlyDictionary<string, string> headers,
        Stream payload,
        string mediaType,
        CancellationToken cancellationToken
    ) =>
        SendRequestAsync(
            HttpMethod.Put,
            requestUri,
            headers,
            payload,
            mediaType,
            onRequestDispatch: null,
            cancellationToken
        );

    private async Task<DotRocksStreamLoadResult> SendRequestAsync(
        HttpMethod method,
        Uri requestUri,
        IReadOnlyDictionary<string, string> headers,
        Stream? payload,
        string? mediaType,
        Action? onRequestDispatch,
        CancellationToken cancellationToken
    )
    {
        headers.TryGetValue("label", out string? label);
        try
        {
            return await SendRequestCoreAsync(
                    method,
                    requestUri,
                    headers,
                    payload,
                    mediaType,
                    onRequestDispatch,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (DotRocksStreamLoadException exception)
        {
            exception.Label = label;
            throw;
        }
        catch (OperationCanceledException exception)
        {
            exception.Data["DotRocks.StreamLoad.Label"] = label;
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load transport failed. The load outcome may be unknown; reconcile the label before retrying."
            )
            {
                Label = label,
                IsTransportFailure = true,
            };
        }
    }

    private async Task<DotRocksStreamLoadResult> SendRequestCoreAsync(
        HttpMethod method,
        Uri requestUri,
        IReadOnlyDictionary<string, string> headers,
        Stream? payload,
        string? mediaType,
        Action? onRequestDispatch,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        long initialPosition = payload?.CanSeek == true ? payload.Position : 0;

        for (int redirectCount = 0; redirectCount <= MaximumRedirects; redirectCount++)
        {
            if (payload?.CanSeek == true)
            {
                payload.Position = initialPosition;
            }

            using var request = CreateRequest(
                method,
                requestUri,
                payload,
                headers,
                mediaType,
                out NonDisposingStream? bodyStream
            );
            HttpResponseMessage response;
            onRequestDispatch?.Invoke();
            try
            {
                response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
                when (ex.InnerException is DotRocksStreamLoadException streamLoadException)
            {
                // The connect-time SSRF gate (ConnectCallback) throws DotRocksStreamLoadException,
                // which SocketsHttpHandler wraps in HttpRequestException. Surface the original so a
                // connect-time rejection is the same observable type as the redirect-time one.
                throw streamLoadException;
            }

            using (response)
            {
                if (IsRedirect(response))
                {
                    if (payload is not null && !payload.CanSeek && bodyStream?.HasBeenRead == true)
                    {
                        throw new DotRocksStreamLoadException(
                            "StarRocks Stream Load redirected a non-seekable payload stream. Use a seekable stream or send the load directly to the final endpoint."
                        );
                    }

                    requestUri = GetRedirectUri(response, requestUri);
                    ValidateRedirectUri(requestUri);
                    continue;
                }

                string responseText = await ReadBoundedResponseAsync(
                        response.Content,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    // The body carries the server's diagnostic detail (auth failures, label
                    // conflicts, ...). Expose it via the structured ResponseBody property; the
                    // exception message stays sanitized because untrusted server text can carry
                    // row data and exception messages flow into logs implicitly.
                    throw new DotRocksStreamLoadException(
                        $"StarRocks Stream Load request failed with HTTP status {(int)response.StatusCode}.",
                        response.StatusCode,
                        result: null,
                        responseBody: responseText
                    );
                }

                DotRocksStreamLoadResult result;
                try
                {
                    result = DotRocksStreamLoadResult.Parse(responseText);
                }
                catch (DotRocksStreamLoadException)
                {
                    // A 2xx response with an unreadable result does not prove the load failed.
                    // Retain the response for deliberate reconciliation, without logging it or
                    // marking the operation transient (which could encourage duplicate writes).
                    throw new DotRocksStreamLoadException(
                        "StarRocks returned an invalid Stream Load response. The load outcome is unknown. Inspect ResponseBody for server details.",
                        response.StatusCode,
                        result: null,
                        responseBody: responseText
                    );
                }

                if (!result.IsSuccess)
                {
                    throw new DotRocksStreamLoadException(
                        "StarRocks Stream Load failed. Inspect Result for server details.",
                        response.StatusCode,
                        result
                    );
                }

                return result;
            }
        }

        throw new DotRocksStreamLoadException("StarRocks Stream Load exceeded the redirect limit.");
    }

    private static async Task<string> ReadBoundedResponseAsync(
        HttpContent content,
        CancellationToken cancellationToken
    )
    {
        if (content.Headers.ContentLength > MaximumResponseBytes)
        {
            throw CreateResponseTooLargeException();
        }

        Stream source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var sourceScope = source.ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            // Read at most one byte beyond the limit, including for an endless chunked response.
            int remaining = MaximumResponseBytes - (int)buffer.Length;
            int read = await source
                .ReadAsync(
                    chunk.AsMemory(0, Math.Min(chunk.Length, remaining + 1)),
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (read == 0)
            {
                return Encoding
                    .UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)
                    .TrimStart('\uFEFF');
            }

            if (read > remaining)
            {
                throw CreateResponseTooLargeException();
            }

            await buffer
                .WriteAsync(chunk.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static DotRocksStreamLoadException CreateResponseTooLargeException() =>
        new(
            "StarRocks Stream Load response exceeds the 1 MiB limit. The load outcome is unknown; reconcile by label before retrying."
        );

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri requestUri,
        Stream? payload,
        IReadOnlyDictionary<string, string> headers,
        string? mediaType,
        out NonDisposingStream? bodyStream
    )
    {
        bodyStream = null;
        var request = new HttpRequestMessage(method, requestUri);
        if (ShouldSendCredentials(requestUri))
        {
            request.Headers.Authorization = CreateAuthorizationHeader();
        }

        // Expect: 100-continue only matters when sending a body; on bodyless transaction
        // control requests it adds a wasted round-trip and can hang on some servers.
        request.Headers.ExpectContinue = payload is not null;
        foreach (KeyValuePair<string, string> header in headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (payload is not null && mediaType is not null)
        {
            // The body is never disposed here: it is the caller's stream and is reused across
            // redirect retries. When the load format is reported as gzip, the payload is
            // gzip-compressed on the fly so the upload is never buffered in memory.
            bodyStream = new NonDisposingStream(payload);
            bool gzip =
                headers.TryGetValue("format", out string? formatHeader)
                && string.Equals(formatHeader, "gzip", StringComparison.OrdinalIgnoreCase);
            request.Content = gzip
                ? new GzipStreamContent(bodyStream, mediaType)
                : new StreamContent(bodyStream)
                {
                    Headers = { ContentType = new MediaTypeHeaderValue(mediaType) },
                };
        }

        return request;
    }

    private Uri BuildStreamLoadUri(string databaseName, string tableName)
    {
        var builder = new UriBuilder(_options.StreamLoadEndpoint)
        {
            Path =
                "/api/"
                + Uri.EscapeDataString(databaseName)
                + "/"
                + Uri.EscapeDataString(tableName)
                + "/_stream_load",
        };
        return builder.Uri;
    }

    private Uri BuildTransactionUri(string operation)
    {
        var builder = new UriBuilder(_options.StreamLoadEndpoint)
        {
            Path = "/api/transaction/" + Uri.EscapeDataString(operation),
        };
        return builder.Uri;
    }

    private AuthenticationHeaderValue CreateAuthorizationHeader()
    {
        string credentials = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(_options.UserId + ":" + _options.Password)
        );
        return new AuthenticationHeaderValue("Basic", credentials);
    }

    // Basic credentials are only forwarded over an encrypted transport, or when the caller
    // has explicitly opted into insecure Stream Load for a trusted local environment. This
    // keeps a redirect from leaking credentials in clear text.
    private bool ShouldSendCredentials(Uri requestUri) =>
        IsTrustedOrigin(requestUri)
        && (
            string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || _options.AllowInsecureStreamLoad
        );

    private bool IsTrustedOrigin(Uri uri) =>
        SameOrigin(uri, _options.StreamLoadEndpoint)
        || _options.StreamLoadRedirectOrigins.Any(origin => SameOrigin(uri, origin));

    private static bool SameOrigin(Uri left, Uri right) =>
        left.Port == right.Port
        && string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "HttpClient owns and disposes the SocketsHttpHandler through disposeHandler: true."
    )]
    internal HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = _options.ConnectionTimeout,
            // Route every connection (initial and redirect hops) through the connect-time SSRF gate
            // so the address the socket actually connects to is the vetted one.
            ConnectCallback = VettedConnectAsync,
        };
        // Server load/transaction timeouts have their own semantics. The caller's token bounds
        // the upload and response; HttpClient's default 100-second limit must not cut them short.
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool IsRedirect(HttpResponseMessage response) =>
        response.StatusCode
            is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Redirect
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

    private static Uri GetRedirectUri(HttpResponseMessage response, Uri requestUri)
    {
        Uri? location = response.Headers.Location;
        if (location is null)
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirect response did not include a Location header.",
                response.StatusCode,
                null
            );
        }

        return location.IsAbsoluteUri ? location : new Uri(requestUri, location);
    }

    // Synchronous, no-DNS pre-check on a redirect target: it rejects unsupported schemes, embedded
    // credentials, TLS downgrades, and IP-literal / "localhost" internal targets early — before any
    // connection is attempted. Host names are NOT resolved here; the authoritative SSRF decision for
    // a host name is made at connect time in VettedConnectAsync, which resolves once and connects to
    // exactly the vetted address (so a rebinding host cannot resolve public here and internal later).
    private void ValidateRedirectUri(Uri redirectUri)
    {
        if (redirectUri.Scheme is not ("http" or "https"))
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirected to an unsupported URI scheme."
            );
        }

        if (!string.IsNullOrEmpty(redirectUri.UserInfo))
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirect URI must not include user information."
            );
        }

        bool redirectIsHttp = string.Equals(
            redirectUri.Scheme,
            Uri.UriSchemeHttp,
            StringComparison.OrdinalIgnoreCase
        );
        bool endpointIsHttps = string.Equals(
            _options.StreamLoadEndpoint.Scheme,
            Uri.UriSchemeHttps,
            StringComparison.OrdinalIgnoreCase
        );

        // Never downgrade a TLS-configured endpoint to plaintext on redirect, even when
        // insecure Stream Load is allowed: it would forward Basic credentials in clear text.
        if (redirectIsHttp && endpointIsHttps)
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirected an HTTPS endpoint to an insecure HTTP endpoint; DotRocks refuses to forward credentials over the downgraded transport."
            );
        }

        if (redirectIsHttp && !_options.AllowInsecureStreamLoad)
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirected to an HTTP endpoint. Use HTTPS or set 'Allow Insecure Stream Load=true' for trusted local test environments."
            );
        }

        // Reject an IP-literal / "localhost" internal target up front (host names are handled at
        // connect time). ClassifyLiteralHost returns Public for a host name, so this is a no-op for
        // names and only fast-fails obvious internal literals.
        EnsureTargetAllowed(ClassifyLiteralHost(redirectUri), "redirected");

        if (!IsTrustedOrigin(redirectUri))
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load redirected to an untrusted origin; DotRocks refuses to forward credentials. Configure 'Stream Load Redirect Origins' with trusted BE origins."
            );
        }
    }

    // The authoritative SSRF gate for the default client. HttpClient hands each outbound connection
    // (initial and every redirect hop) to this callback; DotRocks resolves the host exactly once,
    // vets every resolved address, and connects the socket to those vetted addresses — so there is
    // no second, unvetted resolution and a rebinding host cannot present a benign address to a
    // validation step and an internal one to the actual connect. Resolution failure propagates (fail
    // closed): the load fails rather than connecting to an unvetted target.
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "On success the socket is owned by the returned NetworkStream (ownsSocket: true) and disposed with it; the catch disposes it on failure."
    )]
    private async ValueTask<Stream> VettedConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken
    )
    {
        DnsEndPoint dnsEndPoint = context.DnsEndPoint;
        IPAddress[] addresses = TryParseLiteralAddress(dnsEndPoint.Host, out IPAddress? literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(dnsEndPoint.Host, cancellationToken)
                .ConfigureAwait(false);

        if (addresses.Length == 0)
        {
            throw new DotRocksStreamLoadException(
                "StarRocks Stream Load could not resolve the request host."
            );
        }

        // The configured endpoint host is operator-supplied and trusted, so it is not SSRF-vetted:
        // vetting targets server-chosen redirect hosts, not the endpoint the caller pointed at. This
        // also lets a local endpoint whose host name resolves to loopback (e.g. an /etc/hosts alias)
        // connect, which a literal "localhost"-only check would wrongly reject.
        if (!IsConfiguredEndpointHost(dnsEndPoint.Host))
        {
            foreach (IPAddress address in addresses)
            {
                EnsureConnectAddressAllowed(address);
            }
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket
                .ConnectAsync(addresses, dnsEndPoint.Port, cancellationToken)
                .ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // True when the connect target is the operator-configured endpoint host (which is trusted and
    // exempt from SSRF vetting). Internal so the exemption is unit-testable without a real socket.
    internal bool IsConfiguredEndpointHost(string host)
    {
        string configured = _options.StreamLoadEndpoint.DnsSafeHost;

        return
            TryParseLiteralAddress(host, out IPAddress? address)
            && TryParseLiteralAddress(configured, out IPAddress? configuredAddress)
            ? address.Equals(configuredAddress)
            : string.Equals(host, configured, StringComparison.OrdinalIgnoreCase);
    }

    // SocketsHttpHandler reports an IP literal as the URI spelled it: an IPv6 literal keeps its
    // brackets and a zone id stays percent-encoded ("[fe80::1%25eth0]"). IPAddress reads that
    // encoded zone as digits ("fe80::1%251" becomes zone 251, not zone 1) or drops a named one
    // entirely, so the text is normalized before it is parsed.
    internal static bool TryParseLiteralAddress(
        string host,
        [NotNullWhen(true)] out IPAddress? address
    )
    {
        string text = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

        return IPAddress.TryParse(
            text.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(text) : text,
            out address
        );
    }

    // Vets a concrete address that a socket is about to connect to. Internal so the connect-time
    // policy can be unit-tested directly with synthetic addresses (the ConnectCallback path itself
    // requires real sockets).
    internal void EnsureConnectAddressAllowed(IPAddress address) =>
        EnsureTargetAllowed(ClassifyAddress(address), "resolved to");

    private void EnsureTargetAllowed(HostClass targetClass, string verb)
    {
        // Link-local (including the 169.254.169.254 cloud-metadata address), multicast, and
        // unspecified targets are never a legitimate BE, so refuse them regardless of the endpoint.
        if (targetClass == HostClass.Blocked)
        {
            throw new DotRocksStreamLoadException(
                $"StarRocks Stream Load {verb} an internal or link-local address; DotRocks refuses to forward credentials to it."
            );
        }

        // A loopback target is only legitimate for a single-node / local-development endpoint that
        // is itself loopback; a routable endpoint must not reach loopback (the exception is
        // deliberately narrow — it does not cover link-local or multicast).
        if (
            targetClass == HostClass.Loopback
            && ClassifyLiteralHost(_options.StreamLoadEndpoint) != HostClass.Loopback
        )
        {
            throw new DotRocksStreamLoadException(
                $"StarRocks Stream Load {verb} a loopback address from a non-local endpoint; DotRocks refuses to forward credentials to it."
            );
        }
    }

    // Classifies the configured endpoint host without DNS resolution: it is operator-supplied and
    // trusted, and only its loopback-ness matters for the narrow local-development exception.
    private static HostClass ClassifyLiteralHost(Uri uri)
    {
        string host = uri.DnsSafeHost;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return HostClass.Loopback;
        }

        return TryParseLiteralAddress(host, out IPAddress? address)
            ? ClassifyAddress(address)
            : HostClass.Public;
    }

    private static HostClass ClassifyAddress(IPAddress address)
    {
        // Normalize an IPv4-mapped IPv6 literal (e.g. ::ffff:127.0.0.1 or ::ffff:169.254.169.254)
        // to its IPv4 form so the IPv4 range checks below apply instead of being skipped.
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            byte[] bytes = address.GetAddressBytes();
            // RFC 6052 well-known NAT64 prefix and RFC 3056 6to4 embed an IPv4 destination.
            if (
                bytes
                    .AsSpan(0, 12)
                    .SequenceEqual(new byte[] { 0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0 })
            )
            {
                return ClassifyAddress(new IPAddress(bytes.AsSpan(12, 4)));
            }
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return ClassifyAddress(new IPAddress(bytes.AsSpan(2, 4)));
            }
        }

        if (IPAddress.IsLoopback(address))
        {
            return HostClass.Loopback;
        }

        if (
            address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast
            // IPv6 unique-local (fc00::/7). Unlike IPv4 RFC 1918 (allowed below), ULA is blocked
            // because the IPv6 cloud-metadata endpoint (AWS's fd00:ec2::254) is a ULA address; an
            // FE redirect to it would otherwise forward credentials to the metadata service. IPv6
            // ULA-addressed BE nodes reachable via redirect are not a supported deployment — use a
            // direct endpoint for those.
            || address.IsIPv6UniqueLocal
        )
        {
            return HostClass.Blocked;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] octets = address.GetAddressBytes();

            // IPv4 link-local 169.254.0.0/16 (includes the 169.254.169.254 cloud-metadata address)
            // and multicast 224.0.0.0/4. RFC 1918 private ranges are deliberately NOT blocked,
            // since real StarRocks BE nodes commonly live on private addresses.
            if (
                (octets[0] == 169 && octets[1] == 254)
                || octets[0] is 0 or >= 224
                || (octets[0] == 100 && octets[1] is >= 64 and <= 127)
            )
            {
                return HostClass.Blocked;
            }
        }

        return HostClass.Public;
    }

    private static void ValidateTransportSecurity(DotRocksConnectionOptions options)
    {
        if (
            string.Equals(
                options.StreamLoadEndpoint.Scheme,
                Uri.UriSchemeHttp,
                StringComparison.OrdinalIgnoreCase
            ) && !options.AllowInsecureStreamLoad
        )
        {
            throw new InvalidOperationException(
                "HTTP Stream Load endpoints send Basic authentication without transport encryption. Use HTTPS or set 'Allow Insecure Stream Load=true' for trusted local test environments."
            );
        }
    }

    private static void ValidateIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value must not be empty.", parameterName);
        }

        if (
            value is "." or ".."
            || value.Any(char.IsControl)
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
        )
        {
            throw new ArgumentException(
                "Value must not contain path separators, dot segments, or control characters.",
                parameterName
            );
        }
    }

    // Streams the payload through a GZipStream into the request body. Length is unknown ahead of
    // time, so the request uses chunked transfer encoding; the upload is never buffered in memory.
    private sealed class GzipStreamContent : HttpContent
    {
        private readonly Stream _source;

        public GzipStreamContent(Stream source, string mediaType)
        {
            _source = source;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken
        )
        {
            var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
            await using (gzip.ConfigureAwait(false))
            {
                await _source.CopyToAsync(gzip, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            // _source is a NonDisposingStream wrapper, so this does not close the caller's payload.
            if (disposing)
            {
                _source.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        private int _readStarted;
        public bool HasBeenRead => Volatile.Read(ref _readStarted) != 0;
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Exchange(ref _readStarted, 1);
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Interlocked.Exchange(ref _readStarted, 1);
            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Exchange(ref _readStarted, 1);
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) =>
            inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => inner.WriteAsync(buffer, cancellationToken);
    }
}
