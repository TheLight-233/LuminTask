using System;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LuminThread.Analyzer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

namespace LuminThread.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(LuminTaskCodeFixProvider)), Shared]
public sealed class LuminTaskCodeFixProvider : CodeFixProvider
{
    private static readonly ImmutableArray<DiagnosticAnalyzer> Analyzers =
        ImmutableArray.Create<DiagnosticAnalyzer>(new LuminTaskContractAnalyzer());

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create("LUM1001", "LUM1003", "LUM1005");

    // Applying individually checked fixes together can consume the same handle twice.
    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var token = context.CancellationToken;
        var root = await context.Document.GetSyntaxRootAsync(token).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(token).ConfigureAwait(false);
        if (root == null || model == null) return;

        foreach (var diagnostic in context.Diagnostics)
        {
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            (SyntaxNode original, SyntaxNode replacement, string title, string key)? edit = diagnostic.Id switch
            {
                "LUM1003" when node is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "Result"
                    => (access, AwaitResult(access),
                        "Await the LuminTask result", "AwaitResult"),
                "LUM1005" when node is AssignmentExpressionSyntax assignment
                    && assignment.Parent is ExpressionStatementSyntax
                    && model.GetOperation(assignment.Left, token) is IDiscardOperation
                    => (assignment, Forget(assignment.Right.WithoutTrailingTrivia())
                        .WithLeadingTrivia(assignment.OperatorToken.TrailingTrivia.AddRange(assignment.Right.GetLeadingTrivia())),
                        "Consume the LuminTask with Forget()", "ForgetTask"),
                "LUM1001" when node is ExpressionSyntax expression && expression.Parent is ExpressionStatementSyntax
                    => (expression, Forget(expression.WithoutLeadingTrivia().WithoutTrailingTrivia()),
                        "Consume the LuminTask with Forget()", "ForgetTask"),
                "LUM1001" when node is VariableDeclaratorSyntax declaration
                    => UnusedLocal(declaration, model, token),
                _ => null
            };
            if (edit is not { } change) continue;

            var scope = change.original.Ancestors().FirstOrDefault(n =>
                n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax
                    or AnonymousFunctionExpressionSyntax);
            if (scope == null || change.original.DescendantTrivia().Any(t => t.IsDirective)) continue;

            var marker = new SyntaxAnnotation();
            var replacement = change.replacement.WithLeadingTrivia(change.original.GetLeadingTrivia()
                    .AddRange(change.replacement.GetLeadingTrivia()))
                .WithTrailingTrivia(change.original.GetTrailingTrivia())
                .WithAdditionalAnnotations(Formatter.Annotation);
            var updatedScope = scope.ReplaceNode(change.original, replacement).WithAdditionalAnnotations(marker);
            var updatedRoot = root.ReplaceNode(scope, updatedScope);
            var candidate = context.Document.WithSyntaxRoot(updatedRoot);
            var candidateModel = await candidate.GetSemanticModelAsync(token).ConfigureAwait(false);
            if (candidateModel == null) continue;
            var candidateRoot = await candidateModel.SyntaxTree.GetRootAsync(token).ConfigureAwait(false);
            var candidateScope = candidateRoot.GetAnnotatedNodes(marker).Single();
            if (!await RemovesDiagnosticSafely(model, scope, candidateModel, candidateScope, diagnostic, token)
                .ConfigureAwait(false)) continue;

            context.RegisterCodeFix(CodeAction.Create(change.title, _ => Task.FromResult(candidate), change.key), diagnostic);
        }
    }

    private static InvocationExpressionSyntax Forget(ExpressionSyntax value) =>
        SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression("global::LuminThread.LuminTaskExtensions.Forget"),
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(value))));

    private static ParenthesizedExpressionSyntax Parenthesize(ExpressionSyntax expression) =>
        SyntaxFactory.ParenthesizedExpression(expression);

    private static ExpressionSyntax AwaitResult(MemberAccessExpressionSyntax access)
    {
        var receiver = access.Expression.WithoutLeadingTrivia().WithTrailingTrivia(
            access.Expression.GetTrailingTrivia().AddRange(access.OperatorToken.LeadingTrivia)
                .AddRange(access.OperatorToken.TrailingTrivia).AddRange(access.Name.GetLeadingTrivia()));
        if (receiver is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax
            or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax))
            receiver = Parenthesize(receiver);
        return Parenthesize(SyntaxFactory.AwaitExpression(receiver)
            .WithAwaitKeyword(SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space)));
    }

    private static (SyntaxNode, SyntaxNode, string, string)? UnusedLocal(VariableDeclaratorSyntax local,
        SemanticModel model, CancellationToken token)
    {
        if (local.Initializer == null || local.Parent is not VariableDeclarationSyntax { Variables.Count: 1 } ||
            local.Parent.Parent is not LocalDeclarationStatementSyntax statement || statement.UsingKeyword.RawKind != 0 ||
            statement.Parent is not BlockSyntax block || model.GetDeclaredSymbol(local, token) is not ILocalSymbol symbol ||
            block.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
                id.Identifier.ValueText == symbol.Name && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, token).Symbol, symbol)))
            return null;

        var consume = SyntaxFactory.ExpressionStatement(Forget(SyntaxFactory.IdentifierName(local.Identifier.WithoutTrivia())))
            .WithAdditionalAnnotations(Formatter.Annotation);
        var updated = block.WithStatements(block.Statements.Insert(block.Statements.IndexOf(statement) + 1, consume))
            .WithoutLeadingTrivia().WithoutTrailingTrivia();
        return (block, updated, "Consume the LuminTask with Forget()", "ForgetTask");
    }

    private static async Task<bool> RemovesDiagnosticSafely(SemanticModel before, SyntaxNode beforeScope,
        SemanticModel after, SyntaxNode afterScope, Diagnostic diagnostic, CancellationToken token)
    {
        var oldDiagnostics = await ReadDiagnostics(before, beforeScope, token).ConfigureAwait(false);
        var newDiagnostics = await ReadDiagnostics(after, afterScope, token).ConfigureAwait(false);
        var remaining = oldDiagnostics.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
        foreach (var item in newDiagnostics)
        {
            var key = Key(item);
            if (!remaining.TryGetValue(key, out int count) || count == 0) return false;
            remaining[key] = count - 1;
        }
        return remaining.TryGetValue(Key(diagnostic), out int removed) && removed > 0;
    }

    private static async Task<ImmutableArray<Diagnostic>> ReadDiagnostics(SemanticModel model, SyntaxNode scope,
        CancellationToken token)
    {
        var contracts = await model.Compilation.WithAnalyzers(Analyzers)
            .GetAnalyzerSemanticDiagnosticsAsync(model, scope.Span, token).ConfigureAwait(false);
        return contracts.AddRange(model.GetDiagnostics(scope.Span, token).Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    private static (string, string) Key(Diagnostic diagnostic) => (diagnostic.Id, diagnostic.GetMessage());
}
