using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DBI.Controller.Studio.Core.Services.CodeAnalysis;

/// <summary>Phân giải tên IO tại vị trí chèn và khi hiển thị giá trị ngay trong hàm.</summary>
internal static class IoReferences
{
    public static string? AtCaret(string text, int offset)
    {
        var root = CSharpSyntaxTree.ParseText(text, ControllerCompilation.ParseOptions).GetRoot();
        var parent = root.FindToken(Math.Clamp(offset, 0, text.Length)).Parent;
        foreach (var parameters in Scopes(parent))
        {
            var choices = parameters.Where(IsIoContainer).Take(2).ToArray();
            if (choices.Length == 1) return choices[0].Identifier.Text;
            if (choices.Length > 1) return null;
        }
        return "IO";
    }

    public static bool IsContainer(IdentifierNameSyntax id)
    {
        string name = id.Identifier.ValueText;
        foreach (var parameters in Scopes(id))
            foreach (var parameter in parameters)
                if (parameter.Identifier.ValueText == name) return IsIoContainer(parameter);
        return name == "IO";
    }

    private static IEnumerable<SeparatedSyntaxList<ParameterSyntax>> Scopes(SyntaxNode? node)
    {
        for (; node != null; node = node.Parent)
            switch (node)
            {
                case LocalFunctionStatementSyntax local:
                    yield return local.ParameterList.Parameters;
                    if (local.Modifiers.Any(SyntaxKind.StaticKeyword)) yield break;
                    break;
                case ParenthesizedLambdaExpressionSyntax lambda:
                    yield return lambda.ParameterList.Parameters;
                    if (lambda.Modifiers.Any(SyntaxKind.StaticKeyword)) yield break;
                    break;
                case BaseMethodDeclarationSyntax method:
                    yield return method.ParameterList.Parameters;
                    yield break;
            }
    }

    private static bool IsIoContainer(ParameterSyntax parameter)
    {
        var type = parameter.Type;
        if (type is NullableTypeSyntax optional) type = optional.ElementType;
        return !parameter.Identifier.IsMissing && type?.GetLastToken().ValueText == "IOContainer";
    }
}
