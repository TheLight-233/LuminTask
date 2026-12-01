using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LuminThread.Analyzer;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LuminTaskContractAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(ContractDiagnostics.UnconsumedTask, ContractDiagnostics.DoubleConsumedTask,
            ContractDiagnostics.ResultAccess, ContractDiagnostics.UncompletedSource, ContractDiagnostics.DiscardedTask,
            ContractDiagnostics.DoubleCompletedSource, ContractDiagnostics.FieldStoredTask,
            ContractDiagnostics.UnusedRentedSource, ContractDiagnostics.InternalError);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterSyntaxNodeAction(static ctx =>
        {
            foreach (var diagnostic in ContractEngine.AnalyzeMethod(ctx.Node, ctx.SemanticModel))
                ctx.ReportDiagnostic(diagnostic);
        }, SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.DestructorDeclaration,
            SyntaxKind.OperatorDeclaration, SyntaxKind.ConversionOperatorDeclaration,
            SyntaxKind.GetAccessorDeclaration, SyntaxKind.SetAccessorDeclaration, SyntaxKind.InitAccessorDeclaration,
            SyntaxKind.AddAccessorDeclaration, SyntaxKind.RemoveAccessorDeclaration, SyntaxKind.LocalFunctionStatement,
            SyntaxKind.SimpleLambdaExpression, SyntaxKind.ParenthesizedLambdaExpression, SyntaxKind.AnonymousMethodExpression);
        context.RegisterSyntaxNodeAction(static ctx =>
        {
            foreach (var diagnostic in ContractEngine.AnalyzeField(ctx.Node, ctx.SemanticModel))
                ctx.ReportDiagnostic(diagnostic);
        }, SyntaxKind.FieldDeclaration);
    }
}
