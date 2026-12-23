using System.Collections.Concurrent;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Core.Services;

public sealed record CodeTagReference(int Line, string TagName);
public sealed record CodeOverlayMarker(int Line, string TagName, string DisplayValue);

public sealed class LiveCodeOverlayService
{
    private readonly ConcurrentDictionary<string, TagValueUpdate> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string> _resolveName;

    public LiveCodeOverlayService(Func<string, string>? resolveName = null) =>
        _resolveName = resolveName ?? (name => name);

    public IReadOnlyList<CodeTagReference> Analyze(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, ControllerCompilation.ParseOptions);
        var lines = tree.GetText().Lines;
        var references = new List<CodeTagReference>();
        // Cả mã đang gõ dở (IO.A chưa có dấu kết thúc) cũng cần hiển thị đúng.
        foreach (var receiver in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var dot = receiver.Identifier.GetNextToken();
            if (!dot.IsKind(SyntaxKind.DotToken) || !IoReferences.IsContainer(receiver)) continue;
            var previous = receiver.Identifier.GetPreviousToken();
            if (previous.IsKind(SyntaxKind.DotToken) && !previous.GetPreviousToken().IsKind(SyntaxKind.ThisKeyword))
                continue;
            var name = dot.GetNextToken();
            if (!name.IsKind(SyntaxKind.IdentifierToken)) continue;
            references.Add(new(lines.GetLineFromPosition(name.SpanStart).LineNumber + 1, _resolveName(name.ValueText)));
        }
        return references;
    }

    public void Apply(TagValueUpdate update) => _values[update.TagName] = update;
    public bool TryGetValue(string tagName, out TagValueUpdate update) => _values.TryGetValue(tagName, out update!);
    public void Clear() => _values.Clear();

    /// <summary>Builds the small inline markers for the currently visible editor range.</summary>
    public IReadOnlyList<CodeOverlayMarker> BuildVisibleMarkers(
        IReadOnlyList<CodeTagReference> references, int firstVisibleLine, int lastVisibleLine)
    {
        if (lastVisibleLine < firstVisibleLine) return Array.Empty<CodeOverlayMarker>();
        var markers = new List<CodeOverlayMarker>();
        foreach (var reference in references)
            if (reference.Line >= firstVisibleLine && reference.Line <= lastVisibleLine &&
                _values.TryGetValue(reference.TagName, out var update))
                markers.Add(new(reference.Line, reference.TagName, Format(update.ValueJson)));
        return markers;
    }

    private static string Format(string json)
    {
        if (json.Equals("true", StringComparison.OrdinalIgnoreCase)) return "TRUE";
        if (json.Equals("false", StringComparison.OrdinalIgnoreCase)) return "FALSE";
        return json;
    }
}
