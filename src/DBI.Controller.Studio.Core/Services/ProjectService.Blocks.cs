using System.Text.Json;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DBI.Controller.Studio.Core.Services;

public partial class ProjectService
{
    // Tạo, đổi tên và xóa khối thay đổi cả cây tệp lẫn danh mục. Ghi riêng phần
    // danh mục để không vô tình lưu những thay đổi đang nhập trên tab khác.
    private void CommitBlocks(DbiProject project)
    {
        RequireUnchangedProject();
        var persisted = JsonSerializer.Deserialize<DbiProject>(_diskJson!, JsonOptions)!;
        persisted.ProjectFilePath = project.ProjectFilePath;
        persisted.Blocks = project.Blocks;
        WriteProjectFile(persisted);
        CheckDirty();
    }

    public ProjectLoadResult AddBlock(NewBlockRequest request)
    {
        var project = Current ?? throw new InvalidOperationException("No project is open.");
        var error = ValidateNewBlockName(project, request.Name, request.Kind, currentBlock: null);
        if (error != null) return new(null, [error]);

        var block = new CodeBlock
        {
            Name = request.Name.Trim(), Kind = request.Kind,
            FileName = $"{BlocksFolder}/{request.Name.Trim()}.cs", Comment = request.Comment.Trim()
        };
        if (!TryResolveBlock(project, block.FileName, out var path) || File.Exists(path))
            return ProjectLoadResult.Failed($"File '{block.FileName}' already exists or path is invalid.");

        RequireUnchangedProject();
        var text = BlockTemplates.For(block.Kind, block.Name);
        AtomicFile.WriteText(path, text, overwrite: false);
        project.Blocks.Add(block);
        try { CommitBlocks(project); }
        catch
        {
            project.Blocks.Remove(block);
            if (File.Exists(path) && File.ReadAllText(path) == text) File.Delete(path);
            throw;
        }
        return new(project, []);
    }

    public ProjectLoadResult RenameBlock(CodeBlock block, string newName)
    {
        var project = Current ?? throw new InvalidOperationException("No project is open.");
        ArgumentNullException.ThrowIfNull(block);
        newName = newName.Trim();
        var error = ValidateNewBlockName(project, newName, block.Kind, block);
        if (error != null) return new(null, [error]);
        var oldName = block.Name;
        var oldFile = block.FileName;
        var relative = $"{BlocksFolder}/{newName}.cs";
        if (!project.Blocks.Contains(block) || !TryResolveBlock(project, oldFile, out string source) ||
            !TryResolveBlock(project, relative, out string destination) || !File.Exists(source))
            return ProjectLoadResult.Failed("Valid block file not found.");
        bool sameFile = source.Equals(destination, StringComparison.OrdinalIgnoreCase);
        if (!sameFile && File.Exists(destination))
            return ProjectLoadResult.Failed($"File '{relative}' already exists.");

        RequireUnchangedProject();
        var edits = FindReferences(project, source, oldName, newName);
        var undo = new Stack<Action>();
        try
        {
            foreach (var (path, original, updated) in edits)
            {
                if (File.ReadAllText(path) != original)
                    throw new IOException($"File '{path}' changed externally. Please reopen the project.");
                if (updated == original) continue;
                AtomicFile.WriteText(path, updated);
                undo.Push(() =>
                {
                    if (File.ReadAllText(path) == updated) AtomicFile.WriteText(path, original);
                });
            }
            if (source != destination)
            {
                File.Move(source, destination);
                undo.Push(() => File.Move(destination, source));
            }
            block.Name = newName;
            block.FileName = relative;
            CommitBlocks(project);
        }
        catch
        {
            block.Name = oldName;
            block.FileName = oldFile;
            while (undo.TryPop(out var revert)) revert();
            throw;
        }
        return new(project, []);
    }

    private static IReadOnlyList<(string Path, string Before, string After)> FindReferences(
        DbiProject project, string source, string oldName, string newName)
    {
        var trees = new List<SyntaxTree>();
        foreach (var block in project.Blocks)
        {
            if (!TryResolveBlock(project, block.FileName, out var path) || !File.Exists(path) ||
                new FileInfo(path).Length > MaxSourceBytes)
                throw new IOException($"Verify file '{block.FileName}' before renaming.");
            trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(path), ControllerCompilation.ParseOptions, path));
        }
        var compilation = CSharpCompilation.Create("BlockRename", trees,
            ControllerCompilation.References, ControllerCompilation.Options);
        var tree = trees.Single(t => t.FilePath.Equals(source, StringComparison.OrdinalIgnoreCase));
        var declaration = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(d => d.Identifier.ValueText == oldName);
        if (declaration == null) return []; // Tên tệp có thể khác tên lớp do người dùng tự viết.
        var type = compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration);
        if (type == null) throw new InvalidOperationException("Unable to resolve the class to rename.");
        var edits = new List<(string, string, string)>();
        foreach (var file in trees)
        {
            var model = compilation.GetSemanticModel(file);
            var root = file.GetRoot();
            bool IsReference(SyntaxToken token)
            {
                if (token.ValueText != oldName) return false;
                ISymbol? symbol = token.Parent switch
                {
                    TypeDeclarationSyntax d when token == d.Identifier => model.GetDeclaredSymbol(d),
                    ConstructorDeclarationSyntax d when token == d.Identifier => model.GetDeclaredSymbol(d)?.ContainingType,
                    DestructorDeclarationSyntax d when token == d.Identifier => model.GetDeclaredSymbol(d)?.ContainingType,
                    SimpleNameSyntax id when token == id.Identifier => model.GetSymbolInfo(id).Symbol,
                    _ => null
                };
                if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor) symbol = ctor.ContainingType;
                return SymbolEqualityComparer.Default.Equals(type, symbol?.OriginalDefinition);
            }
            var updated = root.ReplaceTokens(root.DescendantTokens().Where(IsReference),
                (token, _) => SyntaxFactory.Identifier(newName).WithTriviaFrom(token));
            edits.Add((file.FilePath, root.ToFullString(), updated.ToFullString()));
        }
        return edits;
    }

    public void DeleteBlock(CodeBlock block)
    {
        var project = Current ?? throw new InvalidOperationException("No project is open.");
        int index = project.Blocks.IndexOf(block);
        if (index < 0 || !TryResolveBlock(project, block.FileName, out string path))
            throw new InvalidOperationException("Block does not belong to the current project.");
        RequireUnchangedProject();

        string? backup = null;
        if (File.Exists(path))
        {
            var studio = new DirectoryInfo(Path.Combine(project.ProjectDirectory, StudioFolder));
            var trash = new DirectoryInfo(Path.Combine(studio.FullName, "Trash"));
            if (studio.LinkTarget != null || trash.LinkTarget != null)
                throw new IOException("Deleted block backup folder must not be a symbolic link.");
            trash.Create();
            backup = Path.Combine(trash.FullName, $"{Guid.NewGuid():N}-{Path.GetFileName(path)}");
            File.Move(path, backup);
        }
        project.Blocks.RemoveAt(index);
        try { CommitBlocks(project); }
        catch
        {
            project.Blocks.Insert(index, block);
            if (backup != null) File.Move(backup, path);
            throw;
        }
    }
}
