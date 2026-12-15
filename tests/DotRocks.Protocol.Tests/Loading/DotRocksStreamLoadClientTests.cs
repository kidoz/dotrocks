using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using DotRocks.Data;
using DotRocks.Data.Diagnostics;
using DotRocks.Data.Loading;
using DotRocks.Data.Protocol.Handshake;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Loading;

public sealed class DotRocksStreamLoadClientTests
{
    [Fact]
    public async Task TransactionCommit_RejectsConcurrentCompletionBeforeDispatch()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new ConcurrentQueue<string>();
        using var handler = new RecordingHandler(
            async (request, ct) =>
            {
                string path = request.RequestUri!.AbsolutePath;
                paths.Enqueue(path);
                if (path.EndsWith("/commit", StringComparison.Ordinal))
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(ct).ConfigureAwait(true);
                }
                return TransactionResponse();
            }
        );
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        CancellationToken token = TestContext.Current.CancellationToken;
        var txn = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                token
            )
            .ConfigureAwait(true);
        await txn.PrepareAsync(token).ConfigureAwait(true);
        Task commit = txn.CommitAsync(token);
        await entered.Task.WaitAsync(token).ConfigureAwait(true);
        try
        {
            await Assert
                .ThrowsAsync<InvalidOperationException>(() => txn.RollbackAsync(token))
                .ConfigureAwait(true);
            await Assert
                .ThrowsAsync<InvalidOperationException>(() => txn.CommitAsync(token))
                .ConfigureAwait(true);
        }
        finally
        {
            release.SetResult();
            await commit.ConfigureAwait(true);
        }
        Assert.Equal(
            ["/api/transaction/begin", "/api/transaction/prepare", "/api/transaction/commit"],
            paths
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transaction_UsesOriginalOptionsThroughoutItsLifetime(bool commit)
    {
        var options = new DotRocksStreamLoadTransactionOptions
        {
            Label = "original",
            PreparedTimeout = TimeSpan.FromSeconds(7),
        };
        using var handler = new RecordingHandler(
            (request, _) =>
            {
                Assert.Equal("original", Assert.Single(request.Headers.GetValues("label")));
                Assert.False(request.Headers.Contains("transaction_type"));
                if (request.RequestUri!.AbsolutePath.EndsWith("/prepare", StringComparison.Ordinal))
                {
                    Assert.Equal("7", Assert.Single(request.Headers.GetValues("prepared_timeout")));
                }
                options.Label = "changed_during_request";
                return Task.FromResult(TransactionResponse());
            }
        );
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        CancellationToken token = TestContext.Current.CancellationToken;
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync("warehouse", "events", options, token)
            .ConfigureAwait(true);
        Assert.Equal("original", transaction.Label);
        options.Label = "another";
        options.IsMultiTable = true;
        options.PreparedTimeout = null;
        using var payload = new MemoryStream("1\n"u8.ToArray());
        await transaction.LoadCsvAsync(payload, cancellationToken: token).ConfigureAwait(true);
        await transaction.PrepareAsync(token).ConfigureAwait(true);
        if (commit)
        {
            await transaction.CommitAsync(token).ConfigureAwait(true);
        }
        else
        {
            await transaction.RollbackAsync(token).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task LoadCancellation_RetainsEffectiveLabelAndCancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        using var handler = new RecordingHandler(
            async (_, token) =>
            {
                await cancellation.CancelAsync().ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                return JsonResponse();
            }
        );
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        using var payload = new MemoryStream([1]);
        OperationCanceledException exception = await Assert
            .ThrowsAnyAsync<OperationCanceledException>(() =>
                client.LoadCsvAsync("db", "table", payload, cancellationToken: cancellation.Token)
            )
            .ConfigureAwait(true);
        Assert.True(exception.CancellationToken.IsCancellationRequested);
        Assert.Equal(
            handler.Request!.Headers.GetValues("label").Single(),
            exception.Data["DotRocks.StreamLoad.Label"]
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadFailure_ExposesGeneratedLabelWithoutLoggingIt(bool transportFailure)
    {
        using var handler = new RecordingHandler(
            (_, _) =>
                transportFailure
                    ? throw new HttpRequestException("private-server-detail")
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest))
        );
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        using var payload = new MemoryStream([1]);
        var exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(() =>
                client.LoadCsvAsync(
                    "db",
                    "table",
                    payload,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            )
            .ConfigureAwait(true);
        string label = handler.Request!.Headers.GetValues("label").Single();
        Assert.Equal(label, exception.Label);
        Assert.DoesNotContain(label, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "private-server-detail",
            exception.ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task Load_NonSeekableStreamCanFollowAnEarlyRedirect()
    {
        int calls = 0;
        using var handler = new RecordingHandler(
            async (request, token) =>
            {
                if (++calls == 1)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                    redirect.Headers.Location = new Uri(
                        "http://be.starrocks.local:8040/api/db/table/_stream_load"
                    );
                    return redirect;
                }
                Assert.Equal(
                    "payload",
                    await request.Content!.ReadAsStringAsync(token).ConfigureAwait(true)
                );
                return JsonResponse();
            }
        );
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        using var payload = new NonSeekableStream(Encoding.UTF8.GetBytes("payload"));
        Assert.True(
            (
                await client
                    .LoadCsvAsync(
                        "db",
                        "table",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            ).IsSuccess
        );
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("bad\u0000name")]
    public async Task Load_RejectsUnsafePathIdentifiersBeforeDispatch(string name)
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var http = new HttpClient(handler);
        using var client = CreateClient(http);
        using var payload = new MemoryStream([1]);
        await Assert
            .ThrowsAsync<ArgumentException>(() =>
                client.LoadCsvAsync(
                    name,
                    "table",
                    payload,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            )
            .ConfigureAwait(true);
        await Assert
            .ThrowsAsync<ArgumentException>(() =>
                client.LoadCsvAsync(
                    "database",
                    name,
                    payload,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            )
            .ConfigureAwait(true);
        Assert.Null(handler.Request);
    }

    [Fact]
    public void DefaultTransport_DoesNotImposeAnUploadDeadline()
    {
        using var client = CreateVettingClient("http://127.0.0.1:8030");
        using HttpClient transport = client.CreateDefaultHttpClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, transport.Timeout);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2025:Do not pass IDisposables into unawaited tasks",
        Justification = "The in-flight request is awaited through ThrowsAnyAsync before the client and cancellation source are disposed."
    )]
    public async Task LoadCsvAsync_CallerCancellationRemainsCancellation()
    {
        var dispatched = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new RecordingHandler(
            async (_, token) =>
            {
                dispatched.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(true);
                return JsonResponse();
            }
        );
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        Task<DotRocksStreamLoadResult> load = client.LoadCsvAsync(
            "warehouse",
            "events",
            payload,
            cancellationToken: cancellation.Token
        );
        await dispatched.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load).ConfigureAwait(true);
    }

    [Fact]
    public async Task LoadCsvAsync_SendsStreamingPutWithBasicAuthAndHeaders()
    {
        using var handler = new RecordingHandler(
            static async (request, cancellationToken) =>
            {
                string body = await request
                    .Content!.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(true);

                Assert.Equal("1,one\\n", body);
                return JsonResponse(
                    """
                    {
                      "Status": "Success",
                      "Message": "OK",
                      "Label": "dotrocks_label",
                      "NumberTotalRows": 1,
                      "NumberLoadedRows": 1,
                      "NumberFilteredRows": 0,
                      "NumberUnselectedRows": 0,
                      "LoadBytes": 6,
                      "LoadTimeMs": 12
                    }
                    """
                );
            }
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadResult result = await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                new DotRocksStreamLoadOptions
                {
                    Label = "dotrocks_label",
                    Columns = "id,name",
                    ColumnSeparator = ",",
                    RowDelimiter = "\\n",
                    StrictMode = true,
                    MaxFilterRatio = 0.25,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.NotNull(handler.Request);
        HttpRequestMessage request = handler.Request;
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal(
            "http://starrocks.local:8030/api/warehouse/events/_stream_load",
            request.RequestUri!.AbsoluteUri
        );
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal(
            ExpectedBasicToken("alice", "secret"),
            request.Headers.Authorization.Parameter
        );
        Assert.True(request.Headers.ExpectContinue);
        AssertHeader(request.Headers, "format", "csv");
        AssertHeader(request.Headers, "label", "dotrocks_label");
        AssertHeader(request.Headers, "columns", "id,name");
        AssertHeader(request.Headers, "column_separator", ",");
        AssertHeader(request.Headers, "row_delimiter", "\\n");
        AssertHeader(request.Headers, "strict_mode", "true");
        AssertHeader(request.Headers, "max_filter_ratio", "0.25");
        Assert.Equal("text/csv", request.Content!.Headers.ContentType!.MediaType);
        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.NumberLoadedRows);
    }

    [Fact]
    public async Task LoadCsvAsync_WithPartitions_SendsPartitionsHeader()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one"));

        await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                new DotRocksStreamLoadOptions { Partitions = ["p20240101", "p20240102"] },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.NotNull(handler.Request);
        AssertHeader(handler.Request.Headers, "partitions", "p20240101,p20240102");
    }

    [Fact]
    public async Task LoadCsvAsync_RecordsStreamLoadMetrics()
    {
        // Meter callbacks also run on threads executing other protocol tests.
        var measurements = new ConcurrentDictionary<string, double>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (
                    string.Equals(
                        instrument.Meter.Name,
                        DotRocksTelemetry.MeterName,
                        StringComparison.Ordinal
                    )
                )
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>(
            (instrument, value, _, _) => measurements[instrument.Name] = value
        );
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) => measurements[instrument.Name] = value
        );
        listener.Start();

        using var handler = new RecordingHandler(
            static (_, _) =>
                Task.FromResult(
                    JsonResponse(
                        """
                        {
                          "Status": "Success",
                          "Message": "OK",
                          "NumberTotalRows": 4,
                          "NumberLoadedRows": 3,
                          "NumberFilteredRows": 1,
                          "NumberUnselectedRows": 0,
                          "LoadBytes": 42,
                          "LoadTimeMs": 7
                        }
                        """
                    )
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one"));

        await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                null,
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        listener.Dispose();

        Assert.True(measurements.ContainsKey("dotrocks.stream_load.duration"));
        Assert.Equal(3, measurements["dotrocks.stream_load.rows_loaded"]);
        Assert.Equal(1, measurements["dotrocks.stream_load.rows_filtered"]);
        Assert.Equal(42, measurements["dotrocks.stream_load.bytes"]);
    }

    [Fact]
    public async Task LoadCsvAsync_WithInvalidPartitionName_Throws()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one"));

        await Assert
            .ThrowsAsync<ArgumentException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        new DotRocksStreamLoadOptions { Partitions = ["good", "bad,name"] },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task LoadCsvAsync_WithGzip_CompressesBodyAndSetsGzipFormat()
    {
        byte[]? receivedBody = null;
        using var handler = new RecordingHandler(
            async (request, cancellationToken) =>
            {
                receivedBody = await request
                    .Content!.ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(true);
                return JsonResponse();
            }
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        byte[] original = Encoding.UTF8.GetBytes("1,one\n2,two\n3,three\n");
        using var payload = new MemoryStream(original);

        await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                new DotRocksStreamLoadOptions { Compression = DotRocksStreamLoadCompression.Gzip },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.NotNull(handler.Request);
        // StarRocks decompresses a CSV payload reported as the "gzip" format; there is no
        // separate compression header.
        AssertHeader(handler.Request.Headers, "format", "gzip");
        Assert.NotNull(receivedBody);
        Assert.NotEqual(original, receivedBody);
        Assert.Equal(original, Decompress(receivedBody));
    }

    [Fact]
    public async Task LoadJsonAsync_WithGzip_Throws()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("[{\"id\":1}]"));

        await Assert
            .ThrowsAsync<NotSupportedException>(async () =>
                await client
                    .LoadJsonAsync(
                        "warehouse",
                        "events",
                        payload,
                        new DotRocksStreamLoadOptions
                        {
                            Compression = DotRocksStreamLoadCompression.Gzip,
                        },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var source = new MemoryStream(compressed);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var destination = new MemoryStream();
        gzip.CopyTo(destination);
        return destination.ToArray();
    }

    [Fact]
    public async Task LoadJsonAsync_SendsJsonHeaders()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("[{\"id\":1}]"));

        await client
            .LoadJsonAsync(
                "warehouse",
                "events",
                payload,
                new DotRocksStreamLoadOptions { StripOuterArray = true, JsonPaths = "$.id" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.NotNull(handler.Request);
        HttpRequestMessage request = handler.Request;
        AssertHeader(request.Headers, "format", "json");
        AssertHeader(request.Headers, "strip_outer_array", "true");
        AssertHeader(request.Headers, "jsonpaths", "$.id");
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task LoadCsvAsync_PublishTimeoutIsTreatedAsSuccess()
    {
        using var handler = new RecordingHandler(
            static (_, _) =>
                Task.FromResult(
                    JsonResponse(
                        """
                        { "Status": "Publish Timeout", "Message": "publish timeout", "NumberLoadedRows": 1 }
                        """
                    )
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadResult result = await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.True(result.IsPublishTimeout);
    }

    [Fact]
    public async Task LoadCsvAsync_WithoutLabel_GeneratesIdempotencyLabel()
    {
        using var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        _ = await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.NotNull(handler.Request);
        Assert.True(handler.Request.Headers.TryGetValues("label", out IEnumerable<string>? labels));
        Assert.StartsWith("dotrocks_", labels!.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadCsvAsync_FollowsTemporaryRedirectWithoutBuffering()
    {
        using var handler = new RedirectingHandler();
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadResult result = await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(
            "http://starrocks.local:8030/api/warehouse/events/_stream_load",
            handler.Requests[0].RequestUri!.AbsoluteUri
        );
        Assert.Equal(
            "http://be.starrocks.local:8040/api/warehouse/events/_stream_load",
            handler.Requests[1].RequestUri!.AbsoluteUri
        );
        Assert.Equal("1,one\\n", handler.RedirectedBody);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Put, request.Method));
    }

    [Theory]
    [InlineData("https://attacker.example:8040/api/warehouse/events/_stream_load")]
    [InlineData("https://starrocks.local:8443/api/warehouse/events/_stream_load")]
    public async Task LoadCsvAsync_UntrustedRedirectOrigin_DoesNotSendRequest(string location)
    {
        using var handler = new SequencedRedirectHandler(new Uri(location));
        using var httpClient = new HttpClient(handler);
        using var client = new DotRocksStreamLoadClient(
            DotRocksConnectionOptions.Parse(
                "Server=starrocks.local;User ID=alice;Password=secret;Stream Load Endpoint=https://starrocks.local:8030"
            ),
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(() =>
                client.LoadCsvAsync(
                    "warehouse",
                    "events",
                    payload,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            )
            .ConfigureAwait(true);

        Assert.Contains("untrusted origin", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("https://starrocks.local:8030/api/warehouse/events/_stream_load", "")]
    [InlineData(
        "https://BE.STARROCKS.LOCAL:8040/api/warehouse/events/_stream_load",
        "https://be.starrocks.local:8040"
    )]
    public async Task LoadCsvAsync_TrustedRedirectOrigin_ForwardsCredentials(
        string location,
        string allowedOrigins
    )
    {
        using var handler = new SequencedRedirectHandler(new Uri(location));
        using var httpClient = new HttpClient(handler);
        using var client = new DotRocksStreamLoadClient(
            DotRocksConnectionOptions.Parse(
                "Server=starrocks.local;User ID=alice;Password=secret;Stream Load Endpoint=https://starrocks.local:8030;Stream Load Redirect Origins="
                    + allowedOrigins
            ),
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream([1]);

        await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("Basic", handler.Requests[1].Headers.Authorization!.Scheme);
        Assert.Equal(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")),
            handler.Requests[1].Headers.Authorization!.Parameter
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadCsvAsync_OversizedResponse_IsBoundedAndDisposed(bool hasContentLength)
    {
        using var responseStream = new EndlessResponseStream();
        using var handler = new RecordingHandler(
            (_, _) =>
            {
                var content = new StreamContent(responseStream);
                if (hasContentLength)
                {
                    content.Headers.ContentLength =
                        DotRocksStreamLoadClient.MaximumResponseBytes + 1;
                }

                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = content }
                );
            }
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(() =>
                client.LoadCsvAsync(
                    "warehouse",
                    "events",
                    payload,
                    cancellationToken: TestContext.Current.CancellationToken
                )
            )
            .ConfigureAwait(true);

        Assert.Contains("1 MiB", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.ResponseBody);
        Assert.Equal(
            hasContentLength ? 0 : DotRocksStreamLoadClient.MaximumResponseBytes + 1,
            responseStream.BytesRead
        );
        Assert.True(responseStream.WasDisposed);
    }

    private sealed class EndlessResponseStream : Stream
    {
        public int BytesRead { get; private set; }
        public bool WasDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Span.Fill((byte)'x');
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void Constructor_HttpEndpointWithoutExplicitOptIn_Throws()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret"
        );
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            new DotRocksStreamLoadClient(options, httpClient, disposeHttpClient: false)
        );

        Assert.Contains("HTTP Stream Load", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Allow Insecure Stream Load", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadCsvAsync_RedirectWithNonSeekablePayload_Throws()
    {
        using var handler = new RedirectingHandler(readBeforeRedirect: true);
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new NonSeekableStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("non-seekable", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LoadCsvAsync_HttpsEndpointRedirectToHttpWithoutOptIn_ThrowsBeforeForwardingAuth()
    {
        using var handler = new SingleRedirectHandler(
            new Uri("http://be.starrocks.local:8040/api/warehouse/events/_stream_load")
        );
        using var httpClient = new HttpClient(handler);
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;Stream Load Endpoint=https://starrocks.local:8030"
        );
        using var client = new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("HTTP endpoint", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LoadCsvAsync_HttpsEndpointRedirectToHttpEvenWithOptIn_RefusesDowngrade()
    {
        using var handler = new SingleRedirectHandler(
            new Uri("http://be.starrocks.local:8040/api/warehouse/events/_stream_load")
        );
        using var httpClient = new HttpClient(handler);
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;Stream Load Endpoint=https://starrocks.local:8030;Allow Insecure Stream Load=true"
        );
        using var client = new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("downgraded", exception.Message, StringComparison.OrdinalIgnoreCase);
        // Only the initial HTTPS request is made; the insecure redirect target is never contacted.
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("http://169.254.169.254/api/warehouse/events/_stream_load")]
    [InlineData("http://127.0.0.1:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://localhost:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://[::1]:8040/api/warehouse/events/_stream_load")]
    public async Task LoadCsvAsync_RedirectToInternalAddress_ThrowsBeforeForwardingAuth(
        string redirectTarget
    )
    {
        // SSRF guard: a public FE endpoint must not be able to redirect the credential-bearing load
        // to a loopback / link-local (cloud-metadata) / unspecified target. The second request must
        // never be made, so the Authorization header is never forwarded there.
        using var handler = new SingleRedirectHandler(new Uri(redirectTarget));
        using var httpClient = new HttpClient(handler);
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;"
                + "Stream Load Endpoint=http://starrocks.local:8030;Allow Insecure Stream Load=true"
        );
        using var client = new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "refuses to forward credentials",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.Single(handler.Requests);
    }

    [Theory]
    // Redirect targets in special-purpose blocks are refused before any credential leaves.
    [InlineData("http://[fec0::1]:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://[2001:db8::1]:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://[64:ff9b:1:a9fe:a9:fe00::]:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://203.0.113.1:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://198.18.0.1:8040/api/warehouse/events/_stream_load")]
    public async Task LoadCsvAsync_RedirectToSpecialPurposeAddress_ThrowsBeforeForwardingAuth(
        string redirectTarget
    )
    {
        using var handler = new SingleRedirectHandler(new Uri(redirectTarget));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "refuses to forward credentials",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.Single(handler.Requests);
    }

    [Theory]
    // IPv4-mapped IPv6 literals must be normalized before the range checks, or a mapped loopback /
    // link-local address would slip past the IPv4-only octet check.
    [InlineData("http://[::ffff:127.0.0.1]:8040/api/warehouse/events/_stream_load")]
    [InlineData("http://[::ffff:169.254.169.254]/api/warehouse/events/_stream_load")]
    public async Task LoadCsvAsync_RedirectToIpv4MappedIpv6Internal_Throws(string redirectTarget)
    {
        using var handler = new SingleRedirectHandler(new Uri(redirectTarget));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "refuses to forward credentials",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.Single(handler.Requests);
    }

    [Theory]
    // The authoritative connect-time gate resolves once and vets the actual address the socket will
    // connect to (closing the validation/connect DNS-rebinding gap). A host name that resolves to an
    // internal address is refused here — this is the case a redirect-time hostname check would miss.
    [InlineData("169.254.169.254")] // IPv4 link-local / cloud metadata
    [InlineData("224.0.0.1")] // IPv4 multicast
    [InlineData("0.0.0.0")] // unspecified
    [InlineData("0.1.2.3")]
    [InlineData("100.100.100.200")]
    [InlineData("255.255.255.255")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("::ffff:169.254.169.254")] // IPv4-mapped IPv6 link-local
    [InlineData("fd00:ec2::254")] // IPv6 unique-local: AWS IMDS metadata endpoint
    [InlineData("fc00::1")] // IPv6 unique-local
    [InlineData("fe80::1")] // IPv6 link-local
    [InlineData("fec0::1")] // IPv6 site-local, deprecated
    [InlineData("ff02::1")] // IPv6 multicast
    [InlineData("::192.0.2.1")] // IPv4-compatible, deprecated
    [InlineData("64:ff9b:1:a9fe:a9:fe00::")] // RFC 8215 local-use NAT64 carrying a link-local address
    [InlineData("64:ff9b:1:a9fe:a9:fe00:808:808")] // RFC 6052 /48 layout with a non-zero suffix
    [InlineData("64:ff9b:1:6464:64:c800::")] // RFC 8215 local-use NAT64 carrying the 100.100.100.200 metadata address
    [InlineData("64:ff9b::c000:201")] // well-known NAT64 carrying a documentation address
    [InlineData("2002:c612:1::")] // 6to4 carrying a benchmarking address
    [InlineData("100::1")] // discard-only
    [InlineData("2001::1")] // IETF protocol assignments (Teredo)
    [InlineData("2001:2::1")] // IETF protocol assignments (benchmarking)
    [InlineData("2001:db8::1")] // documentation
    [InlineData("3fff::1")] // documentation
    [InlineData("5f00::1")] // segment-routing SIDs
    [InlineData("192.0.0.1")] // IETF protocol assignments
    [InlineData("192.0.2.1")] // documentation, TEST-NET-1
    [InlineData("192.88.99.1")] // 6to4 relay anycast, deprecated
    [InlineData("198.18.0.1")] // benchmarking
    [InlineData("198.51.100.1")] // documentation, TEST-NET-2
    [InlineData("203.0.113.1")] // documentation, TEST-NET-3
    // The edges of the blocks, inside and out.
    [InlineData("2001:1ff:ffff::1")] // last address of 2001::/23
    [InlineData("2001:db8:ffff::1")] // last address of 2001:db8::/32
    [InlineData("3fff:fff:ffff::1")] // last address of 3fff::/20
    [InlineData("5f00:ffff::1")] // last address of 5f00::/16
    [InlineData("feff::1")] // last address of fec0::/10
    [InlineData("64:ff9b:1:0:ffff:ffff:a9fe:a9fe")] // local-use NAT64, arbitrary middle bits
    [InlineData("100.64.0.0")] // first address of 100.64.0.0/10
    [InlineData("100.127.255.255")] // last address of 100.64.0.0/10
    [InlineData("100::")] // first address of 100::/64
    [InlineData("100:0:0:0:ffff:ffff:ffff:ffff")] // last address of 100::/64
    [InlineData("100:0:0:1::1")] // dummy IPv6 prefix, 100:0:0:1::/64
    public void ConnectVetting_BlockedAddress_ThrowsRegardlessOfEndpoint(string address)
    {
        using DotRocksStreamLoadClient client = CreateVettingClient("http://starrocks.local:8030");

        DotRocksStreamLoadException exception = Assert.Throws<DotRocksStreamLoadException>(() =>
            client.EnsureConnectAddressAllowed(IPAddress.Parse(address))
        );

        Assert.Contains(
            "internal or link-local",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
    }

    [Fact]
    public void ConnectVetting_LoopbackFromPublicEndpoint_Throws()
    {
        using DotRocksStreamLoadClient client = CreateVettingClient("http://starrocks.local:8030");

        Assert.Throws<DotRocksStreamLoadException>(() =>
            client.EnsureConnectAddressAllowed(IPAddress.Loopback)
        );
    }

    [Fact]
    public void ConnectVetting_LoopbackFromLocalEndpoint_Allowed()
    {
        using DotRocksStreamLoadClient client = CreateVettingClient("http://localhost:8030");

        // A single-node / local-development endpoint may legitimately reach the loopback BE.
        client.EnsureConnectAddressAllowed(IPAddress.Loopback);
        client.EnsureConnectAddressAllowed(IPAddress.IPv6Loopback);
    }

    [Fact]
    public void ConnectVetting_RoutableAddress_Allowed()
    {
        using DotRocksStreamLoadClient client = CreateVettingClient("http://starrocks.local:8030");

        // Public and RFC 1918 private addresses (real BE nodes) are allowed. Nothing is dialed;
        // the addresses only pass through the classifier.
        client.EnsureConnectAddressAllowed(IPAddress.Parse("8.8.8.8"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("10.0.0.5"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("172.16.0.5"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("192.168.1.5"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2606:4700:4700::1111"));

        // The policy for a decoded address follows that address: private stays allowed. Each
        // embedding uses its own layout rather than treating every suffix as an IPv4 address.
        client.EnsureConnectAddressAllowed(IPAddress.Parse("64:ff9b::a00:5"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("64:ff9b:1:a00:0:500::"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2002:a00:5::"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2002:808:808::"));

        // 2620:4f:8000::/48 is a special-purpose block that is globally reachable (AS112).
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2620:4f:8000::1"));

        // The first address beyond each block is ordinary space again.
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2001:200::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("2001:db9::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("3fff:1000::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("5f01::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("100:0:0:2::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("64:ff9b:2::1"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("100.63.255.255"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("100.128.0.0"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("198.17.255.255"));
        client.EnsureConnectAddressAllowed(IPAddress.Parse("198.20.0.0"));
    }

    [Fact]
    public void ConnectVetting_ConfiguredEndpointHost_IsExempt()
    {
        // The configured endpoint host is trusted and not SSRF-vetted, so a hostname endpoint that
        // resolves to loopback (e.g. an /etc/hosts alias) still connects; only server-chosen
        // redirect hosts (a different host) are vetted.
        using DotRocksStreamLoadClient client = CreateVettingClient("http://starrocks.local:8030");

        Assert.True(client.IsConfiguredEndpointHost("starrocks.local"));
        Assert.True(client.IsConfiguredEndpointHost("STARROCKS.LOCAL"));
        Assert.False(client.IsConfiguredEndpointHost("be.starrocks.local"));
    }

    [Fact]
    public void ConnectVetting_ConfiguredIpv6LiteralEndpoint_IsExempt()
    {
        // SocketsHttpHandler reports the connect host with brackets ("[fd00:ec2::254]") while
        // Uri.DnsSafeHost omits them, so a literal endpoint was never recognized as configured and
        // its own address went through the SSRF gate, which refuses unique-local literals.
        using DotRocksStreamLoadClient client = CreateVettingClient("http://[fd00:ec2::254]:8030");

        Assert.True(client.IsConfiguredEndpointHost("[fd00:ec2::254]"));
        Assert.True(client.IsConfiguredEndpointHost("fd00:ec2::254"));
        Assert.True(client.IsConfiguredEndpointHost("[FD00:EC2::254]"));
        Assert.False(client.IsConfiguredEndpointHost("[fd00:ec2::1]"));
        Assert.False(client.IsConfiguredEndpointHost("fe80::1"));
    }

    [Fact]
    public void ConnectVetting_ConfiguredScopedIpv6LiteralEndpoint_IsExempt()
    {
        // A zone id reaches both strings percent-encoded, and "fe80::1%251" denotes zone 1.
        using DotRocksStreamLoadClient client = CreateVettingClient("http://[fe80::1%251]:8030");

        Assert.True(client.IsConfiguredEndpointHost("[fe80::1%251]"));
        Assert.True(client.IsConfiguredEndpointHost("[fe80::1%1]"));
        Assert.False(client.IsConfiguredEndpointHost("[fe80::1%252]"));
    }

    [Theory]
    [InlineData("[::1]", "::1")]
    [InlineData("::1", "::1")]
    [InlineData("[fe80::1%251]", "fe80::1%1")]
    [InlineData("[fe80::1%1]", "fe80::1%1")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public void TryParseLiteralAddress_NormalizesBracketsAndZoneIds(
        string host,
        string expectedAddress
    )
    {
        Assert.True(DotRocksStreamLoadClient.TryParseLiteralAddress(host, out IPAddress? address));

        Assert.Equal(IPAddress.Parse(expectedAddress), address);
    }

    [Theory]
    [InlineData("starrocks.local")]
    [InlineData("[starrocks.local]")]
    [InlineData("[::1]x")]
    [InlineData("")]
    public void TryParseLiteralAddress_RejectsAnythingThatIsNotALiteral(string host) =>
        Assert.False(DotRocksStreamLoadClient.TryParseLiteralAddress(host, out _));

    [Fact]
    public async Task DefaultHttpClient_ConnectsToAnIpv6LiteralEndpoint()
    {
        // Exercises the real connect callback: an IPv6 literal endpoint is connected to as an
        // address and is not resolved as a host name.
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        try
        {
            listener.Start();
        }
        catch (SocketException exception)
        {
            Assert.Skip("This host has no IPv6 loopback address: " + exception.Message);
            return;
        }

        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Task<TcpClient> acceptance = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
        using DotRocksStreamLoadClient client = CreateVettingClient($"http://[::1]:{port}");
        using HttpClient transport = client.CreateDefaultHttpClient();
        Task<HttpResponseMessage> request = transport.GetAsync(
            new Uri($"http://[::1]:{port}/"),
            cancellationToken
        );
        using (TcpClient accepted = await acceptance.ConfigureAwait(true))
        {
            await RespondWithOkAsync(accepted, cancellationToken).ConfigureAwait(true);
        }

        using HttpResponseMessage response = await request.ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task RespondWithOkAsync(
        TcpClient client,
        CancellationToken cancellationToken
    )
    {
        using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

        // Drain the request head so the client reads the response instead of a connection reset.
        while (
            !string.IsNullOrEmpty(
                await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
            )
        ) { }

        await stream
            .WriteAsync(
                "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                cancellationToken
            )
            .ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    [Fact]
    public async Task LoadCsvAsync_ConnectGateException_IsUnwrapped()
    {
        // The connect-time gate throws DotRocksStreamLoadException; SocketsHttpHandler wraps a
        // ConnectCallback exception in HttpRequestException. The client must surface the original so
        // a connect-time rejection is the same observable type as a redirect-time one.
        using var handler = new RecordingHandler(
            static (_, _) =>
                throw new HttpRequestException(
                    "connect failed",
                    new DotRocksStreamLoadException("blocked by SSRF gate")
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("blocked by SSRF gate", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadCsvAsync_LocalEndpointRedirectToLinkLocal_Throws()
    {
        // The local-development exception only covers loopback; a link-local (metadata) target is
        // refused even when the endpoint is loopback, so localhost cannot redirect to 169.254.x.
        using var handler = new SingleRedirectHandler(
            new Uri("http://169.254.169.254/api/warehouse/events/_stream_load")
        );
        using var httpClient = new HttpClient(handler);
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=localhost;User ID=alice;Password=secret;"
                + "Stream Load Endpoint=http://localhost:8030;Allow Insecure Stream Load=true"
        );
        using var client = new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "internal or link-local",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LoadCsvAsync_LocalEndpointRedirectToLoopback_IsAllowed()
    {
        // A single-node / local-development endpoint (localhost) legitimately redirects to the
        // loopback BE, so the guard must not block it: the FE and BE share the loopback host.
        using var handler = new SequencedRedirectHandler(
            new Uri("http://127.0.0.1:8040/api/warehouse/events/_stream_load")
        );
        using var httpClient = new HttpClient(handler);
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=localhost;User ID=alice;Password=secret;"
                + "Stream Load Endpoint=http://localhost:8030;Allow Insecure Stream Load=true;Stream Load Redirect Origins=http://127.0.0.1:8040"
        );
        using var client = new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false
        );
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadResult result = await client
            .LoadCsvAsync(
                "warehouse",
                "events",
                payload,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(
            "http://127.0.0.1:8040/api/warehouse/events/_stream_load",
            handler.Requests[1].RequestUri!.AbsoluteUri
        );
        // The credential is forwarded to the loopback BE (the intended local flow).
        Assert.Equal("Basic", handler.Requests[1].Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task LoadCsvAsync_RedirectWithUserInfo_ThrowsBeforeForwardingAuth()
    {
        using var handler = new SingleRedirectHandler(
            new Uri("https://alice@be.starrocks.local:8040/api/warehouse/events/_stream_load")
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("user information", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bad/name")]
    public async Task LoadCsvAsync_InvalidDatabase_Throws(string databaseName)
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        await Assert
            .ThrowsAsync<ArgumentException>(async () =>
                await client
                    .LoadCsvAsync(
                        databaseName,
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task LoadCsvAsync_InvalidOptions_ThrowsBeforeSending()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        await Assert
            .ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        new DotRocksStreamLoadOptions { MaxFilterRatio = 1.5 },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task LoadCsvAsync_HeaderInjection_ThrowsBeforeSending()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        await Assert
            .ThrowsAsync<ArgumentException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        new DotRocksStreamLoadOptions { Label = "bad\r\nheader" },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task LoadCsvAsync_StarRocksFailure_ThrowsWithParsedResult()
    {
        using var handler = new RecordingHandler(
            static (_, _) =>
                Task.FromResult(
                    JsonResponse(
                        """
                        {
                          "Status": "Fail",
                          "Message": "filtered rows",
                          "NumberTotalRows": "2",
                          "NumberLoadedRows": "1",
                          "NumberFilteredRows": "1",
                          "ErrorURL": "http://starrocks.local/error"
                        }
                        """
                    )
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, exception.HttpStatusCode);
        Assert.NotNull(exception.Result);
        DotRocksStreamLoadResult result = exception.Result;
        Assert.Equal("Fail", result.Status);
        Assert.Equal(1, result.NumberFilteredRows);
    }

    [Theory]
    [InlineData("Fail")]
    [InlineData("stream-load-secret-value")]
    public async Task LoadCsvAsync_StarRocksFailure_DoesNotCopySensitiveResultMessageIntoException(
        string status
    )
    {
        const string secret = "stream-load-secret-value";
        using var handler = new RecordingHandler(
            (_, _) =>
                Task.FromResult(
                    JsonResponse(
                        $$"""
                        {
                          "Status": "{{status}}",
                          "Message": "filtered row contained stream-load-secret-value",
                          "NumberTotalRows": "1",
                          "NumberLoadedRows": "0",
                          "NumberFilteredRows": "1"
                        }
                        """
                    )
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.NotNull(exception.Result);
        Assert.Contains(secret, exception.Result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            ExpectedBasicToken("alice", "secret"),
            exception.ToString(),
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("alice:secret", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        HttpStatusCode.OK,
        """{"Status":"Success","status":"Fail","Message":"private-row-secret"}"""
    )]
    [InlineData(
        HttpStatusCode.Created,
        """{"Status":"Success","NumberLoadedRows":"private-row-secret"}"""
    )]
    [InlineData(HttpStatusCode.Accepted, "private-row-secret")]
    public async Task LoadCsvAsync_InvalidSuccessResponse_PreservesContextWithoutLeaking(
        HttpStatusCode statusCode,
        string responseBody
    )
    {
        int requestCount = 0;
        using var handler = new RecordingHandler(
            (_, _) =>
            {
                requestCount++;
                return Task.FromResult(
                    new HttpResponseMessage(statusCode)
                    {
                        Content = new StringContent(responseBody),
                    }
                );
            }
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal(statusCode, exception.HttpStatusCode);
        Assert.Equal(responseBody, exception.ResponseBody);
        Assert.Null(exception.Result);
        Assert.DoesNotContain("private-row-secret", exception.ToString(), StringComparison.Ordinal);
        Assert.False(exception.IsTransient);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task LoadCsvAsync_HttpFailure_ThrowsWithoutResponseBodyLeak()
    {
        using var handler = new RecordingHandler(
            static (_, _) =>
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("secret diagnostic"),
                    }
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var payload = new MemoryStream([1]);

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .LoadCsvAsync(
                        "warehouse",
                        "events",
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Unauthorized, exception.HttpStatusCode);
        Assert.Null(exception.Result);
        Assert.DoesNotContain("secret diagnostic", exception.ToString(), StringComparison.Ordinal);

        // The server's diagnostic detail must still be reachable for deliberate handling — as a
        // structured property (like Result.Message), never as part of the logged exception text.
        Assert.Equal("secret diagnostic", exception.ResponseBody);
    }

    [Fact]
    public async Task BeginTransactionAsync_SendsTransactionHeaders()
    {
        using var handler = new RecordingHandler(
            static (_, _) =>
                Task.FromResult(
                    JsonResponse(
                        """
                        {
                          "Status": "OK",
                          "Message": "",
                          "Label": "tx_label",
                          "TxnId": 42
                        }
                        """
                    )
                )
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    Timeout = TimeSpan.FromSeconds(30),
                    IdleTimeout = TimeSpan.FromSeconds(10),
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.Equal(42, transaction.BeginResult.TransactionId);
        Assert.NotNull(handler.Request);
        HttpRequestMessage request = handler.Request;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(
            "http://starrocks.local:8030/api/transaction/begin",
            request.RequestUri!.AbsoluteUri
        );
        // A bodyless transaction control request must not send Expect: 100-continue.
        Assert.NotEqual(true, request.Headers.ExpectContinue);
        AssertHeader(request.Headers, "label", "tx_label");
        AssertHeader(request.Headers, "db", "warehouse");
        AssertHeader(request.Headers, "table", "events");
        AssertHeader(request.Headers, "timeout", "30");
        AssertHeader(request.Headers, "idle_transaction_timeout", "10");
    }

    [Fact]
    public async Task TransactionLoadCsvAsync_FollowsRedirectAndPreservesPayload()
    {
        using var handler = new TransactionRedirectingHandler();
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("1,one\\n"));

        DotRocksStreamLoadResult result = await transaction
            .LoadCsvAsync(
                payload,
                new DotRocksStreamLoadOptions { Columns = "id,name", ColumnSeparator = "," },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(
            "http://starrocks.local:8030/api/transaction/load",
            handler.Requests[1].RequestUri!.AbsoluteUri
        );
        Assert.Equal(
            "http://be.starrocks.local:8040/api/transaction/load",
            handler.Requests[2].RequestUri!.AbsoluteUri
        );
        Assert.Equal("1,one\\n", handler.RedirectedBody);
        AssertHeader(handler.Requests[2].Headers, "label", "tx_label");
        AssertHeader(handler.Requests[2].Headers, "db", "warehouse");
        AssertHeader(handler.Requests[2].Headers, "table", "events");
        AssertHeader(handler.Requests[2].Headers, "columns", "id,name");
    }

    [Fact]
    public async Task TransactionPrepareCommit_RejectsDoubleCompletion()
    {
        using var handler = new TransactionSequenceHandler();
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    PreparedTimeout = TimeSpan.FromSeconds(60),
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        await transaction.PrepareAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        DotRocksStreamLoadResult commit = await transaction
            .CommitAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        Assert.True(commit.IsSuccess);
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await transaction
                    .CommitAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
        Assert.Equal(3, handler.Requests.Count);
        AssertHeader(handler.Requests[1].Headers, "prepared_timeout", "60");
    }

    [Fact]
    public async Task TransactionRollback_RejectsDoubleCompletion()
    {
        using var handler = new TransactionSequenceHandler();
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        DotRocksStreamLoadResult rollback = await transaction
            .RollbackAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        Assert.True(rollback.IsSuccess);
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Theory]
    [InlineData("load")]
    [InlineData("prepare")]
    public async Task TransactionFailedOperation_AllowsRollback(string operation)
    {
        var paths = new List<string>();
        using var handler = new RecordingHandler(
            (request, _) =>
            {
                string path = request.RequestUri!.AbsolutePath;
                paths.Add(path);
                return Task.FromResult(
                    path.EndsWith('/' + operation, StringComparison.Ordinal)
                        ? TransactionResponse("{\"Status\":\"FAILED\",\"Message\":\"rejected\"}")
                        : TransactionResponse()
                );
            }
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        using var payload = new MemoryStream([1]);
        await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(() =>
                operation == "load"
                    ? transaction.LoadCsvAsync(
                        payload,
                        cancellationToken: TestContext.Current.CancellationToken
                    )
                    : transaction.PrepareAsync(TestContext.Current.CancellationToken)
            )
            .ConfigureAwait(true);

        DotRocksStreamLoadResult result = await transaction
            .RollbackAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            [
                "/api/transaction/begin",
                "/api/transaction/" + operation,
                "/api/transaction/rollback",
            ],
            paths
        );
        await Assert
            .ThrowsAsync<InvalidOperationException>(() =>
                transaction.RollbackAsync(TestContext.Current.CancellationToken)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task TransactionCommitServerFailure_ReportsInDoubt()
    {
        using var handler = new TransactionSequenceHandler(commitSucceeds: false);
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        await transaction.PrepareAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        // A commit that reaches the server but returns a failure status is indeterminate, not a
        // clean failure: the commit may have applied server-side.
        await Assert
            .ThrowsAsync<DotRocksStreamLoadTransactionInDoubtException>(async () =>
                await transaction
                    .CommitAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        // An in-doubt transaction cannot be rolled back or re-committed.
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task TransactionRollbackServerFailure_MarksTransactionFailed()
    {
        using var handler = new TransactionSequenceHandler(
            commitSucceeds: false,
            failRollback: true
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        // A failed rollback is a hard failure (the data was never committed), not in-doubt.
        await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task BeginTransactionAsync_WithPreCanceledToken_ThrowsOperationCanceled()
    {
        using var handler = new RecordingHandler(static (_, _) => Task.FromResult(JsonResponse()));
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(true);

        await Assert
            .ThrowsAsync<OperationCanceledException>(async () =>
                await client
                    .BeginTransactionAsync(
                        "warehouse",
                        "events",
                        new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                        cancellation.Token
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task TransactionCommitAsync_CancellationAfterRequestSent_ReportsInDoubt()
    {
        using var handler = new TransactionCompletionFailureHandler(
            "/api/transaction/commit",
            static () => new OperationCanceledException("commit timed out")
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await CreatePreparedTransactionAsync(client)
            .ConfigureAwait(true);

        DotRocksStreamLoadTransactionInDoubtException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadTransactionInDoubtException>(async () =>
                await transaction
                    .CommitAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", exception.Label);
        Assert.Equal("commit", exception.Operation);
        Assert.IsType<OperationCanceledException>(exception.InnerException);
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task TransactionRollbackAsync_IoFailureAfterRequestSent_ReportsInDoubt()
    {
        using var handler = new TransactionCompletionFailureHandler(
            "/api/transaction/rollback",
            static () => new HttpRequestException("connection reset")
        );
        using var httpClient = new HttpClient(handler);
        using var client = CreateClient(httpClient);
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        DotRocksStreamLoadTransactionInDoubtException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadTransactionInDoubtException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", exception.Label);
        Assert.Equal("rollback", exception.Operation);
        Assert.IsType<DotRocksStreamLoadException>(exception.InnerException);
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await transaction
                    .RollbackAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    private static async Task<DotRocksStreamLoadTransaction> CreatePreparedTransactionAsync(
        DotRocksStreamLoadClient client
    )
    {
        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        await transaction.PrepareAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        return transaction;
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableOnPre40Server_RejectsBeforeHttp()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            CapabilityProbeFor("3.3.5")
        );

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .BeginTransactionAsync(
                        "warehouse",
                        "events",
                        new DotRocksStreamLoadTransactionOptions
                        {
                            Label = "tx_label",
                            IsMultiTable = true,
                        },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("4.0", exception.Message, StringComparison.Ordinal);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableOn40Server_Proceeds()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            CapabilityProbeFor("4.0.7")
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    IsMultiTable = true,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.NotNull(handler.Request);
        AssertHeader(handler.Request!.Headers, "transaction_type", "multi");
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableProbeFails_FallsBackToServer()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            static (_, _) => ValueTask.FromResult<DotRocksServerCapabilities?>(null)
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    IsMultiTable = true,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.NotNull(handler.Request);
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableUnknownProbe_IsCachedAcrossBegins()
    {
        int probes = 0;
        int begins = 0;
        using var handler = new RecordingHandler(
            (_, _) =>
            {
                begins++;
                return Task.FromResult(TransactionResponse());
            }
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            (_, _) =>
            {
                probes++;
                return ValueTask.FromResult<DotRocksServerCapabilities?>(null);
            }
        );
        for (int index = 0; index < 2; index++)
        {
            _ = await client
                .BeginTransactionAsync(
                    "warehouse",
                    "events",
                    new DotRocksStreamLoadTransactionOptions
                    {
                        Label = "tx_label",
                        IsMultiTable = true,
                    },
                    TestContext.Current.CancellationToken
                )
                .ConfigureAwait(true);
        }
        Assert.Equal(1, probes);
        Assert.Equal(2, begins);
    }

    [Fact]
    public async Task BeginTransactionAsync_ConcurrentMultiTableBegins_ShareUnknownProbe()
    {
        int probes = 0;
        var probeResult = new TaskCompletionSource<DotRocksServerCapabilities?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            (_, _) =>
            {
                probes++;
                return new ValueTask<DotRocksServerCapabilities?>(probeResult.Task);
            }
        );
        var options = new DotRocksStreamLoadTransactionOptions
        {
            Label = "tx_label",
            IsMultiTable = true,
        };
        Task<DotRocksStreamLoadTransaction> first = client.BeginTransactionAsync(
            "warehouse",
            "events",
            options,
            TestContext.Current.CancellationToken
        );
        Task<DotRocksStreamLoadTransaction> second = client.BeginTransactionAsync(
            "warehouse",
            "events",
            options,
            TestContext.Current.CancellationToken
        );
        probeResult.SetResult(null);
        await Task.WhenAll(first, second).ConfigureAwait(true);
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task BeginTransactionAsync_CanceledProbe_IsRetriedOnNextBegin()
    {
        int probes = 0;
        using var cancellation = new CancellationTokenSource();
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            async (_, token) =>
            {
                if (++probes == 1)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(true);
                }
                return null;
            }
        );
        var options = new DotRocksStreamLoadTransactionOptions
        {
            Label = "tx_label",
            IsMultiTable = true,
        };
        Task<DotRocksStreamLoadTransaction> first = client.BeginTransactionAsync(
            "warehouse",
            "events",
            options,
            cancellation.Token
        );
        await cancellation.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).ConfigureAwait(true);
        _ = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                options,
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task BeginTransactionAsync_SharedProbeOwnerCancellation_DoesNotCancelAnotherBegin()
    {
        int probes = 0;
        using var owner = new CancellationTokenSource();
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            async (_, token) =>
            {
                if (++probes == 1)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(true);
                }
                return null;
            }
        );
        var options = new DotRocksStreamLoadTransactionOptions
        {
            Label = "tx_label",
            IsMultiTable = true,
        };
        Task<DotRocksStreamLoadTransaction> first = client.BeginTransactionAsync(
            "warehouse",
            "events",
            options,
            owner.Token
        );
        Task<DotRocksStreamLoadTransaction> second = client.BeginTransactionAsync(
            "warehouse",
            "events",
            options,
            TestContext.Current.CancellationToken
        );
        await owner.CancelAsync().ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).ConfigureAwait(true);
        _ = await second.ConfigureAwait(true);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task BeginTransactionAsync_ControlConnectionTimeout_CachesUnknownCapabilities()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            // The control connection receives no handshake and hits its own one-second timeout.
            Assert.Equal(0, await stream.ReadAsync(new byte[1], ct).ConfigureAwait(true));
        });
        DotRocksConnectionOptions connectionOptions = DotRocksConnectionOptions.Parse(
            server.ConnectionString + ";Connection Timeout=1;Allow Insecure Stream Load=true"
        );
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using var client = new DotRocksStreamLoadClient(
            connectionOptions,
            httpClient,
            disposeHttpClient: false
        );
        for (int index = 0; index < 2; index++)
        {
            _ = await client
                .BeginTransactionAsync(
                    "warehouse",
                    "events",
                    new DotRocksStreamLoadTransactionOptions
                    {
                        Label = "tx_label",
                        IsMultiTable = true,
                    },
                    ct
                )
                .ConfigureAwait(true);
        }
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task BeginTransactionAsync_SingleTable_DoesNotProbe()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            static (_, _) =>
                throw new Xunit.Sdk.XunitException(
                    "Single-table transactions must not probe server capabilities."
                )
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions { Label = "tx_label" },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
    }

    [Fact]
    public async Task BeginTransactionAsync_UnknownVersionCapabilities_FallsBackToServer()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            static (_, _) =>
                ValueTask.FromResult<DotRocksServerCapabilities?>(
                    DotRocksServerCapabilities.For(DotRocksServerVersion.Unknown)
                )
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    IsMultiTable = true,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.NotNull(handler.Request);
    }

    [Fact]
    public async Task BeginTransactionAsync_VersionQueryRejected_FallsBackToServer()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            string sql = await FakeStarRocksServer
                .ReadCommandAndReplyErrorAsync(stream)
                .ConfigureAwait(true);
            Assert.Equal("SELECT current_version()", sql);
        });
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using var client = new DotRocksStreamLoadClient(
            DotRocksConnectionOptions.Parse(
                server.ConnectionString + ";Allow Insecure Stream Load=true"
            ),
            httpClient,
            disposeHttpClient: false
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    IsMultiTable = true,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.NotNull(handler.Request);
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableWithCompatibilityOverride_SkipsProbeAndProceeds()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        // No injected probe: the default probe would open a control connection, but the pinned
        // compatibility level must short-circuit it (proven by the absence of a real server here).
        using DotRocksStreamLoadClient client = CreateClientWithCompatibilityLevel(
            httpClient,
            "4.0"
        );

        DotRocksStreamLoadTransaction transaction = await client
            .BeginTransactionAsync(
                "warehouse",
                "events",
                new DotRocksStreamLoadTransactionOptions
                {
                    Label = "tx_label",
                    IsMultiTable = true,
                },
                TestContext.Current.CancellationToken
            )
            .ConfigureAwait(true);

        Assert.Equal("tx_label", transaction.Label);
        Assert.NotNull(handler.Request);
        AssertHeader(handler.Request!.Headers, "transaction_type", "multi");
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableWithPre40CompatibilityOverride_Rejects()
    {
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClientWithCompatibilityLevel(
            httpClient,
            "3.3"
        );

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .BeginTransactionAsync(
                        "warehouse",
                        "events",
                        new DotRocksStreamLoadTransactionOptions
                        {
                            Label = "tx_label",
                            IsMultiTable = true,
                        },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Contains("4.0", exception.Message, StringComparison.Ordinal);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task BeginTransactionAsync_MultiTableOnOlderServer_KeepsRawVersionTextOutOfTheMessage()
    {
        // A hostile or broken server can put arbitrary text into its version string.
        const string rawVersion = "5.7.99-StarRocks-3.5.4\r\nFAKE LOG ENTRY\u001b[31m";
        using var handler = new RecordingHandler(
            static (_, _) => Task.FromResult(TransactionResponse())
        );
        using var httpClient = new HttpClient(handler);
        using DotRocksStreamLoadClient client = CreateClient(
            httpClient,
            (_, _) =>
                ValueTask.FromResult<DotRocksServerCapabilities?>(
                    DotRocksServerCapabilities.For(DotRocksServerVersion.Parse(rawVersion))
                )
        );

        DotRocksStreamLoadException exception = await Assert
            .ThrowsAsync<DotRocksStreamLoadException>(async () =>
                await client
                    .BeginTransactionAsync(
                        "warehouse",
                        "events",
                        new DotRocksStreamLoadTransactionOptions
                        {
                            Label = "tx_label",
                            IsMultiTable = true,
                        },
                        TestContext.Current.CancellationToken
                    )
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        // The message carries the parsed numbers only; raw server text is opt-in diagnostic data.
        Assert.Contains("version is 3.5.4", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("5.7.99", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKE LOG ENTRY", exception.ToString(), StringComparison.Ordinal);
        string? rawDetail = Assert.IsType<string>(exception.Data["DotRocks.ServerMessage"]);
        Assert.Contains("5.7.99-StarRocks-3.5.4", rawDetail, StringComparison.Ordinal);
        Assert.Contains("FAKE LOG ENTRY", rawDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", rawDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", rawDetail, StringComparison.Ordinal);
        Assert.Null(handler.Request);
    }

    private static DotRocksStreamLoadClient CreateClientWithCompatibilityLevel(
        HttpClient httpClient,
        string compatibilityLevel
    )
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;Allow Insecure Stream Load=true;Server Compatibility Level="
                + compatibilityLevel
        );
        return new DotRocksStreamLoadClient(options, httpClient, disposeHttpClient: false);
    }

    private static Func<
        DotRocksConnectionOptions,
        CancellationToken,
        ValueTask<DotRocksServerCapabilities?>
    > CapabilityProbeFor(string starRocksVersion) =>
        (_, _) =>
            ValueTask.FromResult<DotRocksServerCapabilities?>(
                DotRocksServerCapabilities.For(
                    DotRocksServerVersion.Parse($"8.0.33-StarRocks-{starRocksVersion}")
                )
            );

    private static DotRocksStreamLoadClient CreateClient(HttpClient httpClient)
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;Allow Insecure Stream Load=true;Stream Load Redirect Origins=http://be.starrocks.local:8040"
        );
        return new DotRocksStreamLoadClient(options, httpClient, disposeHttpClient: false);
    }

    private static DotRocksStreamLoadClient CreateClient(
        HttpClient httpClient,
        Func<
            DotRocksConnectionOptions,
            CancellationToken,
            ValueTask<DotRocksServerCapabilities?>
        > capabilityProbe
    )
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=starrocks.local;User ID=alice;Password=secret;Allow Insecure Stream Load=true;Stream Load Redirect Origins=http://be.starrocks.local:8040"
        );
        return new DotRocksStreamLoadClient(
            options,
            httpClient,
            disposeHttpClient: false,
            capabilityProbe
        );
    }

    // Builds a client purely to exercise the connect-time SSRF vetting with synthetic addresses; the
    // HTTP layer is never used (the default client's ConnectCallback path needs real sockets).
    private static DotRocksStreamLoadClient CreateVettingClient(string endpoint) =>
        new(
            DotRocksConnectionOptions.Parse(
                "Server=starrocks.local;User ID=alice;Password=secret;Allow Insecure Stream Load=true;"
                    + "Stream Load Endpoint="
                    + endpoint
            ),
            httpClient: null,
            disposeHttpClient: true
        );

    private static HttpResponseMessage JsonResponse(
        string json =
            """
                {
                  "Status": "Success",
                  "Message": "OK",
                  "NumberTotalRows": 0,
                  "NumberLoadedRows": 0,
                  "NumberFilteredRows": 0,
                  "NumberUnselectedRows": 0,
                  "LoadBytes": 0,
                  "LoadTimeMs": 0
                }
                """
    ) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string ExpectedBasicToken(string userName, string password) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(userName + ":" + password));

    private static void AssertHeader(HttpHeaders headers, string name, string expectedValue)
    {
        Assert.True(headers.TryGetValues(name, out IEnumerable<string>? values));
        Assert.Contains(expectedValue, values, StringComparer.Ordinal);
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder
    ) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Request = request;
            return responder(request, cancellationToken);
        }
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    private sealed class RedirectingHandler(bool readBeforeRedirect = false) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public string? RedirectedBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                if (readBeforeRedirect)
                {
                    _ = await request
                        .Content!.ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(true);
                }
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    Headers =
                    {
                        Location = new Uri(
                            "http://be.starrocks.local:8040/api/warehouse/events/_stream_load"
                        ),
                    },
                };
            }

            RedirectedBody = await request
                .Content!.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(true);
            return JsonResponse();
        }
    }

    private sealed class SingleRedirectHandler(Uri location) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    Headers = { Location = location },
                }
            );
        }
    }

    // Redirects the first request to the supplied target, then returns a success payload — used to
    // verify a redirect the guard is expected to allow (and that credentials reach the target).
    private sealed class SequencedRedirectHandler(Uri location) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    {
                        Headers = { Location = location },
                    }
                );
            }

            return Task.FromResult(JsonResponse());
        }
    }

    private sealed class TransactionRedirectingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public string? RedirectedBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                return TransactionResponse();
            }

            if (Requests.Count == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    Headers =
                    {
                        Location = new Uri("http://be.starrocks.local:8040/api/transaction/load"),
                    },
                };
            }

            RedirectedBody = await request
                .Content!.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(true);
            return TransactionResponse();
        }
    }

    private sealed class TransactionSequenceHandler(
        bool commitSucceeds = true,
        bool failRollback = false
    ) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request);
            string path = request.RequestUri!.AbsolutePath;
            bool commitFailed =
                path.EndsWith("/commit", StringComparison.Ordinal) && !commitSucceeds;
            bool rollbackFailed =
                path.EndsWith("/rollback", StringComparison.Ordinal) && failRollback;
            if (commitFailed || rollbackFailed)
            {
                return Task.FromResult(
                    TransactionResponse(
                        """
                        {
                          "Status": "FAILED",
                          "Message": "commit timeout",
                          "Label": "tx_label",
                          "TxnId": 42
                        }
                        """
                    )
                );
            }

            return Task.FromResult(TransactionResponse());
        }
    }

    private sealed class TransactionCompletionFailureHandler(
        string failingPath,
        Func<Exception> exceptionFactory
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            string path = request.RequestUri!.AbsolutePath;
            if (string.Equals(path, failingPath, StringComparison.Ordinal))
            {
                throw exceptionFactory();
            }

            return Task.FromResult(TransactionResponse());
        }
    }

    private static HttpResponseMessage TransactionResponse(
        string json =
            """
                {
                  "Status": "OK",
                  "Message": "",
                  "Label": "tx_label",
                  "TxnId": 42,
                  "NumberTotalRows": 1,
                  "NumberLoadedRows": 1,
                  "NumberFilteredRows": 0,
                  "NumberUnselectedRows": 0,
                  "LoadBytes": 6,
                  "LoadTimeMs": 1
                }
                """
    ) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
}
