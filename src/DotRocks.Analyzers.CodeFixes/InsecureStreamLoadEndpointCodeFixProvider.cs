using System.Collections.Immutable;
using System.Composition;
using DotRocks.Analyzers.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotRocks.Analyzers.CodeFixes;

/// <summary>
/// Code fix provider for insecure Stream Load endpoints.
/// </summary>
[ExportCodeFixProvider(
    LanguageNames.CSharp,
    Name = nameof(InsecureStreamLoadEndpointCodeFixProvider)
)]
[Shared]
public sealed class InsecureStreamLoadEndpointCodeFixProvider : CodeFixProvider
{
    private const string HttpScheme = "http://";
    private const string HttpsScheme = "https://";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
    [DotRocksDiagnosticDescriptors.InsecureStreamLoadEndpointDiagnosticId];

    /// <inheritdoc />
    public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        Document document = context.Document;
        SyntaxNode? root = await document
            .GetSyntaxRootAsync(context.CancellationToken)
            .ConfigureAwait(false);
        SemanticModel? model = await document
            .GetSemanticModelAsync(context.CancellationToken)
            .ConfigureAwait(false);
        if (root is null || model is null)
        {
            return;
        }

        foreach (Diagnostic diagnostic in context.Diagnostics)
        {
            LiteralExpressionSyntax? literal = await FindStringLiteralAsync(
                    root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true),
                    model,
                    context.CancellationToken
                )
                .ConfigureAwait(false);
            if (literal is null)
            {
                continue;
            }

            string value = literal.Token.ValueText;
            if (!TryLocateHttpScheme(value, out int schemeIndex))
            {
                continue;
            }

            context.RegisterCodeFix(
                CodeAction.Create(
                    "Use HTTPS Stream Load endpoint",
                    cancellationToken =>
                        ReplaceLiteralAsync(document, literal, schemeIndex, cancellationToken),
                    nameof(InsecureStreamLoadEndpointCodeFixProvider)
                ),
                diagnostic
            );
        }
    }

    // The diagnostic sits on a string literal, or on the local or constant that holds one.
    private static async Task<LiteralExpressionSyntax?> FindStringLiteralAsync(
        SyntaxNode node,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        if (node.FirstAncestorOrSelf<LiteralExpressionSyntax>() is { } literal)
        {
            return literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal : null;
        }

        if (
            model.GetSymbolInfo(node, cancellationToken).Symbol
                is { DeclaringSyntaxReferences.Length: > 0 } symbol
            && await symbol
                .DeclaringSyntaxReferences[0]
                .GetSyntaxAsync(cancellationToken)
                .ConfigureAwait(false)
                is VariableDeclaratorSyntax
                {
                    Initializer.Value: LiteralExpressionSyntax initializer
                }
        )
        {
            return initializer.IsKind(SyntaxKind.StringLiteralExpression) ? initializer : null;
        }

        return null;
    }

    // A connection string has its scheme changed only at the Stream Load endpoint value: a
    // password that happens to contain "http://" is left untouched. A bare endpoint, as assigned
    // in a builder initializer, is the value itself.
    private static bool TryLocateHttpScheme(string value, out int schemeIndex)
    {
        if (ConnectionStringText.TryGetStreamLoadEndpoint(value, out ConnectionStringEntry entry))
        {
            schemeIndex = entry.ValueIndex;
            return ConnectionStringText.IsHttpEndpoint(entry.Value);
        }

        string trimmed = value.TrimStart();
        schemeIndex = value.Length - trimmed.Length;
        return trimmed.StartsWith(HttpScheme, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<Document> ReplaceLiteralAsync(
        Document document,
        LiteralExpressionSyntax literal,
        int schemeIndex,
        CancellationToken cancellationToken
    )
    {
        SyntaxNode? root = await document
            .GetSyntaxRootAsync(cancellationToken)
            .ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        string updated = literal
            .Token.ValueText.Remove(schemeIndex, HttpScheme.Length)
            .Insert(schemeIndex, HttpsScheme);
        LiteralExpressionSyntax replacement = SyntaxFactory
            .LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(updated))
            .WithTriviaFrom(literal);
        return document.WithSyntaxRoot(root.ReplaceNode(literal, replacement));
    }
}
