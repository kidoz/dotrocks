using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace DotRocks.Analyzers.Infrastructure;

/// <summary>A connection-string keyword assigned to a DotRocks connection-string builder.</summary>
internal readonly struct ConnectionStringKeywordAssignment
{
    public ConnectionStringKeywordAssignment(
        string keyword,
        ExpressionSyntax value,
        ExpressionSyntax target
    )
    {
        Keyword = keyword;
        Value = value;
        Target = target;
    }

    /// <summary>Gets the canonical DotRocks keyword, as defined by <see cref="ConnectionStringText"/>.</summary>
    public string Keyword { get; }

    /// <summary>Gets the expression the keyword is assigned.</summary>
    public ExpressionSyntax Value { get; }

    /// <summary>Gets the expression that evaluates to the builder.</summary>
    public ExpressionSyntax Target { get; }
}

/// <summary>
/// Recognizes the source forms that assign a connection-string keyword to a
/// <c>DotRocksConnectionStringBuilder</c>: an object-initializer or property assignment
/// (<c>builder.Password = "…"</c>), an indexer assignment (<c>builder["Pwd"] = "…"</c>), and a
/// two-argument <c>builder.Add("Password", "…")</c>. Symbols are resolved through the semantic
/// model, so an unrelated type with a <c>Password</c> property is never mistaken for the builder.
/// </summary>
internal static class ConnectionStringBuilderSyntax
{
    private const string BuilderMetadataName = "DotRocks.Data.DotRocksConnectionStringBuilder";

    // The indexer and Add are declared by the base class every builder derives from.
    private const string BaseBuilderMetadataName = "System.Data.Common.DbConnectionStringBuilder";

    private const string PasswordProperty = "Password";

    private const string StreamLoadEndpointProperty = "StreamLoadEndpoint";

    private const string AddMethodName = "Add";

    /// <summary>
    /// Reads <paramref name="node"/>, an assignment or an invocation, as a keyword assignment to a
    /// connection-string builder.
    /// </summary>
    public static bool TryGetKeywordAssignment(
        SyntaxNodeAnalysisContext context,
        SyntaxNode node,
        out ConnectionStringKeywordAssignment assignment
    )
    {
        switch (node)
        {
            case AssignmentExpressionSyntax simple
                when simple.IsKind(SyntaxKind.SimpleAssignmentExpression):
                return TryGetAssignedKeyword(context, simple.Left, simple.Right, out assignment);
            case InvocationExpressionSyntax invocation:
                return TryGetAddedKeyword(context, invocation, out assignment);
            default:
                assignment = default;
                return false;
        }
    }

    private static bool TryGetAssignedKeyword(
        SyntaxNodeAnalysisContext context,
        ExpressionSyntax left,
        ExpressionSyntax right,
        out ConnectionStringKeywordAssignment assignment
    )
    {
        if (context.SemanticModel.GetSymbolInfo(left).Symbol is not IPropertySymbol property)
        {
            assignment = default;
            return false;
        }

        string keyword;
        if (property.IsIndexer)
        {
            if (
                !AnalyzerSyntaxHelpers.IsNamedType(property.ContainingType, BaseBuilderMetadataName)
                || left is not ElementAccessExpressionSyntax elementAccess
                || elementAccess.ArgumentList.Arguments.Count != 1
                || !TryResolveKeyword(
                    context,
                    elementAccess.ArgumentList.Arguments[0].Expression,
                    out keyword
                )
            )
            {
                assignment = default;
                return false;
            }
        }
        else if (
            !AnalyzerSyntaxHelpers.IsNamedType(property.ContainingType, BuilderMetadataName)
            || !TryResolveProperty(property.Name, out keyword)
        )
        {
            assignment = default;
            return false;
        }

        assignment = new ConnectionStringKeywordAssignment(
            keyword,
            right,
            GetTarget(left) ?? right
        );
        return true;
    }

    private static bool TryGetAddedKeyword(
        SyntaxNodeAnalysisContext context,
        InvocationExpressionSyntax invocation,
        out ConnectionStringKeywordAssignment assignment
    )
    {
        if (
            context.SemanticModel.GetSymbolInfo(invocation).Symbol
                is not IMethodSymbol { Name: AddMethodName, Parameters.Length: 2 } method
            || !AnalyzerSyntaxHelpers.IsNamedType(method.ContainingType, BaseBuilderMetadataName)
            || invocation.ArgumentList.Arguments.Count != 2
            || !TryResolveKeyword(
                context,
                invocation.ArgumentList.Arguments[0].Expression,
                out string keyword
            )
        )
        {
            assignment = default;
            return false;
        }

        assignment = new ConnectionStringKeywordAssignment(
            keyword,
            invocation.ArgumentList.Arguments[1].Expression,
            GetTarget(invocation.Expression) ?? invocation.ArgumentList.Arguments[1].Expression
        );
        return true;
    }

    // The builder expression: the instance of a member access or element access, or the object
    // creation that owns an object initializer.
    private static ExpressionSyntax? GetTarget(ExpressionSyntax assigned)
    {
        switch (assigned)
        {
            case MemberAccessExpressionSyntax memberAccess:
                return memberAccess.Expression;
            case ElementAccessExpressionSyntax elementAccess
                when elementAccess.Expression is not { IsMissing: true }:
                return elementAccess.Expression;
            default:
                return
                    assigned.Parent
                        is InitializerExpressionSyntax { Parent: ExpressionSyntax owner }
                    ? owner
                    : null;
        }
    }

    private static bool TryResolveProperty(string propertyName, out string keyword)
    {
        switch (propertyName)
        {
            case PasswordProperty:
                keyword = ConnectionStringText.PasswordKeyword;
                return true;
            case StreamLoadEndpointProperty:
                keyword = ConnectionStringText.StreamLoadEndpointKeyword;
                return true;
            default:
                keyword = string.Empty;
                return false;
        }
    }

    private static bool TryResolveKeyword(
        SyntaxNodeAnalysisContext context,
        ExpressionSyntax keyExpression,
        out string keyword
    )
    {
        if (AnalyzerSyntaxHelpers.GetConstantString(context, keyExpression) is { } key)
        {
            return ConnectionStringText.TryResolveKeyword(key, out keyword);
        }

        keyword = string.Empty;
        return false;
    }
}
