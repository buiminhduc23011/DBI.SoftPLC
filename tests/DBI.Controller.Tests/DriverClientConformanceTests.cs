using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Driver.Siemens;
using Sharp7;
using DBI.Controller.Core.Models;
using DBI.Controller.Runtime.Drivers;
using DBI.Drivers.Siemens;

namespace DBI.Controller.Tests;

/// <summary>Đối chiếu DLL đóng gói với địa chỉ và giá trị do adapter xuất. Không kết nối thiết bị.</summary>
public sealed class DriverClientConformanceTests
{
    [Theory]
    [InlineData("DB2.DBX0.3", "bool", PlcAreaType.DataBlock, 2, 0, 3)]
    [InlineData("DB17.DBW2", "int16", PlcAreaType.DataBlock, 17, 2, -1)]
    [InlineData("DB3.DBD12", "real", PlcAreaType.DataBlock, 3, 12, -1)]
    [InlineData("V3.7", "bool", PlcAreaType.DataBlock, 1, 3, 7)]
    [InlineData("VD8", "int32", PlcAreaType.DataBlock, 1, 8, -1)]
    [InlineData("I2.1", "bool", PlcAreaType.Input, 0, 2, 1)]
    [InlineData("Q3.7", "bool", PlcAreaType.Output, 0, 3, 7)]
    [InlineData("MW10", "int16", PlcAreaType.Memory, 0, 10, -1)]
    [InlineData("MD12", "int32", PlcAreaType.Memory, 0, 12, -1)]
    public void Siemens_DbiClientAndStudioAgreeOnAddresses(string address, string type, PlcAreaType region,
        int block, int offset, int bit)
    {
        var dataType = type switch { "bool" => TagDataType.Bool, "real" => TagDataType.Real, _ => TagDataType.Int };
        var tag = new TagRoute("Tag", dataType, TagDirection.Input, "PLC", address);
        Assert.True(DeviceRules.TryAddress("Siemens", tag, out var target, out _));
        PlcConverters.ParseAddress(address, type, out var area, out int db, out int index, out int b);
        Assert.Equal(region, area);
        Assert.Equal(block, db);
        Assert.Equal(offset, index);
        Assert.Equal(index, target.Offset);
        Assert.Equal(bit, target.Bit ?? -1);
        if (bit != -1) Assert.Equal(bit, b);
        Assert.Equal(type == "int16", DeviceRules.IsInt16("Siemens", tag));
    }

    [Fact]
    public void Siemens_DbiCodecHandlesSignedWordDwordBitAndFloat()
    {
        object? Parse(string hex, string type, int bit = 0) => SiemensS7ValueCodec.ParseValueFromBuffer(
            Convert.FromHexString(hex), 0, bit, type, 0, PlcAreaType.DataBlock);
        Assert.Equal(true, Parse("08", "bool", 3));
        Assert.Equal((short)-123, Parse("FF85", "int16"));
        Assert.Equal(-456, Parse("FFFFFE38", "int32"));
        Assert.Equal(65.5f, Parse("42830000", "real"));
        Assert.Null(Parse("0000", "real"));
    }

