using DBI.Controller.Studio.Core.Services;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--restore", var archive, var folder])
{
    try
    {
        var restored = await ProjectArchive.RestoreAsync(archive, folder);
        Console.WriteLine(restored.ProjectPath);
        Console.WriteLine($"Bản nguồn · {restored.Revision ?? "chưa Build"}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Khôi phục thất bại · {ex.Message}");
        return 1;
    }
}
if (args.Length < 3)
{
    Console.WriteLine("DBI.Controller.Builder <project.dbiproj> <SDK/Runtime> <output.zip|.exe|.dbiplc|.dbisrc> [output2 ...]");
    Console.WriteLine("DBI.Controller.Builder --restore <source.dbisrc> <new-folder>");
    return 2;
}

try
{
    var projects = new ProjectService();
    var opened = projects.Open(args[0], remember: false);
    if (opened.Project is not { } project)
        throw new InvalidDataException(string.Join(Environment.NewLine, opened.Issues));
    var builder = new ProjectBuildService(new RoslynCompilerService(), new IoCodeGenerator());
    var result = await builder.BuildAsync(project);
    foreach (var issue in result.Issues) Console.WriteLine(issue);
    foreach (var item in result.Diagnostics)
        Console.WriteLine($"{item.FilePath}({item.Line},{item.Column}) {item.Severity} {item.Id} · {item.Message}");
    if (result.Bundle is null) return 1;
    Console.WriteLine($"{project.Name} · {result.Bundle.Revision}");
    var packages = new ControllerPackageBuilder();
    foreach (string output in args.Skip(2))
    {
        projects.RequireUnchangedProject();
        if (Path.GetExtension(output).Equals(ProjectArchive.Extension, StringComparison.OrdinalIgnoreCase))
            await ProjectArchive.SaveAsync(project, output, result);
        else
            await packages.ExportAsync(result.Bundle, args[1], output, new Progress<string>(Console.WriteLine));
        Console.WriteLine(Path.GetFullPath(output));
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Build thất bại · {ex.Message}");
    return 1;
}
