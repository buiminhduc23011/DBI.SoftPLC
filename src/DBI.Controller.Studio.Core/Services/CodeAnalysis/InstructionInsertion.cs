using DBI.Controller.Studio.Core.ViewModels;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DBI.Controller.Studio.Core.Services.CodeAnalysis;

/// <summary>Chèn một trường có trạng thái ở cấp lớp và một lời gọi tại ranh giới câu lệnh.</summary>
internal sealed record InstructionInsertion(string Source, int Selection, string Instance)
{
    private const string ChooseMethod = "Place the cursor inside a scan method of the class, such as Execute or Scan.";
    private const string ChooseLine = "Select a blank line or statement boundary inside the scan method before inserting a block.";

    public static bool TryCreate(string text, int offset, TaskCardItem card,
        out InstructionInsertion? result, out string reason)
    {
        result = null;
        reason = ChooseMethod;
        var root = CSharpSyntaxTree.ParseText(text, ControllerCompilation.ParseOptions).GetRoot();
        if (root.ContainsDiagnostics && root.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            reason = "Fix syntax errors in the block before inserting an instruction.";
            return false;
        }
        // Không chèn vào hàm static, lambda, khối khởi tạo hay thân lớp lồng khác.
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Parent is ClassDeclarationSyntax && m.Body != null &&
                !m.Modifiers.Any(SyntaxKind.StaticKeyword) && m.Body.OpenBraceToken.Span.End <= offset &&
                offset <= m.Body.CloseBraceToken.SpanStart).ToList();
        if (methods.Count != 1)
        {
            var hint = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(m => m.Parent is ClassDeclarationSyntax && m.Body != null &&
                    !m.Modifiers.Any(SyntaxKind.StaticKeyword) && m.Identifier.ValueText is "Execute" or "Scan")
                .Take(2).ToArray();
            if (hint.Length == 1)
            {
                var body = hint[0].Body!;
                int line = body.CloseBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                reason = $"Place the cursor inside {hint[0].Identifier.ValueText}, e.g. before }} on line {line}, then select {card.Code}.";
            }
            return false;
        }
        var method = methods[0];
        var owner = (ClassDeclarationSyntax)method.Parent!;
        var scope = method.Body!.DescendantNodesAndSelf().OfType<BlockSyntax>()
            .Where(b => b.OpenBraceToken.Span.End <= offset && offset <= b.CloseBraceToken.SpanStart)
            .Last();
        if (scope.Ancestors().TakeWhile(n => n != method)
            .Any(n => n is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)) return false;
        reason = ChooseLine;
        if (scope.Statements.Any(s => s.SpanStart < offset && offset < s.Span.End)) return false;
        var trivia = root.FindTrivia(offset);
        // Bấm vào chú thích gợi ý của mẫu cũng chèn lệnh ngay dưới chú thích.
        if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) &&
            trivia.ToString() is "// Write control logic here" or "// Basic control example:")
            offset = trivia.Span.End;
        if (trivia.SpanStart < offset && offset < trivia.Span.End &&
            !trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia)) return false;
        if (root.ContainsDirectives && root.DescendantTrivia().Any(t => t.IsDirective &&
            t.SpanStart > owner.OpenBraceToken.SpanStart && t.SpanStart < offset)) return false;
        if (scope.Statements.LastOrDefault(s => s.Span.End <= offset) is
            ReturnStatementSyntax or ThrowStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax or GotoStatementSyntax)
            return false;

        // Bảo toàn CRLF, tab và comment của người dùng. Không định dạng lại cả tệp.
        string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        int Start(int at) => at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1;
        string Indent(int at)
        {
            int start = Start(at);
            int i = start;
            while (i < at && text[i] is ' ' or '\t') i++;
            return text[start..i];
        }

        var names = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
            .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
        string field = card.Variable;
        for (int i = 2; names.Contains(field); ++i) field = card.Variable + i;
        string unit = Indent(method.SpanStart).Contains('\t') || Indent(offset).Contains('\t') ? "\t" : "    ";
        string memberIndent = Indent(owner.SpanStart) + unit;
        if (Start(method.SpanStart) > owner.OpenBraceToken.Span.End)
            memberIndent = Indent(method.SpanStart);
        string bodyIndent = Indent(scope.OpenBraceToken.SpanStart) + unit;
        if (scope == method.Body) bodyIndent = memberIndent + unit;
        if (scope.Statements.FirstOrDefault(s => Start(s.SpanStart) > scope.OpenBraceToken.Span.End) is { } sample)
            bodyIndent = Indent(sample.SpanStart);

        int fieldAt = owner.OpenBraceToken.Span.End;
        // Không chuyển chú thích cuối dòng của dấu { sang trường vừa tạo.
        var opening = owner.OpenBraceToken.TrailingTrivia;
        if (opening.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia))) fieldAt = owner.OpenBraceToken.FullSpan.End;
        string declaration = (fieldAt == owner.OpenBraceToken.Span.End ? nl : "") +
            memberIndent + card.Declaration(field) + nl;
        if (fieldAt == owner.OpenBraceToken.Span.End) declaration += memberIndent;

        int lineStart = Start(offset);
        int eol = text.IndexOfAny(['\r', '\n'], offset);
        if (eol < 0) eol = text.Length;
        string before = text[lineStart..offset];
        string after = text[offset..eol];
        int callAt = string.IsNullOrWhiteSpace(before) ? lineStart : offset;
        int callEnd = string.IsNullOrWhiteSpace(after) ? eol : offset;
        string prefix = (string.IsNullOrWhiteSpace(before) ? "" : nl) + bodyIndent;
        string nextIndent = after.TrimStart().StartsWith('}') ? Indent(scope.OpenBraceToken.SpanStart) : bodyIndent;
        string suffix = string.IsNullOrWhiteSpace(after) ? "" : nl + (callAt == lineStart ? before : nextIndent);
        string call = card.Invocation(field);
        string changed = (text[..callAt] + prefix + call + suffix + text[callEnd..]).Insert(fieldAt, declaration);
        int select = callAt + declaration.Length + prefix.Length + call.IndexOf("false", StringComparison.Ordinal);
        // Chặn cả trường hợp lồng trong chỉ thị biên dịch hoặc trivia mà vị trí trỏ không tạo ra lời gọi.
        var check = CSharpSyntaxTree.ParseText(changed, ControllerCompilation.ParseOptions).GetRoot();
        if (check.ContainsDiagnostics && check.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
            !check.FindToken(select).IsKind(SyntaxKind.FalseKeyword)) return false;
        result = new(changed, select, field);
        reason = "";
        return true;
    }
}
