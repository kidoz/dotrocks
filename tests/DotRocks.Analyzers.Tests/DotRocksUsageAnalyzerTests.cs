using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Xml.Linq;
using DotRocks.Analyzers.CodeFixes;
using DotRocks.Analyzers.Driver;
using DotRocks.Analyzers.EntityFrameworkCore;
using DotRocks.Analyzers.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace DotRocks.Analyzers.Tests;

public sealed class DotRocksUsageAnalyzerTests
{
    [Fact]
    public async Task InsecureStreamLoadEndpointWithCredentialsConstructor_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            const string connectionString =
                                "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=http://127.0.0.1:8030";
                            _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(connectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointLocalVar_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var connectionString =
                                "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=http://127.0.0.1:8030";
                            _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(connectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task InsecureConnectionStringBuilderInitializer_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            _ = new DotRocks.Data.DotRocksConnectionStringBuilder
                            {
                                Password = "secret",
                                StreamLoadEndpoint = "http://127.0.0.1:8030",
                            };
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task InsecureConnectionStringBuilderConnectionStringFlow_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder
                            {
                                Password = "secret",
                                StreamLoadEndpoint = "http://127.0.0.1:8030",
                            };
                            _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task HttpStreamLoadEndpointWithoutCredentials_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            _ = new DotRocks.Data.DotRocksConnectionStringBuilder
                            {
                                StreamLoadEndpoint = "http://127.0.0.1:8030",
                            };
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task PlainStringLiteralConnectionString_DoesNotReportDiagnosticUntilUsed()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                """
                internal static class Sample
                {
                    public const string ConnectionString =
                        "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=http://127.0.0.1:8030";
                }
                """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task HttpsStreamLoadEndpointWithCredentials_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(
                                "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=https://127.0.0.1:8030");
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    // A verbatim string literal keeps quotes and tabs of the data out of the escaping rules.
    private static string WithConnectionStringLiteral(string creation, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        string verbatim = connectionString.Replace("\"", "\"\"", StringComparison.Ordinal);

        return $$"""
            internal static class Sample
            {
                public static void Create()
                {
                    _ = {{creation}}(@"{{verbatim}}");
                }
            }
            """;
    }

    // The driver resolves four spellings of the endpoint keyword and two of the password keyword,
    // ignores whitespace around '=', and unwraps quoted values. Each form sends credentials over
    // plain HTTP exactly like the canonical one.
    public static TheoryData<string> InsecureEndpointConnectionStrings() =>
        new()
        {
            {
                ";; Server=127.0.0.1; ; ;Password=open-sesame;;Stream Load Endpoint=http://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;Password=open-sesame;Stream Load Endpoint=http://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;Pwd=open-sesame;StreamLoadEndpoint=http://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;password=open-sesame;stream load url=http://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;Password=open-sesame;Http Endpoint=HTTP://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;Password = open-sesame;Stream Load Endpoint = http://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;\tPwd\t=\topen-sesame;StreamLoadEndpoint\t=\thttp://127.0.0.1:8030"
            },
            {
                "Server=127.0.0.1;User ID=root;Password=\"open-sesame\";Http Endpoint=\"http://127.0.0.1:8030\""
            },
            {
                "Server=127.0.0.1;User ID=root;Password='s;e';Stream Load Endpoint='http://127.0.0.1:8030'"
            },
            {
                "Server=127.0.0.1;User ID=root;Database=x=password=;Password=open-sesame;Stream Load Endpoint=http://127.0.0.1:8030"
            },
            {
                "Password=open-sesame;Stream Load Endpoint=https://old;Http Endpoint=http://127.0.0.1:8030"
            },
        };

    [Theory]
    [MemberData(nameof(InsecureEndpointConnectionStrings))]
    public async Task InsecureStreamLoadEndpointConnectionstringForms_ReportsDiagnostic(
        string connectionString
    )
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + WithConnectionStringLiteral(
                        "new DotRocks.Data.Loading.DotRocksStreamLoadClient",
                        connectionString
                    )
            )
            .ConfigureAwait(true);

        Diagnostic diagnostic = Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
        // The message never carries the connection string, so the password is not echoed.
        Assert.DoesNotContain(
            "open-sesame",
            diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal
        );
    }

