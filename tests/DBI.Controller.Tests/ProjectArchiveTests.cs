using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Tests;

public sealed class ProjectArchiveTests
{
    [Fact]
    public async Task RestoringACompiledProject_ReproducesProgramAndExcludesLocalData()
    {
        using var dir = new TempWorkspace();
        var projects = dir.NewService();
        var project = projects.CreateNew(dir.Root, "Đóng chai").Project!;
        project.TagTables.Single().Tags.Add(new Tag
        {
            Name = "Sản lượng", DataType = TagDataType.Int, Direction = TagDirection.Memory, Retain = true
        });
        projects.Save();
        File.WriteAllText(dir.At("Generated", "IO.g.cs"), "#error ignore me");
        File.WriteAllText(dir.At("Blocks", "Unused.cs"), "// untracked");
        File.WriteAllText(dir.At("program.dll"), "not an assembly");
        File.WriteAllText(dir.At("events.jsonl"), "log");
        Directory.CreateDirectory(dir.At(".dbistudio"));
        File.WriteAllText(dir.At(".dbistudio", "layout.xml"), "local");
        var builder = new ProjectBuildService(new RoslynCompilerService(), new IoCodeGenerator());
        var built = await builder.BuildAsync(project);
        Assert.True(built.Success);
        string path = dir.At("backup.dbisrc");
        await ProjectArchive.SaveAsync(project, path, built);
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Equal(["Blocks/Main.cs", "source-manifest.json", "Đóng chai.dbiproj"],
                zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        }
        string target = dir.At("Dây chuyền 2");
        var restored = await ProjectArchive.RestoreAsync(path, target);
        Assert.Equal(built.Bundle!.Revision, restored.Revision);
        Assert.Equal(dir.At("Dây chuyền 2", "Đóng chai.dbiproj"), restored.ProjectPath);
        Assert.Equal(File.ReadAllBytes(project.ProjectFilePath), File.ReadAllBytes(restored.ProjectPath));
        Assert.Equal(File.ReadAllBytes(dir.At("Blocks", "Main.cs")), File.ReadAllBytes(Path.Combine(target, "Blocks", "Main.cs")));
        Assert.False(Directory.Exists(Path.Combine(target, "Generated")));
        var opened = dir.NewService().Open(restored.ProjectPath);
        Assert.True(opened.Project!.AllTags().Single().Retain);
        Assert.Equal(built.Bundle.Revision, (await builder.BuildAsync(opened.Project!)).Bundle!.Revision);
        Assert.Same(project, projects.Current);
        await Assert.ThrowsAsync<IOException>(() => ProjectArchive.RestoreAsync(path, target));
    }

    [Fact]
    public async Task DraftBackupRequiresAllDeclaredFilesAndNeverReplacesAGoodArchiveOnFailure()
    {
        using var dir = new TempWorkspace();
        var projects = dir.NewService();
        var project = projects.CreateNew(dir.Root, "Draft").Project!;
        string path = dir.At("Draft.dbisrc");
        string source = dir.At("Blocks", "Main.cs");
        var built = await new ProjectBuildService(new RoslynCompilerService(), new()).BuildAsync(project);
        Assert.True(built.Success);
        File.AppendAllText(source, "\n#error offline draft");
        await ProjectArchive.SaveAsync(project, path);
        byte[] original = File.ReadAllBytes(path);
        var copy = await ProjectArchive.RestoreAsync(path, dir.At("Draft-recovered"));
        Assert.Null(copy.Revision);
        await Assert.ThrowsAsync<IOException>(() => ProjectArchive.SaveAsync(project, path, built));
        project.Description = "Not saved";
        await Assert.ThrowsAsync<IOException>(() => ProjectArchive.SaveAsync(project, path));
        projects.Save();
        await Assert.ThrowsAsync<IOException>(() => ProjectArchive.SaveAsync(project, path, built));
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectArchive.SaveAsync(project, project.ProjectFilePath));
        File.Delete(source);
        await Assert.ThrowsAsync<FileNotFoundException>(() => ProjectArchive.SaveAsync(project, path));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(dir.Root, "*.tmp"));
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("version")]
    [InlineData("size")]
    [InlineData("invalidProject")]
    [InlineData("undeclared")]
    [InlineData("Blocks/../Other.cs")]
    [InlineData("Blocks/aux.cs")]
    [InlineData("Blocks/COM¹.cs")]
    [InlineData("Blocks/test.cs:alt.cs")]
    [InlineData(@"Blocks/..\Other.cs")]
    [InlineData("Blocks/unexpected.dll")]
    [InlineData("../Other.cs")]
    [InlineData("C:/Other.cs")]
    public async Task InvalidArchiveCannotChangeDestinationOrLeaveStagingFolder(string kind)
    {
        using var dir = new TempWorkspace();
        var project = dir.NewService().CreateNew(dir.Root, "Main").Project!;
        string archive = dir.At("Source.dbisrc");
        await ProjectArchive.SaveAsync(project, archive);
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            const string indexName = "source-manifest.json";
            const string fileName = "Blocks/Main.cs";
            var index = zip.GetEntry(indexName)!;
            JsonNode manifest;
            using (var stream = index.Open()) manifest = JsonNode.Parse(stream)!;
            var files = manifest["files"]!.AsArray();
            var block = files.Single(f => (string?)f!["path"] == fileName)!;
            void Add(string path, string value)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(value));
            }
            switch (kind)
            {
                case "checksum": block["sha256"] = new string('0', 64); break;
                case "duplicate": Add("BLOCKS/MAIN.CS", ""); break;
                case "extra": Add("settings.ini", ""); break;
                case "missing": zip.GetEntry(fileName)!.Delete(); break;
                case "version": manifest["format"] = 8; break;
                case "size": block["length"] = 64 * 1024 * 1024; break;
                case "invalidProject":
                    zip.GetEntry("Main.dbiproj")!.Delete();
                    Add("Main.dbiproj", "{}");
                    var meta = files.Single(f => (string?)f!["path"] == "Main.dbiproj")!;
                    meta["length"] = 2;
                    meta["sha256"] = Convert.ToHexString(SHA256.HashData("{}"u8));
                    break;
                case "undeclared":
                    Add("Blocks/Extra.cs", "");
                    files.Add(new JsonObject { ["path"] = "Blocks/Extra.cs", ["length"] = 0,
                        ["sha256"] = Convert.ToHexString(SHA256.HashData([])) });
                    break;
                default:
                    zip.GetEntry(fileName)!.Delete();
                    Add(kind, "");
                    block["path"] = kind;
                    block["length"] = 0;
                    block["sha256"] = Convert.ToHexString(SHA256.HashData([]));
                    break;
            }
            index.Delete();
            Add(indexName, manifest.ToJsonString());
        }
        string target = dir.At("Recovered");
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectArchive.RestoreAsync(archive, target));
        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(dir.At("Other.cs")));
        Assert.Empty(Directory.GetDirectories(dir.Root, ".dbi-restore-*"));
        Assert.True(File.Exists(project.ProjectFilePath));
    }
}
