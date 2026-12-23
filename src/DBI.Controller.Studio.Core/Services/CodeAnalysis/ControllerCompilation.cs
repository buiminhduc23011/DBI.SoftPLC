using System.Collections.Immutable;
using System.Text;
using DBI.Controller.Core.Interfaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DBI.Controller.Studio.Core.Services.CodeAnalysis;

/// <summary>Chung một bộ SDK và framework cho editor, compiler và builder đã cài đặt.</summary>
internal static class ControllerCompilation
{
    private const string Prefix = "ControllerSdk/";
    public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp14);
    public static readonly CSharpCompilationOptions Options = new(
        OutputKind.DynamicallyLinkedLibrary, deterministic: true, nullableContextOptions: NullableContextOptions.Enable);

    private static readonly Lazy<ImmutableArray<MetadataReference>> CachedReferences = new(ReadReferences);
    public static ImmutableArray<MetadataReference> References => CachedReferences.Value;
    public static ImmutableArray<StudioSourceFile> Sources { get; } = ReadSources().ToImmutableArray();

    private static IEnumerable<StudioSourceFile> ReadSources()
    {
        yield return new StudioSourceFile("sdk/global_usings.g.cs", """
            global using global::System;
            global using global::System.Collections.Generic;
            global using global::System.IO;
            global using global::System.Linq;
            global using global::System.Threading;
            global using global::System.Threading.Tasks;
            """);

        var assembly = typeof(ControllerCompilation).Assembly;
        foreach (string resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!resource.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            yield return new StudioSourceFile("sdk/" + resource[Prefix.Length..], reader.ReadToEnd());
        }
    }

    private static ImmutableArray<MetadataReference> ReadReferences()
    {
        // Không liên kết chương trình điều khiển với WPF, Studio hoặc các DLL driver.
        // IOContainer partial cần bộ nguồn SDK ở trên, tuyệt đối không tham chiếu SDK.dll.
        // Tên API thuộc .NETCore.App được lấy khi build. Desktop lẫn CLI không thể vô tình
        // nhận API chỉ có trong WindowsDesktop.App, Roslyn hay một gói NuGet của Studio.
        using var stream = typeof(ControllerCompilation).Assembly.GetManifestResourceStream("ReferenceNames.txt")
            ?? throw new InvalidDataException("Không tìm thấy danh sách tham chiếu của Runtime.");
        using var names = new StreamReader(stream, Encoding.UTF8);
        var framework = names.ReadToEnd().Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name == "System.Private.CoreLib.dll" || framework.Contains(name);
            })
            .Append(typeof(IMemoryImage).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal);
        return paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToImmutableArray();
    }

    internal static CompileDiagnostic MapDiagnostic(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.GetLineSpan();
        return new CompileDiagnostic(
            diagnostic.Id,
            diagnostic.Severity switch
            {
                DiagnosticSeverity.Error => CompileDiagnosticSeverity.Error,
                DiagnosticSeverity.Warning => CompileDiagnosticSeverity.Warning,
                _ => CompileDiagnosticSeverity.Info
            },
            diagnostic.GetMessage(),
            string.IsNullOrWhiteSpace(span.Path) ? "(generated)" : span.Path.Replace('\\', '/'),
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1);
    }
}