    public static TheoryData<string> SecureEndpointConnectionStrings() =>
        new()
        {
            {
                "Server=127.0.0.1;User ID=root;Password=open-sesame;Stream Load Endpoint=https://127.0.0.1:8030"
            },
            // "http://" inside another value is not an endpoint.
            {
                "Server=127.0.0.1;User ID=root;Password=http://not-the-endpoint;Stream Load Endpoint=https://127.0.0.1:8030"
            },
            { "Server=127.0.0.1;User ID=root;Database=stream load endpoint=http://127.0.0.1:8030" },
            {
                "Password=open-sesame;Stream Load Endpoint=http://old;Http Endpoint=https://127.0.0.1:8030"
            },
        };

    [Theory]
    [MemberData(nameof(SecureEndpointConnectionStrings))]
    public async Task SecureStreamLoadEndpointConnectionstringForms_DoNotReportDiagnostic(
        string connectionString
    )
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + WithConnectionStringLiteral(
                        "new DotRocks.Data.Loading.DotRocksStreamLoadClient",
                        connectionString
                    )
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointSetOnBuilderAfterConstruction_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder("Server=127.0.0.1;User ID=root");
                            builder.Password = "open-sesame";
                            builder.StreamLoadEndpoint = "http://127.0.0.1:8030";
                            _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Diagnostic diagnostic = Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
        var sourceText = await diagnostic
            .Location.SourceTree!.GetTextAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(
            "builder.ConnectionString",
            sourceText.ToString(diagnostic.Location.SourceSpan)
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointSetThroughBuilderIndexerAndAdd_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder();
                            builder["Pwd"] = "open-sesame";
                            builder.Add("Stream Load URL", "http://127.0.0.1:8030");
                            _ = new DotRocks.Data.DotRocksConnection(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointPassedToBuilderConstructor_ReportsDiagnosticOnUse()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder(
                                "Server=127.0.0.1;User ID=root;Pwd=open-sesame;StreamLoadEndpoint=http://127.0.0.1:8030");
                            _ = new DotRocks.Data.DotRocksConnection(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task BuilderConstructorPasswordThenEndpointDowngrade_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder(
                                "Server=127.0.0.1;User ID=root;Password=open-sesame;StreamLoadEndpoint=https://safe");
                            builder.StreamLoadEndpoint = "http://127.0.0.1:8030";
                            _ = new DotRocks.Data.DotRocksConnection(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task BuilderConstructorPasswordAndInitializerEndpoint_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            _ = new DotRocks.Data.DotRocksConnectionStringBuilder(
                                "Server=127.0.0.1;User ID=root;Password=open-sesame")
                            {
                                StreamLoadEndpoint = "http://127.0.0.1:8030",
                            };
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task BuilderSwitchedToHttpsBeforeUse_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder();
                            builder.StreamLoadEndpoint = "http://127.0.0.1:8030";
                            builder.Password = "open-sesame";
                            builder.StreamLoadEndpoint = "https://127.0.0.1:8030";
                            _ = new DotRocks.Data.DotRocksConnection(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task PasswordPropertyOfUnrelatedType_DoesNotMakeABuilderInsecure()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal sealed class Options
                    {
                        public string Password { get; set; } = string.Empty;
                    }

                    internal static class Sample
                    {
                        public static void Create()
                        {
                            var builder = new DotRocks.Data.DotRocksConnectionStringBuilder();
                            var options = new Options();
                            options.Password = "open-sesame";
                            builder.StreamLoadEndpoint = "http://127.0.0.1:8030";
                            _ = new DotRocks.Data.DotRocksConnection(builder.ConnectionString);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task EfEntityWithKeyAndNoValueGeneratedNever_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                        {
                            modelBuilder.Entity<Widget>().HasKey(widget => widget.Id);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                    == DotRocksDiagnosticDescriptors.MissingValueGeneratedNeverDiagnosticId
                && diagnostic
                    .GetMessage(CultureInfo.InvariantCulture)
                    .Contains("Id", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task EfEntityWithValueGeneratedNever_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                        {
                            modelBuilder.Entity<Widget>().HasKey(widget => widget.Id);
                            modelBuilder.Entity<Widget>().Property(widget => widget.Id).ValueGeneratedNever();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.MissingValueGeneratedNeverDiagnosticId
        );
    }

    [Fact]
    public async Task CompositeKeyWithOneMissingValueGeneratedNever_ReportsOnlyMissingProperty()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                        public int Category { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                        {
                            modelBuilder.Entity<Widget>().HasKey(widget => new { widget.Id, widget.Category });
                            modelBuilder.Entity<Widget>().Property(widget => widget.Id).ValueGeneratedNever();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Diagnostic diagnostic = Assert.Single(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.MissingValueGeneratedNeverDiagnosticId
        );
        Assert.Contains(
            "Category",
            diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("varbinary")]
    [InlineData("varbinary(256)")]
    public async Task UnsupportedEfBinaryMapping_ReportsDiagnostic(string storeType)
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + $$"""

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                        public byte[] Data { get; set; } = [];
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                        {
                            modelBuilder.Entity<Widget>().Property(widget => widget.Data).HasColumnType("{{storeType}}");
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.UnsupportedBinaryMappingDiagnosticId
        );
    }

    [Fact]
    public async Task VisibleTransactionDoubleCompletion_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Complete(DotRocks.Data.DotRocksTransaction transaction)
                        {
                            transaction.Commit();
                            transaction.Rollback();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.TransactionDoubleCompletionDiagnosticId
        );
    }

    [Theory]
    [InlineData("EnsureCreated")]
    [InlineData("EnsureCreatedAsync")]
    [InlineData("EnsureDeleted")]
    [InlineData("EnsureDeletedAsync")]
    public async Task UnsupportedEfDatabaseCreatorApi_ReportsDiagnostic(string methodName)
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + $$"""

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context)
                        {
                            _ = context.Database.{{methodName}}();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.UnsupportedDatabaseCreatorDiagnosticId
        );
    }

    [Fact]
    public async Task NonEfEnsureCreated_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                """
                internal sealed class Database
                {
                    public bool EnsureCreated() => true;
                }

                internal static class Sample
                {
                    public static void Run(Database database)
                    {
                        _ = database.EnsureCreated();
                    }
                }
                """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.UnsupportedDatabaseCreatorDiagnosticId
        );
    }

    [Theory]
    [InlineData("ExecuteUpdate")]
    [InlineData("ExecuteUpdateAsync")]
    [InlineData("ExecuteDelete")]
    [InlineData("ExecuteDeleteAsync")]
    public async Task RetiredBulkDmlRule_DoesNotReportForExecuteUpdateOrExecuteDelete(
        string methodName
    )
    {
        // DTR0006 shipped in DotRocks.Analyzers 1.0.0 and was retired when DotRocks EF Core
        // gained ExecuteUpdate/ExecuteDelete translation. The id stays reserved; nothing reports it.
        Diagnostic[] diagnostics = await AnalyzeAsync(
                "using Microsoft.EntityFrameworkCore;"
                    + Environment.NewLine
                    + EfStubs
                    + $$"""

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal static class Sample
                    {
                        public static void Run(System.Linq.IQueryable<Widget> widgets)
                        {
                            _ = widgets.{{methodName}}();
                            _ = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.{{methodName}}(widgets);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

#pragma warning disable CS0618 // Type or member is obsolete
        string retiredId = DotRocksDiagnosticDescriptors.UnsupportedBulkDmlDiagnosticId;
#pragma warning restore CS0618
        Assert.Equal("DTR0006", retiredId);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == retiredId);
        Assert.DoesNotContain(
            new UnsupportedEfApiAnalyzer().SupportedDiagnostics,
            descriptor => descriptor.Id == retiredId
        );
    }

    [Fact]
    public async Task RangeChangeFollowedBySaveChanges_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        public Microsoft.EntityFrameworkCore.DbSet<Widget> Widgets { get; } = new();
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context, Widget first, Widget second)
                        {
                            context.Widgets.AddRange(first, second);
                            context.SaveChanges();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task DbContextRangeChangeFollowedBySaveChanges_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context, Widget first, Widget second)
                        {
                            context.AddRange(first, second);
                            context.SaveChanges();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task RangeChangeWithoutSaveChanges_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        public Microsoft.EntityFrameworkCore.DbSet<Widget> Widgets { get; } = new();
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context, Widget first, Widget second)
                        {
                            context.Widgets.AddRange(first, second);
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task RangeChangeAndSaveChangesOnDifferentContexts_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        public Microsoft.EntityFrameworkCore.DbSet<Widget> Widgets { get; } = new();
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext first, SampleContext second, Widget a, Widget b)
                        {
                            first.Widgets.AddRange(a, b);
                            second.SaveChanges();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        // The range change and the save target different DbContext instances, so they never share a
        // unit of work; pairing them would be a false positive.
        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task RangeChangeAndSaveChangesInExclusiveBranches_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        public Microsoft.EntityFrameworkCore.DbSet<Widget> Widgets { get; } = new();
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context, Widget a, Widget b, bool flag)
                        {
                            if (flag)
                            {
                                context.Widgets.AddRange(a, b);
                            }
                            else
                            {
                                context.SaveChanges();
                            }
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        // The range change and the save are in mutually-exclusive branches; at most one runs.
        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task RangeChangeAndSaveChangesOnSameContext_ReportsDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        public Microsoft.EntityFrameworkCore.DbSet<Widget> Widgets { get; } = new();
                    }

                    internal static class Sample
                    {
                        public static void Run(SampleContext context, Widget a, Widget b)
                        {
                            context.Widgets.AddRange(a, b);
                            context.SaveChanges();
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        // Same DbContext, sequential statements: the receiver-identity check must still fire.
        Assert.Contains(
            diagnostics,
            diagnostic =>
                diagnostic.Id == DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId
        );
    }

    [Fact]
    public async Task NonDotRocksTransactionDoubleCompletion_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                """
                internal sealed class Transaction
                {
                    public void Commit() { }
                    public void Rollback() { }
                }

                internal static class Sample
                {
                    public static void Complete(Transaction transaction)
                    {
                        transaction.Commit();
                        transaction.Rollback();
                    }
                }
                """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.TransactionDoubleCompletionDiagnosticId
        );
    }

    [Fact]
    public async Task NonDotRocksInvocationWithInsecureConnectionString_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                """
                internal static class Sample
                {
                    public static void Log(string message) { }

                    public static void Run()
                    {
                        Log(
                            "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=http://127.0.0.1:8030"
                        );
                    }
                }
                """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId
        );
    }

    [Fact]
    public async Task TransactionCompletionInTryCatchBranches_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Complete(DotRocks.Data.DotRocksTransaction transaction)
                        {
                            try
                            {
                                transaction.Commit();
                            }
                            catch
                            {
                                transaction.Rollback();
                                throw;
                            }
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.TransactionDoubleCompletionDiagnosticId
        );
    }

    [Fact]
    public async Task TransactionCompletionInIfElseBranches_DoesNotReportDiagnostic()
    {
        Diagnostic[] diagnostics = await AnalyzeAsync(
                DotRocksStubs
                    + """

                    internal static class Sample
                    {
                        public static void Complete(
                            bool succeeded,
                            DotRocks.Data.DotRocksTransaction transaction
                        )
                        {
                            if (succeeded)
                            {
                                transaction.Commit();
                            }
                            else
                            {
                                transaction.Rollback();
                            }
                        }
                    }
                    """
            )
            .ConfigureAwait(true);

        Assert.DoesNotContain(
            diagnostics,
            diagnostic =>
                diagnostic.Id
                == DotRocksDiagnosticDescriptors.TransactionDoubleCompletionDiagnosticId
        );
    }

    [Fact]
    public async Task AnalyzerPackage_ContainsOnlyAnalyzerAssets()
    {
        string packagePath = await PackAnalyzerAsync().ConfigureAwait(true);

        using ZipArchive archive = await ZipFile
            .OpenReadAsync(packagePath, TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        string[] entries = archive.Entries.Select(entry => entry.FullName).ToArray();

        Assert.Contains("analyzers/dotnet/cs/DotRocks.Analyzers.dll", entries);
        Assert.DoesNotContain(entries, entry => entry.StartsWith("lib/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.StartsWith("ref/", StringComparison.Ordinal));

        ZipArchiveEntry nuspecEntry = Assert.Single(
            entries.Select(entry => archive.GetEntry(entry)),
            entry => entry?.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) == true
        )!;
        using Stream nuspecStream = await nuspecEntry
            .OpenAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        XDocument nuspec = XDocument.Load(nuspecStream);
        Assert.DoesNotContain(
            nuspec.Descendants(),
            element => element.Name.LocalName == "dependency"
        );
    }

    [Fact]
    public async Task AnalyzerConsumerFixture_ReportsExpectedDiagnostics()
    {
        CommandResult result = await BuildConsumerFixtureAsync("DIAGNOSTIC").ConfigureAwait(true);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(
            DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
        Assert.Contains(
            DotRocksDiagnosticDescriptors.MissingValueGeneratedNeverDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
        Assert.Contains(
            DotRocksDiagnosticDescriptors.UnsupportedBinaryMappingDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
        Assert.Contains(
            DotRocksDiagnosticDescriptors.TransactionDoubleCompletionDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
        Assert.Contains(
            DotRocksDiagnosticDescriptors.UnsupportedDatabaseCreatorDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
        // The fixture still calls ExecuteDelete; the retired DTR0006 must not surface from the package.
        Assert.DoesNotContain("DTR0006", result.Output, StringComparison.Ordinal);
        Assert.Contains(
            DotRocksDiagnosticDescriptors.MultiRowSaveChangesDiagnosticId,
            result.Output,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task AnalyzerConsumerFixture_CleanCodeReportsNoDiagnostics()
    {
        CommandResult result = await BuildConsumerFixtureAsync("CLEAN").ConfigureAwait(true);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("DTR000", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_UsesHttps()
    {
        const string source = """
            namespace DotRocks.Data.Loading
            {
                public sealed class DotRocksStreamLoadClient
                {
                    public DotRocksStreamLoadClient(string connectionString) { }
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(
                        "Server=127.0.0.1;User ID=root;Password=secret;Stream Load Endpoint=http://127.0.0.1:8030");
                }
            }
            """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "Stream Load Endpoint=https://127.0.0.1:8030",
            fixedSource,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_ChangesOnlyTheEndpointScheme()
    {
        const string source = """
            namespace DotRocks.Data.Loading
            {
                public sealed class DotRocksStreamLoadClient
                {
                    public DotRocksStreamLoadClient(string connectionString) { }
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(
                        "Password=http://not-the-endpoint;Stream Load Endpoint=http://127.0.0.1:8030");
                }
            }
            """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "\"Password=http://not-the-endpoint;Stream Load Endpoint=https://127.0.0.1:8030\"",
            fixedSource,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("https://not-the-endpoint", fixedSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_HandlesWhitespaceQuotesAndAliases()
    {
        const string source = """
            namespace DotRocks.Data.Loading
            {
                public sealed class DotRocksStreamLoadClient
                {
                    public DotRocksStreamLoadClient(string connectionString) { }
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(
                        "Pwd = 's;e';Http Endpoint = 'http://127.0.0.1:8030'");
                }
            }
            """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "Pwd = 's;e';Http Endpoint = 'https://127.0.0.1:8030'",
            fixedSource,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_FixesTheLiteralBehindALocalVariable()
    {
        const string source = """
            namespace DotRocks.Data.Loading
            {
                public sealed class DotRocksStreamLoadClient
                {
                    public DotRocksStreamLoadClient(string connectionString) { }
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    var connectionString =
                        "Server=127.0.0.1;User ID=root;Password=open-sesame;Stream Load Endpoint=http://127.0.0.1:8030";
                    _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(connectionString);
                }
            }
            """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "Password=open-sesame;Stream Load Endpoint=https://127.0.0.1:8030",
            fixedSource,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_FixesBuilderInitializerEndpointValue()
    {
        const string source = """
            namespace System.Data.Common
            {
                public class DbConnectionStringBuilder { }
            }

            namespace DotRocks.Data
            {
                public sealed class DotRocksConnectionStringBuilder : System.Data.Common.DbConnectionStringBuilder
                {
                    public string Password { get; set; } = string.Empty;

                    public string StreamLoadEndpoint { get; set; } = string.Empty;
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    _ = new DotRocks.Data.DotRocksConnectionStringBuilder
                    {
                        Password = "open-sesame",
                        StreamLoadEndpoint = "http://127.0.0.1:8030",
                    };
                }
            }
            """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "StreamLoadEndpoint = \"https://127.0.0.1:8030\"",
            fixedSource,
            StringComparison.Ordinal
        );
        Assert.Contains("Password = \"open-sesame\"", fixedSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsecureStreamLoadEndpointCodeFix_IsNotOfferedWhenNoLiteralIsLocated()
    {
        const string source = """
            namespace DotRocks.Data.Loading
            {
                public sealed class DotRocksStreamLoadClient
                {
                    public DotRocksStreamLoadClient(string connectionString) { }
                }
            }

            internal static class Sample
            {
                public static void Create()
                {
                    // The diagnostic covers the whole concatenation, which no single literal holds.
                    _ = new DotRocks.Data.Loading.DotRocksStreamLoadClient(
                        "Server=127.0.0.1;Password=open-sesame;" + "Stream Load Endpoint=http://127.0.0.1:8030");
                }
            }
            """;

        (IReadOnlyList<CodeAction> actions, _) = await RegisterCodeFixesAsync(
                source,
                new InsecureStreamLoadEndpointAnalyzer(),
                new InsecureStreamLoadEndpointCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Empty(actions);
    }

    [Fact]
    public async Task EfValueGeneratedNeverCodeFix_AddsPropertyConfiguration()
    {
        string source =
            EfStubs
            + """

                internal sealed class Widget
                {
                    public int Id { get; set; }
                }

                internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                {
                    protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                    {
                        modelBuilder.Entity<Widget>().HasKey(widget => widget.Id);
                    }
                }
                """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new EfValueGeneratedNeverAnalyzer(),
                new EfValueGeneratedNeverCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "modelBuilder.Entity<Widget>().Property(widget => widget.Id).ValueGeneratedNever();",
            fixedSource,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task EfValueGeneratedNeverCodeFix_BlockLambda_InsertsInsideTheLambda()
    {
        string source =
            EfStubs
            + """

                internal sealed class Widget
                {
                    public int Id { get; set; }
                }

                internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                {
                    protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                    {
                        modelBuilder.Entity<Widget>(widget =>
                        {
                            widget.HasKey(widget => widget.Id);
                        });
                    }
                }
                """;

        string fixedSource = await ApplyFirstCodeFixAsync(
                source,
                new EfValueGeneratedNeverAnalyzer(),
                new EfValueGeneratedNeverCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Contains(
            "widget.Property(widget => widget.Id).ValueGeneratedNever();",
            fixedSource,
            StringComparison.Ordinal
        );
        int propertyIndex = fixedSource.IndexOf(
            "widget.Property(widget => widget.Id).ValueGeneratedNever();",
            StringComparison.Ordinal
        );
        int lambdaClose = fixedSource.LastIndexOf("});", StringComparison.Ordinal);
        Assert.True(propertyIndex < lambdaClose);
    }

    [Fact]
    public async Task EfValueGeneratedNeverCodeFix_ExpressionLambda_IsNotOffered()
    {
        string source =
            EfStubs
            + """

                internal sealed class Widget
                {
                    public int Id { get; set; }
                }

                internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                {
                    protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                    {
                        modelBuilder.Entity<Widget>(widget => widget.HasKey(widget => widget.Id));
                    }
                }
                """;

        (IReadOnlyList<CodeAction> actions, _) = await RegisterCodeFixesAsync(
                source,
                new EfValueGeneratedNeverAnalyzer(),
                new EfValueGeneratedNeverCodeFixProvider()
            )
            .ConfigureAwait(true);

        Assert.Empty(actions);
    }

    private static Task<Diagnostic[]> AnalyzeAsync(string source) =>
        AnalyzerTestHarness.AnalyzeAsync(
            source,
            new InsecureStreamLoadEndpointAnalyzer(),
            new EfValueGeneratedNeverAnalyzer(),
            new UnsupportedBinaryMappingAnalyzer(),
            new TransactionCompletionAnalyzer(),
            new UnsupportedEfApiAnalyzer(),
            new MultiRowSaveChangesAnalyzer()
        );

    private static async Task<string> ApplyFirstCodeFixAsync(
        string source,
        DiagnosticAnalyzer analyzer,
        CodeFixProvider codeFixProvider
    )
    {
        (IReadOnlyList<CodeAction> actions, Document document) = await RegisterCodeFixesAsync(
                source,
                analyzer,
                codeFixProvider
            )
            .ConfigureAwait(true);
        CodeAction codeAction = Assert.Single(actions);
        ImmutableArray<CodeActionOperation> operations = await codeAction
            .GetOperationsAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        ApplyChangesOperation applyChanges = Assert.IsType<ApplyChangesOperation>(
            Assert.Single(operations)
        );
        Document? changedDocument = applyChanges.ChangedSolution.GetDocument(document.Id);
        Assert.NotNull(changedDocument);
        SourceText text = await changedDocument!
            .GetTextAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        return text.ToString();
    }

    private static async Task<(
        IReadOnlyList<CodeAction> Actions,
        Document Document
    )> RegisterCodeFixesAsync(
        string source,
        DiagnosticAnalyzer analyzer,
        CodeFixProvider codeFixProvider
    )
    {
        using AdhocWorkspace workspace = new();
        Project project = workspace
            .AddProject("CodeFixTarget", LanguageNames.CSharp)
            .WithCompilationOptions(
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .WithParseOptions(
                CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview)
            );
        foreach (MetadataReference reference in AnalyzerTestHarness.CreateReferences())
        {
            project = project.AddMetadataReference(reference);
        }

        Document document = project.AddDocument("Target.cs", SourceText.From(source));
        Compilation? compilation = await document
            .Project.GetCompilationAsync()
            .ConfigureAwait(true);
        Assert.NotNull(compilation);
        ImmutableArray<Diagnostic> diagnostics = await compilation!
            .WithAnalyzers([analyzer])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(true);
        Diagnostic diagnostic = Assert.Single(diagnostics);

        List<CodeAction> actions = [];
        var context = new CodeFixContext(
            document,
            diagnostic,
            (action, _) => actions.Add(action),
            TestContext.Current.CancellationToken
        );
        await codeFixProvider.RegisterCodeFixesAsync(context).ConfigureAwait(true);
        return (actions, document);
    }

    private static async Task<string> PackAnalyzerAsync()
    {
        string root = FindRepositoryRoot();
        string outputDirectory = Path.Combine(
            Path.GetTempPath(),
            "dotrocks-analyzer-pack-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(outputDirectory);
        string configuration = GetAssemblyConfiguration();
        string projectPath = Path.Combine(
            root,
            "src",
            "DotRocks.Analyzers",
            "DotRocks.Analyzers.csproj"
        );
        CommandResult result = await RunDotnetAsync(
                $"pack \"{projectPath}\" --configuration {configuration} --no-build --output \"{outputDirectory}\""
            )
            .ConfigureAwait(true);

        Assert.Equal(0, result.ExitCode);
        return Assert.Single(Directory.GetFiles(outputDirectory, "DotRocks.Analyzers.*.nupkg"));
    }

    private static Task<CommandResult> BuildConsumerFixtureAsync(string mode)
    {
        string root = FindRepositoryRoot();
        string configuration = GetAssemblyConfiguration();
        string projectPath = Path.Combine(
            root,
            "tests",
            "DotRocks.Analyzers.Tests",
            "Fixtures",
            "AnalyzerConsumer",
            "DotRocks.Analyzers.Consumer.csproj"
        );
        // Use the analyzer built with the solution. Rebuilding the project reference here
        // would overwrite the release DLL with the default assembly version before packing.
        return RunDotnetAsync(
            $"build \"{projectPath}\" --configuration {configuration} --framework net{Environment.Version.Major}.0 --no-dependencies /p:AnalyzerFixtureMode={mode}"
        );
    }

    private static async Task<CommandResult> RunDotnetAsync(string arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.Start();
        string output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(true);
        string error = await process.StandardError.ReadToEndAsync().ConfigureAwait(true);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        return new CommandResult(process.ExitCode, output + error);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DotRocks.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate DotRocks.slnx.");
    }

    private static string GetAssemblyConfiguration() =>
        typeof(DotRocksUsageAnalyzerTests)
            .Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()
            ?.Configuration
        ?? "Debug";

    [Fact]
    public async Task RetiredCompositePrimaryKeyAnalyzer_IsANoOpForCompositeKeys()
    {
        // The DTR0008 analyzer shipped in DotRocks.Analyzers 1.0.1+, so the public type is kept
        // as an obsolete no-op until the next major release. It must load cleanly and report
        // nothing, even for the composite-key shape it formerly flagged.
#pragma warning disable CS0618 // Type or member is obsolete
        var retiredAnalyzer = new EfCompositePrimaryKeyAnalyzer();
#pragma warning restore CS0618

        Diagnostic[] diagnostics = await AnalyzerTestHarness
            .AnalyzeAsync(
                EfStubs
                    + """

                    internal sealed class Widget
                    {
                        public int Id { get; set; }
                        public int Category { get; set; }
                    }

                    internal sealed class SampleContext : Microsoft.EntityFrameworkCore.DbContext
                    {
                        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
                        {
                            modelBuilder.Entity<Widget>().HasKey(widget => new { widget.Id, widget.Category });
                        }
                    }
                    """,
                retiredAnalyzer
            )
            .ConfigureAwait(true);

        Assert.Empty(retiredAnalyzer.SupportedDiagnostics);
        Assert.Empty(diagnostics);
    }

    private const string EfStubs = AnalyzerTestHarness.EfStubs;

    private const string DotRocksStubs = AnalyzerTestHarness.DotRocksStubs;

    private sealed record CommandResult(int ExitCode, string Output);
}
