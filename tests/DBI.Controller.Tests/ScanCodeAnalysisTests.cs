using DBI.Controller.Core.Models;
using DBI.Controller.Runtime.Loading;
using DBI.Controller.Studio.Core.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DBI.Controller.Tests;

public class ScanCodeAnalysisTests
{
    private static Task<CompileResult> CompileAsync(string methods, string? helper = null)
    {
        var source = $$"""
            using DBI.Controller.SDK;
            using DBI.Controller.SDK.Primitives;
            namespace UserProgram;
            public sealed class Main : ControllerProgram
            {
                {{methods}}
            }
            """;
        List<CompileSourceFile> files = [new("Blocks/Main.cs", source)];
        if (helper != null) files.Add(new("Blocks/Helper.cs", "namespace UserProgram;\n" + helper));
        return new RoslynCompilerService().CompileAsync(new(files, "TestLogic", CompileOptimizationLevel.Release));
    }

    [Theory]
    [InlineData("public override async void Execute() { await Task.Yield(); }")]
    [InlineData("public override void Execute() {} public override async void OnStart() { await Task.Yield(); }")]
    [InlineData("public override void Execute() {} public override async void OnStop() { await Task.Yield(); }")]
    [InlineData("public override void Execute() => Run(); async void Run() { await Task.Yield(); }")]
    [InlineData("public override void Execute() { async void Late() { await Task.Yield(); } Late(); }")]
    public async Task AsyncVoidCannotControlAnImagePastTheEndOfTheCallback(string methods)
    {
        var build = await CompileAsync(methods);
        var reason = Assert.Single(build.Diagnostics, d => d.Id == "DBI003");
        Assert.Equal(CompileDiagnosticSeverity.Error, reason.Severity);
        Assert.Equal("Blocks/Main.cs", reason.FilePath);
        Assert.True(reason.Line > 0 && reason.Column > 0);
        Assert.False(build.Success);
        Assert.Null(build.AssemblyBytes);
    }

    [Fact]
    public async Task OnlyInspectsReachableCodeAndUsesSymbolsNotNames()
    {
        var build = await CompileAsync("""
            private readonly Ton _timer = new(250);
            private readonly Helper _helper = new();
            public override void Execute()
            {
                _helper.Tick();
                _helper.Tick();
                _timer.Update(false);
            }
            public override void OnStart() => Thread.Sleep(25);
            """, """
            using SleepAlias = System.Threading.Thread;
            public class Helper
            {
                public void Tick()
                {
                    SleepAlias.Sleep(1);
                    Sleep(0);
                    Internal();
                }
                void Sleep(int i) {}
                void Internal()
                {
                    var timer = new DBI.Controller.SDK.Primitives.Ton(1);
                    System.IO.File.ReadAllLines("trace");
                    _ = System.Threading.Tasks.Task.Run(() => {});
                    if (DateTime.Now.Ticks == 0) Tick();
                }
                void NeverCalled() => SleepAlias.Sleep(1000);
            }
            """);
        Assert.True(build.Success, string.Join(" ", build.Diagnostics.Select(d => d.Message)));
        var warnings = build.Diagnostics.Where(d => d.Id.StartsWith("DBI")).ToList();
        Assert.Equal(["DBI101", "DBI102", "DBI103", "DBI104"], warnings.Select(i => i.Id).Order());
        Assert.All(warnings, w =>
        {
            Assert.Equal("Blocks/Helper.cs", w.FilePath);
            Assert.Equal(CompileDiagnosticSeverity.Warning, w.Severity);
        });
        Assert.Equal(7, warnings.Single(w => w.Id == "DBI101").Line);
    }

    [Fact]
    public async Task FlagsSynchronousWaitsButKeepsTheProgramBuildable()
    {
        var build = await CompileAsync("""
            private readonly object _gate = new();
            public override void Execute()
            {
                lock (_gate)
                {
                    Task.CompletedTask.Wait();
                    Task.CompletedTask.GetAwaiter().GetResult();
                    _ = Task.FromResult(0).Result;
                }
            }
            """);
        Assert.True(build.Success);
        Assert.Equal(4, build.Diagnostics.Count(d => d.Id == "DBI101"));
    }

    [Fact]
    public void ExternalDllWithAsyncCallbackIsRejectedBeforeConstructingTheProgram()
    {
        var source = """
            using DBI.Controller.SDK;
            using System.Threading.Tasks;
            public class Main : ControllerProgram
            {
                public Main() => throw new System.InvalidOperationException("should not run");
                public override async void Execute() { await Task.Yield(); }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(SDK.ControllerProgram).Assembly.Location)
            .Append(typeof(MemorySnapshot).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => MetadataReference.CreateFromFile(p));
        var c = CSharpCompilation.Create("OldProgram", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var dll = new MemoryStream();
        var emitted = c.Emit(dll);
        Assert.True(emitted.Success, string.Join(" ", emitted.Diagnostics.Select(d => d.GetMessage())));
        var loader = new UserProgramLoader();
        var failure = Assert.Throws<InvalidOperationException>(() => loader.Load(dll.ToArray(), new MemorySnapshot()));
        Assert.Contains("DBI003", failure.Message);
        Assert.Null(loader.CurrentProgram);
    }
}
