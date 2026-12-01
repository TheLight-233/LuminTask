using System.Collections.Immutable;
using System.Composition.Hosting;
using System.Runtime.Loader;
using LuminThread.Analyzer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LuminTaskAnalyzerTests;

internal static class CodeFixTests
{
    internal static async Task<int> Run(string? packagedProvider)
    {
        string path = Path.GetFullPath(packagedProvider ?? Path.Combine(AppContext.BaseDirectory, "LuminTask.CodeFixes.dll"));
        var loadContext = new AssemblyLoadContext("LuminTask code fix fixture");
        var assembly = loadContext.LoadFromAssemblyPath(path);
        if (!string.Equals(path, assembly.Location, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unexpected provider path: {assembly.Location}");
        using var composition = new ContainerConfiguration()
            .WithAssembly(assembly).CreateContainer();
        var provider = composition.GetExport<CodeFixProvider>();
        await Check(provider, "async Task", "_ = /* keep */ GetTask();", "LUM1005", "Forget", "/* keep */");
        await Check(provider, "async Task", "GetTask();", "LUM1001", "Forget");
        await Check(provider, "async Task", "var t = GetTask();", "LUM1001", "Forget");
        await Check(provider, "async Task", "var t = GetTask(); _ = t;", "LUM1005", "Forget");
        await Check(provider, "async Task", "var t = GetTask(); Use(t.Result);", "LUM1003", "await");
        await Check(provider, "async Task", "var t = GetTask(); await t; Use(t.Result);", "LUM1003");
        await Check(provider, "void", "var t = GetTask(); Use(t.Result);", "LUM1003");
        await Check(provider, "async Task", "var _ = GetTask(); _ = GetTask(); await _;", "LUM1005");
        await Check(provider, "async Task", "var t = GetTask(); if (Flag()) await t;", "LUM1001");
        Console.WriteLine("Code fixes passed 9 MEF, compile and ownership checks.");
        return 0;
    }

    private static async Task Check(CodeFixProvider provider, string signature, string body, string id,
        string? expected = null, string? comment = null)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("fixture", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithMetadataReferences(Program.References(withReference: true));
        var document = project.AddDocument("fixture.cs", $$"""
            using System.Threading.Tasks;
            using LuminThread;
            class Fixture
            {
                static LuminTask<int> GetTask() => LuminTask.FromResult(42);
                static void Use(int n) {}
                static bool Flag() => true;
                {{signature}} Test() { {{body}} }
            }
            """);
        var diagnostics = await Diagnostics(document);
        var diagnostic = diagnostics.FirstOrDefault(d => d.Id == id)
            ?? throw new InvalidOperationException($"Expected {id} for '{body}': {string.Join(", ", diagnostics.Select(d => d.Id))}");
        var actions = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic,
            (action, _) => actions.Add(action), CancellationToken.None));
        if (expected == null)
        {
            if (actions.Count != 0) throw new InvalidOperationException($"Unexpected fix for {body}");
            return;
        }

        var operation = (await actions.Single().GetOperationsAsync(CancellationToken.None))
            .OfType<ApplyChangesOperation>().Single();
        var changed = operation.ChangedSolution.GetDocument(document.Id)!;
        string code = (await changed.GetTextAsync()).ToString();
        if (!code.Contains(expected) || comment != null && !code.Contains(comment))
            throw new InvalidOperationException(code);
        var errors = (await Diagnostics(changed)).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
    }

    private static async Task<ImmutableArray<Diagnostic>> Diagnostics(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync())!;
        return await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new LuminTaskContractAnalyzer()))
            .GetAllDiagnosticsAsync();
    }
}
