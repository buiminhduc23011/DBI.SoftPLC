using DBI.Controller.Core.Interfaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DBI.Controller.Studio.Core.Services.CodeAnalysis;

/// <summary>
/// Kiểm tra các callback PLC và các hàm người dùng được gọi trực tiếp từ Execute.
/// Không thực thi chương trình và không suy đoán đích của delegate hoặc lời gọi động.
/// </summary>
internal static class ScanCodeAnalysis
{
    internal static IEnumerable<CompileDiagnostic> Check(CSharpCompilation compilation,
        INamedTypeSymbol controller, INamedTypeSymbol contract, CancellationToken ct)
    {
        var queue = new Queue<IMethodSymbol>();
        var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        void Visit(IMethodSymbol method)
        {
            var original = (method.ReducedFrom ?? method).OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(original.ContainingAssembly, compilation.Assembly) &&
                visited.Add(original)) queue.Enqueue(original);
        }

        foreach (var member in contract.GetMembers().OfType<IMethodSymbol>())
        {
            if (controller.FindImplementationForInterfaceMember(member) is not IMethodSymbol implementation) continue;
            // FindImplementation... có thể trả về phương thức virtual trên lớp ControllerProgram.
            var method = MostDerived(controller, implementation);
            if (method.IsAsync && method.Locations.FirstOrDefault(l => l.IsInSource) is { } location)
                yield return Issue("DBI003", $"{member.Name} must complete synchronously. async void may continue writing after the Runtime closes the scan cycle.",
                    location, CompileDiagnosticSeverity.Error);
            else if (member.Name == nameof(IControllerProgramContract.Execute)) Visit(method);
        }

        while (queue.TryDequeue(out var method))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var source in method.DeclaringSyntaxReferences)
            {
                var declaration = source.GetSyntax(ct);
                var model = compilation.GetSemanticModel(source.SyntaxTree);
                foreach (var node in declaration.DescendantNodes(n =>
                    n == declaration || n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (node is LockStatementSyntax wait)
                        yield return Issue("DBI101", "lock may delay the scan cycle while another thread holds the lock.", wait.LockKeyword.GetLocation());
                    if (node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Result" } property &&
                        model.GetSymbolInfo(property, ct).Symbol is IPropertySymbol result &&
                        result.ContainingType.Name is "Task" or "ValueTask" &&
                        result.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks")
                        yield return Issue("DBI101", "Reading Result in the scan loop may block on an incomplete task.", property.Name.GetLocation());
                    if (node is BaseObjectCreationExpressionSyntax create &&
                        model.GetSymbolInfo(create, ct).Symbol is IMethodSymbol constructor &&
                        constructor.ContainingNamespace.ToDisplayString() == "DBI.Controller.SDK.Primitives")
                        yield return Issue("DBI103",
                            $"{constructor.ContainingType.Name} is instantiated inside the scan loop. Use a class field to preserve state across cycles.",
                            create.GetLocation());
                    if (node is not InvocationExpressionSyntax call ||
                        model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol invoked) continue;
                    if (SymbolEqualityComparer.Default.Equals(invoked.ContainingAssembly, compilation.Assembly))
                    {
                        if (invoked.IsAsync && invoked.ReturnsVoid)
                            yield return Issue("DBI003", $"Method {invoked.Name} is async void. The scan loop cannot await its completion.",
                                call.GetLocation(), CompileDiagnosticSeverity.Error);
                        else if (invoked.IsAsync)
                            yield return Issue("DBI104", $"Task {invoked.Name} may continue running after the scan cycle ends.", call.GetLocation());
                        else Visit(invoked);
                        continue;
                    }
                    string? type = invoked.ContainingType?.Name;
                    string name = invoked.Name;
                    string ns = invoked.ContainingNamespace?.ToDisplayString() ?? "";
                    string? code = (ns, type, name) switch
                    {
                        ("System.Threading", "Thread", "Sleep" or "Join" or "SpinWait") or
                        ("System.Threading", "Monitor", "Wait" or "Enter") or
                        ("System.Threading", _, "Wait" or "WaitOne" or "WaitAny" or "WaitAll") or
                        ("System.Threading.Tasks", "Task", "Wait" or "WaitAll" or "WaitAny") or
                        ("System.Runtime.CompilerServices", "TaskAwaiter" or "ValueTaskAwaiter", "GetResult") => "DBI101",
                        ("System.IO", "File" or "Directory" or "FileInfo" or "DirectoryInfo" or "FileStream", _) or
                        ("System", "Console", "Write" or "WriteLine" or "Read" or "ReadKey" or "ReadLine") or
                        ("System.Net.Sockets", "Socket" or "NetworkStream" or "TcpClient" or "UdpClient", _) or
                        ("System.Net.Http", "HttpClient", _) => "DBI102",
                        ("System.Threading.Tasks", "Task", "Run" or "Delay") or
                        ("System.Threading.Tasks", "TaskFactory", "StartNew") or
                        ("System.Threading", "Thread", "Start") or
                        ("System.Threading", "ThreadPool", "QueueUserWorkItem") => "DBI104",
                        _ => null
                    };
                    if (code == null) continue;
                    string message = code switch
                    {
                        "DBI101" => "may block the scan loop. Use a timer or split the work into steps.",
                        "DBI102" => "performs I/O in the scan loop. Keep device, file, or console access out of Execute.",
                        _ => "schedules work outside the scan cycle. Verify behavior after STOP and I/O access."
                    };
                    yield return Issue(code, $"{type}.{name} {message}", call.GetLocation());
                }
            }
        }
    }

    private static IMethodSymbol MostDerived(INamedTypeSymbol type, IMethodSymbol method)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(method.Name).OfType<IMethodSymbol>())
                for (var m = candidate; m != null; m = m.OverriddenMethod)
                    if (SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, method.OriginalDefinition))
                        return candidate;
        }
        return method;
    }

    private static CompileDiagnostic Issue(string id, string message, Location location,
        CompileDiagnosticSeverity severity = CompileDiagnosticSeverity.Warning)
    {
        var span = location.GetLineSpan();
        return new(id, severity, message, span.Path.Replace('\\', '/'),
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
    }
}
