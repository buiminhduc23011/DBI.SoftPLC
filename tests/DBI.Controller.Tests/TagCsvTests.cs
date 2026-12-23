using System.Text;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Tests;

public sealed class TagCsvTests
{
    private static DbiProject Project() => new()
    {
        Name = "Line",
        Devices =
        [
            new() { Name = "PLC", DriverType = "Modbus", Settings = new() { ["ip"] = "127.0.0.1" } },
            new() { Name = "Alias", DriverType = "Modbus", Settings = new() { ["ip"] = "127.0.0.1" } }
        ],
        TagTables = [
            new() { Name = "IO", Tags = [
                new() { Name = "Gate", Device = "PLC", Address = "DI:2" },
                new() { Name = "Count", DataType = TagDataType.Int, Direction = TagDirection.Memory, Retain = true }
            ] },
            new() { Name = "Else", Tags = [
                new() { Name = "Speed", DataType = TagDataType.Real, Direction = TagDirection.Output,
                    Device = "PLC", Address = "HR:30" }
            ] }
        ]
    };

    [Theory]
    [InlineData(',')]
    [InlineData(';')]
    public void RoundTripPreservesVietnameseAndNeutralizesFormulas(char separator)
    {
        var rows = new[]
        {
            new TagCsvRow("Số lượng", TagDataType.Int, TagDirection.Memory, "", "", true, "Dòng 1\r\nDòng \"2\" và , ;"),
            new TagCsvRow("@cmd", TagDataType.Bool, TagDirection.Output, "PLC", "Coil:12", false, "   =1+2"),
            new TagCsvRow("Nhiệt độ", TagDataType.Real, TagDirection.Input, "PLC", "IR:18", false, "'=0"),
            new TagCsvRow("Ứng suất", TagDataType.Real, TagDirection.Input, "PLC", "IR:21", false, "''gốc"),
            new TagCsvRow("Type", TagDataType.Bool, TagDirection.Memory, "", "", false, "＋1+1")
        };
        using var temp = new TempWorkspace();
        string path = temp.At("tag.CSV");
        TagCsv.Save(path, rows, separator);
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        string csv = TagCsv.Read(path);
        Assert.Contains("\"'@cmd\"", csv);
        Assert.Contains("\"'   =1+2\"", csv);
        Assert.Contains("\"'＋1+1\"", csv);
        var project = Project();
        var preview = TagCsv.Preview(project, project.TagTables[0], csv.TrimEnd('\r', '\n'));
        Assert.Equal(rows, preview.Changes.Select(c => c.After));
        Assert.Equal([2, 4, 5, 6, 7], preview.Changes.Select(c => c.Line));
        Assert.True(preview.Changes[1].AffectsOutput);
        Assert.Equal(2, project.TagTables[0].Tags.Count);
    }