    // Port 102 may already belong to the engineering software. Only this fixture substitutes
    // an established Sharp7 socket on a dynamically assigned IPv4 loopback port.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Siemens_S7DynamicLoopback_MapsTypedValuesAndRejectsTruncatedReads(bool truncated)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var fixture = SimulateS7Async(server, truncated, timeout.Token);
        var config = new PlcConfig { Name = "S7", Ip = "127.0.0.1", Rack = 0, Slot = 1, UseTsapConnection = false };
        var driver = new SiemensDriverAdapter(config);
        var client = new S7Client
        {
            PLCPort = ((IPEndPoint)server.LocalEndpoint).Port, ConnTimeout = 2000, RecvTimeout = 2000, SendTimeout = 2000
        };
        using var dbi = new SiemensS7Client(config);
        var image = new MemorySnapshot();
        TagRoute[] tags =
        [
            new("Ready", TagDataType.Bool, TagDirection.Input, "S7", "DB2.DBX0.3"),
            new("Small", TagDataType.Int, TagDirection.Input, "S7", "DB2.DBW2"),
            new("Large", TagDataType.Int, TagDirection.Input, "S7", "DB2.DBD4"),
            new("Temperature", TagDataType.Real, TagDirection.Input, "S7", "DB2.DBD8"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "S7", "DB2.DBX16.2"),
            new("PassCount", TagDataType.Int, TagDirection.Output, "S7", "DB2.DBW18"),
            new("Count", TagDataType.Int, TagDirection.Output, "S7", "DB2.DBD20"),
            new("SetPoint", TagDataType.Real, TagDirection.Output, "S7", "DB2.DBD24")
        ];
        try
        {
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(SiemensS7Client).GetMethod("ConfigureClientConnection", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [client, config]);
            int status = client.ConnectTo(config.Ip, config.Rack, config.Slot);
            Assert.True(status == 0, client.ErrorText(status));
            typeof(SiemensS7Client).GetField("_client", fields)!.SetValue(dbi, client);
            typeof(HardwareDriver<SiemensS7Client>).GetField("_client", fields)!.SetValue(driver, dbi);
            if (truncated)
            {
                var error = await Assert.ThrowsAsync<IOException>(() => driver.ReadInputsAsync(image, tags));
                Assert.Contains("Large", error.Message);
                Assert.Equal(ConnectionState.Faulted, driver.State);
                Assert.False(dbi.IsConnected);
                Assert.False(image.GetBool("Ready")); // partial input image never published
            }
            else
            {
                await driver.ReadInputsAsync(image, tags);
                image.SwapInputBuffers();
                Assert.True(image.GetBool("Ready"));
                Assert.Equal(-123, image.GetInt("Small"));
                Assert.Equal(-123456, image.GetInt("Large"));
                Assert.Equal(65.5f, image.GetFloat("Temperature"));
                image.SetBool("Motor", true);
                image.SetInt("PassCount", -123);
                image.SetInt("Count", -123456);
                image.SetFloat("SetPoint", 65.5f);
                image.SwapOutputBuffers();
                await driver.WriteOutputsAsync(image, tags);
                image.ClearAllOutputs();
                image.SwapOutputBuffers();
                await driver.WriteOutputsAsync(image, tags);
            }
            await fixture;
        }
        finally
        {
            await driver.DisconnectAsync();
            client.Disconnect();
            if (fixture.IsFaulted) await fixture;
        }
    }

    private static async Task SimulateS7Async(TcpListener server, bool truncated, CancellationToken ct)
    {
        using (var probe = await server.AcceptTcpClientAsync(ct))
            Assert.Equal(0, await probe.GetStream().ReadAsync(new byte[1], ct));
        using var socket = await server.AcceptTcpClientAsync(ct);
        using var stream = socket.GetStream();

        async Task ExchangeAsync(string expected, string reply)
        {
            byte[] input = new byte[expected.Length / 2];
            await stream.ReadExactlyAsync(input, ct);
            Assert.Equal(expected, Convert.ToHexString(input));
            await stream.WriteAsync(Convert.FromHexString(reply), ct);
        }

        await ExchangeAsync("0300001611E00000000100C0010AC1020100C2020301",
            "0300001611D00001000100C0010AC1020100C2020301");
        await ExchangeAsync("0300001902F08032010000040000080000F0000001000101E0",
            "0300001B02F080320300000400000800000000F0000001000100F0");
        const string request = "0300001F02F080320100000500000E00000401120A1002";
        static string Response(string data) =>
            $"0300{25 + data.Length / 2:X4}02F0803203000005000002{4 + data.Length / 2:X4}00000401FF04{data.Length * 4:X4}{data}";
        await ExchangeAsync(request + "0001000284000000", Response("08"));
        await ExchangeAsync(request + "0002000284000010", Response("FF85"));
        await ExchangeAsync(request + "0004000284000020", Response(truncated ? "FF" : "FFFE1DC0"));
        if (truncated) return;
        await ExchangeAsync(request + "0004000284000040", Response("42830000"));
        const string ack = "0300001602F0803203000005000002000100000501FF";
        foreach (bool zero in new[] { false, true })
        {
            await ExchangeAsync("0300002402F080320100000500000E00050501120A1001000100028400008200030001" + (zero ? "00" : "01"), ack);
            await ExchangeAsync("0300002502F080320100000500000E00060501120A1002000200028400009000040010" + (zero ? "0000" : "FF85"), ack);
            await ExchangeAsync("0300002702F080320100000500000E00080501120A100200040002840000A000040020" + (zero ? "00000000" : "FFFE1DC0"), ack);
            await ExchangeAsync("0300002702F080320100000500000E00080501120A100200040002840000C000040020" + (zero ? "00000000" : "42830000"), ack);
        }
    }

    [Fact]
    public async Task OmronFinsTcp_NegotiatesNodesAndExchangesBitsAndDoubleWords()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var serving = ServeFinsAsync(listener, timeout.Token);
        var driver = new DriverFactory().Create(new("FINS", "Omron",
            new() { ["ip"] = "127.0.0.1", ["port"] = port.ToString() }));
        var image = new MemorySnapshot();
        TagRoute[] routes =
        [
            new("Gate", TagDataType.Bool, TagDirection.Input, "FINS", "CIO10.3"),
            new("Ready", TagDataType.Bool, TagDirection.Input, "FINS", "WR3"),
            new("Batch", TagDataType.Int, TagDirection.Input, "FINS", "DM32"),
            new("Temperature", TagDataType.Real, TagDirection.Input, "FINS", "DM34"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "FINS", "HR2.15"),
            new("SetPoint", TagDataType.Int, TagDirection.Output, "FINS", "DM48"),
            new("Speed", TagDataType.Real, TagDirection.Output, "FINS", "DM50")
        ];
        try
        {
            await driver.ConnectAsync();
            await driver.ReadInputsAsync(image, routes);
            image.SwapInputBuffers();
            Assert.True(image.GetBool("Gate"));
            Assert.False(image.GetBool("Ready"));
            Assert.Equal(-123, image.GetInt("Batch"));
            Assert.Equal(65.5f, image.GetFloat("Temperature"));
            image.SetBool("Motor", true);
            image.SetInt("SetPoint", -456);
            image.SetFloat("Speed", -12.5f);
            image.SwapOutputBuffers();
            await driver.WriteOutputsAsync(image, routes);
            await serving;
        }
        finally
        {
            await driver.DisconnectAsync();
            if (serving.IsFaulted) await serving;
        }
        Assert.Equal(ConnectionState.Disconnected, driver.State);
    }

    private static async Task ServeFinsAsync(TcpListener listener, CancellationToken ct)
    {
        using var connection = await listener.AcceptTcpClientAsync(ct);
        using var stream = connection.GetStream();
        byte[] hello = new byte[20];
        await stream.ReadExactlyAsync(hello, ct);
        Assert.Equal("46494E530000000C000000000000000000000000", Convert.ToHexString(hello));
        await stream.WriteAsync(Convert.FromHexString("46494E530000001000000001000000000000000A0000000B"), ct);
        (string request, string reply)[] exchanges =
        [
            ("010130000A030001", "01"),
            ("0101310003000001", "00"),
            ("0101820020000002", "FF85FFFF"),
            ("0101820022000002", "00004283"),
            ("01023200020F000101", ""),
            ("0102820030000002FE38FFFF", ""),
            ("01028200320000020000C148", "")
        ];
        foreach (var (request, reply) in exchanges)
        {
            byte[] header = new byte[26];
            await stream.ReadExactlyAsync(header, ct);
            Assert.True(header.AsSpan(0, 4).SequenceEqual("FINS"u8));
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)) - 18;
            Assert.InRange(length, 8, 256);
            byte[] payload = new byte[length];
            await stream.ReadExactlyAsync(payload, ct);
            Assert.Equal(request, Convert.ToHexString(payload));
            Assert.Equal(11, header[20]);
            Assert.Equal(10, header[23]);
            byte[] data = Convert.FromHexString(reply);
            byte[] result = new byte[30 + data.Length];
            header.CopyTo(result, 0);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), result.Length - 8);
            result[16] = 0xC0;
            result[20] = 10;
            result[23] = 11;
            result[26] = payload[0];
            result[27] = payload[1];
            data.CopyTo(result, 30);
            await stream.WriteAsync(result, ct);
        }
    }
}
