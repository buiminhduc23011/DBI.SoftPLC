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
                yield return Issue("DBI003", $"{member.Name} phải hoàn tất đồng bộ. async void có thể tiếp tục ghi sau khi Runtime đóng chu kỳ.",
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
                        yield return Issue("DBI101", "lock có thể làm trễ chu kỳ khi luồng khác đang giữ khóa.", wait.LockKeyword.GetLocation());
                    if (node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Result" } property &&
                        model.GetSymbolInfo(property, ct).Symbol is IPropertySymbol result &&
                        result.ContainingType.Name is "Task" or "ValueTask" &&
                        result.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks")
                        yield return Issue("DBI101", "Đọc Result trong luồng quét có thể chờ tác vụ chưa hoàn tất.", property.Name.GetLocation());
                    if (node is BaseObjectCreationExpressionSyntax create &&
                        model.GetSymbolInfo(create, ct).Symbol is IMethodSymbol constructor &&
                        constructor.ContainingNamespace.ToDisplayString() == "DBI.Controller.SDK.Primitives")
                        yield return Issue("DBI103",
                            $"{constructor.ContainingType.Name} được tạo trong vòng quét. Dùng trường của lớp để giữ trạng thái giữa các chu kỳ.",
                            create.GetLocation());
                    if (node is not InvocationExpressionSyntax call ||
                        model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol invoked) continue;
                    if (SymbolEqualityComparer.Default.Equals(invoked.ContainingAssembly, compilation.Assembly))
                    {
                        if (invoked.IsAsync && invoked.ReturnsVoid)
                            yield return Issue("DBI003", $"Hàm {invoked.Name} là async void. Vòng quét không thể chờ hàm trả về.",
                                call.GetLocation(), CompileDiagnosticSeverity.Error);
                        else if (invoked.IsAsync)
                            yield return Issue("DBI104", $"Tác vụ {invoked.Name} có thể tiếp tục sau khi chu kỳ đã kết thúc.", call.GetLocation());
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
                        "DBI101" => "có thể chặn vòng quét. Dùng bộ định thời hoặc chia công việc thành nhiều bước.",
                        "DBI102" => "thực hiện I/O trong vòng quét. Tách truy cập thiết bị, tệp hoặc console khỏi Execute.",
                        _ => "tạo công việc ngoài chu kỳ. Kiểm tra tác vụ còn chạy sau STOP và quyền truy cập I/O."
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
