using System.Collections.Immutable;
using DotRocks.Analyzers.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace DotRocks.Analyzers.Driver;

/// <summary>
/// Reports source-visible HTTP Stream Load endpoints used with credentials.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InsecureStreamLoadEndpointAnalyzer : DiagnosticAnalyzer
{
    private const string BuilderMetadataName = "DotRocks.Data.DotRocksConnectionStringBuilder";

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpoint];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(
            AnalyzeObjectCreation,
            SyntaxKind.ObjectCreationExpression
        );
        context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        context.RegisterSyntaxNodeAction(AnalyzeBlock, SyntaxKind.Block);
    }

    private static void AnalyzeObjectCreation(SyntaxNodeAnalysisContext context)
    {
        var objectCreation = (ObjectCreationExpressionSyntax)context.Node;
        ITypeSymbol? type = context.SemanticModel.GetTypeInfo(objectCreation).Type;

        if (AnalyzerSyntaxHelpers.IsConnectionStringConsumer(type))
        {
            foreach (ArgumentSyntax argument in objectCreation.ArgumentList?.Arguments ?? [])
            {
                ReportIfInsecureConnectionString(context, argument.Expression);
            }
        }

        if (
            AnalyzerSyntaxHelpers.IsNamedType(type, BuilderMetadataName)
            && objectCreation.Initializer is not null
        )
        {
            BuilderState state = BuilderState.FromCreation(context, objectCreation);
            if (state.EndpointExpression is { } endpoint && state.HasPassword)
            {
                Report(context, endpoint);
            }
        }
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;

        // Only inspect calls into DotRocks APIs. Without this gate the analyzer would flag any
        // method anywhere (e.g. a logging call) whose argument happens to contain a connection
        // string, producing false positives that break consumer builds under warnings-as-errors.
        ISymbol? target = context.SemanticModel.GetSymbolInfo(invocation).Symbol;
        if (!AnalyzerSyntaxHelpers.IsDotRocksSymbol(target))
        {
            return;
        }

        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
        {
            ReportIfInsecureConnectionString(context, argument.Expression);
        }
    }

    private static void AnalyzeBlock(SyntaxNodeAnalysisContext context)
    {
        var block = (BlockSyntax)context.Node;
        Dictionary<string, string> localConnectionStrings = CollectLocalStringValues(
            context,
            block
        );
        Dictionary<string, BuilderState> localBuilders = CollectLocalBuilders(context, block);
        if (localConnectionStrings.Count == 0 && localBuilders.Count == 0)
        {
            return;
        }

        // One pass in source order, so a builder is judged by the keywords assigned to it before
        // each use of its connection string.
        foreach (SyntaxNode node in block.DescendantNodes())
        {
            if (
                localBuilders.Count > 0
                && node is AssignmentExpressionSyntax or InvocationExpressionSyntax
            )
            {
                ApplyKeywordAssignment(context, node, localBuilders);
            }

            ReportIfInsecureArgument(context, node, localConnectionStrings, localBuilders);
        }
    }

    private static Dictionary<string, string> CollectLocalStringValues(
        SyntaxNodeAnalysisContext context,
        BlockSyntax block
    )
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (
            VariableDeclaratorSyntax variable in block
                .DescendantNodes()
                .OfType<VariableDeclaratorSyntax>()
        )
        {
            if (
                variable.Initializer?.Value is { } valueExpression
                && AnalyzerSyntaxHelpers.GetConstantString(context, valueExpression) is { } value
            )
            {
                values[variable.Identifier.ValueText] = value;
            }
        }

        return values;
    }

    private static Dictionary<string, BuilderState> CollectLocalBuilders(
        SyntaxNodeAnalysisContext context,
        BlockSyntax block
    )
    {
        var builders = new Dictionary<string, BuilderState>(StringComparer.Ordinal);
        foreach (
            VariableDeclaratorSyntax variable in block
                .DescendantNodes()
                .OfType<VariableDeclaratorSyntax>()
        )
        {
            if (
                variable.Initializer?.Value is ObjectCreationExpressionSyntax objectCreation
                && AnalyzerSyntaxHelpers.IsNamedType(
                    context.SemanticModel.GetTypeInfo(objectCreation).Type,
                    BuilderMetadataName
                )
            )
            {
                builders[variable.Identifier.ValueText] = BuilderState.FromCreation(
                    context,
                    objectCreation
                );
            }
        }

        return builders;
    }

    private static void ApplyKeywordAssignment(
        SyntaxNodeAnalysisContext context,
        SyntaxNode node,
        Dictionary<string, BuilderState> localBuilders
    )
    {
        if (
            ConnectionStringBuilderSyntax.TryGetKeywordAssignment(context, node, out var assignment)
            && assignment.Target is IdentifierNameSyntax identifier
            && localBuilders.TryGetValue(identifier.Identifier.ValueText, out BuilderState? state)
        )
        {
            state.Apply(context, node);
        }
    }

    private static void ReportIfInsecureArgument(
        SyntaxNodeAnalysisContext context,
        SyntaxNode node,
        Dictionary<string, string> localConnectionStrings,
        Dictionary<string, BuilderState> localBuilders
    )
    {
        ArgumentListSyntax? argumentList;
        if (node is InvocationExpressionSyntax { ArgumentList: var invocationArguments } invocation)
        {
            if (
                !AnalyzerSyntaxHelpers.IsDotRocksSymbol(
                    context.SemanticModel.GetSymbolInfo(invocation).Symbol
                )
            )
            {
                return;
            }

            argumentList = invocationArguments;
        }
        else if (
            node is ObjectCreationExpressionSyntax { ArgumentList: var creationArguments } creation
            && AnalyzerSyntaxHelpers.IsConnectionStringConsumer(
                context.SemanticModel.GetTypeInfo(creation).Type
            )
        )
        {
            argumentList = creationArguments;
        }
        else
        {
            return;
        }

        foreach (ArgumentSyntax argument in argumentList?.Arguments ?? [])
        {
            ReportIfInsecureLocalConnectionString(
                context,
                localConnectionStrings,
                argument.Expression
            );
            ReportIfInsecureBuilderConnectionString(context, localBuilders, argument.Expression);
        }
    }

    private static void ReportIfInsecureLocalConnectionString(
        SyntaxNodeAnalysisContext context,
        Dictionary<string, string> localConnectionStrings,
        ExpressionSyntax expression
    )
    {
        if (
            expression is IdentifierNameSyntax identifier
            && localConnectionStrings.TryGetValue(
                identifier.Identifier.ValueText,
                out string? value
            )
            && ConnectionStringText.IsInsecureStreamLoadConnectionString(value)
        )
        {
            Report(context, expression);
        }
    }

    private static void ReportIfInsecureBuilderConnectionString(
        SyntaxNodeAnalysisContext context,
        Dictionary<string, BuilderState> localBuilders,
        ExpressionSyntax expression
    )
    {
        if (
            expression is MemberAccessExpressionSyntax memberAccess
            && string.Equals(
                memberAccess.Name.Identifier.ValueText,
                "ConnectionString",
                StringComparison.Ordinal
            )
            && memberAccess.Expression is IdentifierNameSyntax builderIdentifier
            && localBuilders.TryGetValue(
                builderIdentifier.Identifier.ValueText,
                out BuilderState? state
            )
            && state.EndpointExpression is not null
            && state.HasPassword
        )
        {
            Report(context, expression);
        }
    }

    private static void ReportIfInsecureConnectionString(
        SyntaxNodeAnalysisContext context,
        ExpressionSyntax expression
    )
    {
        if (
            AnalyzerSyntaxHelpers.GetConstantString(context, expression) is { } connectionString
            && ConnectionStringText.IsInsecureStreamLoadConnectionString(connectionString)
        )
        {
            Report(context, expression);
        }
    }

    private static void Report(SyntaxNodeAnalysisContext context, SyntaxNode node)
    {
        context.ReportDiagnostic(
            Diagnostic.Create(
                DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpoint,
                node.GetLocation()
            )
        );
    }

    // The keyword values assigned to one builder in source. Only constant values are tracked;
    // anything else clears the endpoint, because its scheme is unknown.
    private sealed class BuilderState
    {
        public ExpressionSyntax? EndpointExpression { get; private set; }

        public bool HasPassword { get; private set; }

        public static BuilderState FromCreation(
            SyntaxNodeAnalysisContext context,
            ObjectCreationExpressionSyntax objectCreation
        )
        {
            var state = new BuilderState();

            // A connection string passed to the constructor already carries its keyword values.
            // Track them independently: a secure initial endpoint can later be replaced by HTTP.
            if (
                objectCreation.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } argument
                && AnalyzerSyntaxHelpers.GetConstantString(context, argument)
                    is { } connectionString
            )
            {
                state.HasPassword = ConnectionStringText.TryGetPassword(connectionString, out _);
                if (
                    ConnectionStringText.TryGetStreamLoadEndpoint(
                        connectionString,
                        out ConnectionStringEntry entry
                    ) && ConnectionStringText.IsHttpEndpoint(entry.Value)
                )
                {
                    state.EndpointExpression = argument;
                }
            }

            if (objectCreation.Initializer is not null)
            {
                foreach (ExpressionSyntax expression in objectCreation.Initializer.Expressions)
                {
                    state.Apply(context, expression);
                }
            }

            return state;
        }

        public void Apply(SyntaxNodeAnalysisContext context, SyntaxNode node)
        {
            if (
                !ConnectionStringBuilderSyntax.TryGetKeywordAssignment(
                    context,
                    node,
                    out ConnectionStringKeywordAssignment assignment
                )
            )
            {
                return;
            }

            string? constant = AnalyzerSyntaxHelpers.GetConstantString(context, assignment.Value);
            if (assignment.Keyword == ConnectionStringText.PasswordKeyword)
            {
                HasPassword =
                    constant is { } password && ConnectionStringText.HasNonWhitespace(password);
            }
            else if (assignment.Keyword == ConnectionStringText.StreamLoadEndpointKeyword)
            {
                EndpointExpression =
                    constant is { } endpoint && ConnectionStringText.IsHttpEndpoint(endpoint)
                        ? assignment.Value
                        : null;
            }
        }
    }
}
