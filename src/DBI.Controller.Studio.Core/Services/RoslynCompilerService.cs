using System.Text;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace DBI.Controller.Studio.Core.Services;

public sealed class RoslynCompilerService : IProjectCompiler
{
    public Task<CompileResult> CompileAsync(CompileRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => Compile(request, cancellationToken), cancellationToken);
    }

    private static CompileResult Compile(CompileRequest request, CancellationToken ct)
    {
        var trees = request.Sources.Select(s => new StudioSourceFile(s.Path, s.Text))
            .Concat(ControllerCompilation.Sources)
            .Select(s => CSharpSyntaxTree.ParseText(
                SourceText.From(s.Text.Replace("\r\n", "\n", StringComparison.Ordinal), Encoding.UTF8), ControllerCompilation.ParseOptions,
                path: s.AbsolutePath.Replace('\\', '/'), cancellationToken: ct));

        var compilation = CSharpCompilation.Create(
            request.AssemblyName, trees, ControllerCompilation.References,
            ControllerCompilation.Options.WithOptimizationLevel(request.Optimization == CompileOptimizationLevel.Release
                ? OptimizationLevel.Release : OptimizationLevel.Debug));

        using var assembly = new MemoryStream();
        var emit = compilation.Emit(assembly,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded), cancellationToken: ct);
        var diagnostics = emit.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Hidden)
            .Select(ControllerCompilation.MapDiagnostic).ToList();

        if (emit.Success)
        {
            var contract = compilation.GetTypeByMetadataName(typeof(IControllerProgramContract).FullName!);
            var controllers = compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, ct)
                .OfType<INamedTypeSymbol>()
                .Where(t => !t.IsAbstract && t.AllInterfaces.Contains(contract!, SymbolEqualityComparer.Default)).ToArray();
            if (controllers.Length != 1 || controllers[0].IsGenericType ||
                !controllers[0].InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public))
            {
                diagnostics.Add(new CompileDiagnostic("DBI001", CompileDiagnosticSeverity.Error,
                    "Exactly one concrete ControllerProgram class with a public parameterless constructor is required.",
                    "(project)", 1, 1));
                return new CompileResult(false, null, null, diagnostics);
            }
            if (request.MainFile is { } path && !controllers[0].DeclaringSyntaxReferences.Any(r =>
                    r.SyntaxTree.FilePath.Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.Add(new CompileDiagnostic("DBI002", CompileDiagnosticSeverity.Error,
                    $"Main block must contain the {controllers[0].Name} class implementing ControllerProgram.",
                    path, 1, 1));
                return new CompileResult(false, null, null, diagnostics);
            }
            diagnostics.AddRange(ScanCodeAnalysis.Check(compilation, controllers[0], contract!, ct));
            if (diagnostics.Any(d => d.Severity == CompileDiagnosticSeverity.Error))
                return new CompileResult(false, null, null, diagnostics);
        }

        return new CompileResult(emit.Success, emit.Success ? assembly.ToArray() : null, null, diagnostics);
    }
}