    [Theory]
    [InlineData("a,b,c,d,e,f,g\nGate,Bool,Input,PLC,DI:1,false,")]
    [InlineData("\nGate,Bool,Input,PLC,DI:1,false,")]
    [InlineData(TagCsv.Header)]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false")]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false,,extra")]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false,\"open")]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false,\"text\"junk")]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false,ab\"c")]
    [InlineData(TagCsv.Header + "\nGate,Bool,Input,PLC,DI:1,false,m\0")]
    public void InvalidCsvStructureNeverChangesData(string csv)
    {
        var project = Project();
        var table = project.TagTables[0];
        Assert.Throws<InvalidDataException>(() => TagCsv.Preview(project, table, csv));
        Assert.Equal("DI:2", table.Tags[0].Address);
        Assert.False(project.IsDirty);
    }

    [Theory]
    [InlineData("Gate,Bool,Input,PLC,DI:4,FALSE,")]
    [InlineData("gate,Bool,Input,PLC,DI:4,TRUE,")]
    [InlineData("Count,Int,Memory,PLC,,TRUE,")]
    [InlineData("Count,Int,Memory,,HR:99,TRUE,")]
    [InlineData("Count,Int,Memory,,,yes,")]
    [InlineData("NewBit,0,Input,PLC,DI:1,FALSE,")]
    [InlineData("NewBit,Bool,1,PLC,DI:1,FALSE,")]
    [InlineData("NewBit,Bool,Output,PLC,DI:1,FALSE,")]
    [InlineData("NewBit,Bool,Output,PLC,Coil:1,TRUE,")]
    [InlineData("NewBit,Bool,Input,MISSING,DI:1,FALSE,")]
    [InlineData("NewSpeed,Int,Output,Alias,HR:31,0,")]
    [InlineData("NewSpeed,Int,Output,PLC,HR:30,0,")]
    [InlineData("Speed,Real,Output,PLC,HR:18,FALSE,")]
    [InlineData("SPEED,Real,Output,PLC,HR:18,FALSE,")]
    [InlineData("switch,Int,Memory,,,FALSE,")]
    [InlineData("GetInt,Int,Memory,,,FALSE,")]
    [InlineData("IOContainer,Int,Memory,,,FALSE,")]
    [InlineData("Test 1,Int,Memory,,,FALSE,\nTest_1,Int,Memory,,,FALSE,")]
    [InlineData("Count,Int,Memory,,,FALSE,\nCOUNT,Real,Memory,,,FALSE,")]
    public void InvalidLastRowCannotPartiallyApplyEarlierUpdate(string row)
    {
        var project = Project();
        var table = project.TagTables[0];
        string csv = TagCsv.Header + "\r\nGate,Bool,Input,PLC,DI:9,false,OK\r\n" + row;
        Assert.Throws<InvalidDataException>(() => TagCsv.Preview(project, table, csv));
        Assert.Equal("DI:2", table.Tags[0].Address);
        Assert.Equal(2, table.Tags.Count);
    }

    [Fact]
    public void InvalidEncodingAndWrongExtensionsPreserveOriginalFile()
    {
        using var temp = new TempWorkspace();
        var path = temp.At("tags.csv");
        File.WriteAllBytes(path, [0xC0, 0x90]);
        Assert.Throws<InvalidDataException>(() => TagCsv.Read(path));
        var source = temp.At("Main.cs");
        File.WriteAllText(source, "keep");
        Assert.Throws<InvalidDataException>(() => TagCsv.Save(source, [], ','));
        Assert.Equal("keep", File.ReadAllText(source));
    }

    [Fact]
    public void LargeBatchHonorsProjectAndRetainLimits()
    {
        var project = new DbiProject { TagTables = [new TagTable()] };
        var table = project.TagTables[0];
        var rows = Enumerable.Range(0, 10000).Select(i =>
            new TagCsvRow($"T{i}", TagDataType.Int, TagDirection.Memory, "", "", i < 512, "Đếm")).ToList();
        Assert.Equal(10000, TagCsv.Preview(project, table, TagCsv.Serialize(rows)).Changes.Count);
        rows[512] = rows[512] with { Retain = true };
        Assert.Throws<InvalidDataException>(() => TagCsv.Preview(project, table, TagCsv.Serialize(rows)));
        rows[512] = rows[512] with { Retain = false };
        Assert.Throws<InvalidDataException>(() => TagCsv.Preview(project, table,
            TagCsv.Serialize(rows) + "More,Int,Memory,,,0,"));
        Assert.Empty(table.Tags);
    }

    [Fact]
    public async Task ImportRequiresConfirmationDetectsConcurrentEditsAndAllowsDiscard()
    {
        var project = Project();
        var table = project.TagTables[0];
        using var temp = new TempWorkspace();
        string path = temp.At("changes.csv");
        File.WriteAllText(path, TagCsv.Header + "\nGate,Bool,Input,PLC,DI:4,false,Đổi\nNew,Int,Memory,,,true,X");
        var prompt = new ScriptedPrompt { CsvPath = path, ConfirmAnswer = false };
        var tabs = new DocumentHostViewModel(prompt);
        var doc = tabs.OpenTagTable(project, table, new());
        await doc.ImportCsvCommand.ExecuteAsync(null);
        Assert.False(doc.IsDirty);
        Assert.Equal(2, doc.Rows.Count);
        prompt.ConfirmAnswer = true;
        prompt.DuringPreview = _ => doc.Rows[0].Comment = "Thay đổi trong lúc xem";
        await doc.ImportCsvCommand.ExecuteAsync(null);
        Assert.Contains("thay đổi", Assert.Single(prompt.Errors));
        Assert.Equal("DI:2", doc.Rows[0].Address);
        Assert.Equal("Thay đổi trong lúc xem", doc.Rows[0].Comment);
        prompt.DuringPreview = null;
        var original = table.Tags[0];
        await doc.ImportCsvCommand.ExecuteAsync(null);
        Assert.True(doc.IsDirty && project.IsDirty);
        Assert.Same(original, table.Tags[0]);
        Assert.Equal("DI:4", original.Address);
        doc.Filter = "RETAIN";
        Assert.Equal(["Count", "New"], doc.VisibleRows.Select(r => r.Name));
        Assert.True(tabs.Close(doc));
        Assert.Equal(2, table.Tags.Count);
        Assert.Equal("DI:2", table.Tags[0].Address);
        Assert.Equal("", table.Tags[0].Comment);
    }
}
