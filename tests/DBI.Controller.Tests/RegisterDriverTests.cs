using System.Net;
using System.Net.Sockets;
using System.Text;
using DBI.Controller.Core.Models;
using DBI.Controller.Driver.Registers;
using DBI.Controller.Runtime.Drivers;
using DBI.Controller.Studio.Core.Services.Devices;

namespace DBI.Controller.Tests;

public sealed class RegisterDriverTests
{
    private const string Fx = "MitsubishiFX5U";
    private const string Kv = "KeyenceKV8000";

    private static DeviceSpec Device(string type, int port, string name = "Plc") =>
        new(name, type, new() { ["IP"] = "127.0.0.1", ["Port"] = port.ToString() });

    [Theory]
    [InlineData(Fx)]
    [InlineData(Kv)]
    public void EndpointsRequireExplicitPortAndIPv4(string type)
    {
        var factory = new DriverFactory();
        Assert.True(factory.CanCreate(type));
        var device = Device(type, 0);
        Assert.NotNull(DeviceRules.ValidateDevice(device));
        device.Settings.Remove("Port");
        Assert.NotNull(DeviceRules.ValidateDevice(device));
        device.Settings["Port"] = "65536";
        Assert.NotNull(DeviceRules.ValidateDevice(device));
        device.Settings["Port"] = "1234\0";
        Assert.NotNull(DeviceRules.ValidateDevice(device));
        device.Settings["Port"] = "1234";
        Assert.Null(DeviceRules.ValidateDevice(device));
        Assert.IsType<RegisterDriverAdapter>(factory.Create(device));
        Assert.IsType<RegisterDriverAdapter>(factory.Create(device with { DriverType = "DBI.Controller.Driver." + type }));
        device.Settings["IP"] = "";
        Assert.NotNull(DeviceRules.ValidateDevice(device));
        var draft = DriverCatalog.CreateDefault(type, "Plc");
        Assert.True(string.IsNullOrEmpty(draft.Settings["port"]));
    }

    [Theory]
    [InlineData(Fx, "M32767", true, true, 32767)]
    [InlineData(Fx, "X10", true, false, 16)]
    [InlineData(Fx, "Y3FF", true, true, 1023)]
    [InlineData(Fx, "l100", true, true, 100)]
    [InlineData(Fx, "B7FFF", true, true, 32767)]
    [InlineData(Fx, "W7FFE", false, true, 32766)]
    [InlineData(Fx, "D07998", false, true, 7998)]
    [InlineData(Fx, "R32766", false, false, 32766)]
    [InlineData(Kv, "MR3999.15", true, true, 63999)]
    [InlineData(Kv, "MR00115", true, true, 31)]
    [InlineData(Kv, "LR99915", true, true, 15999)]
    [InlineData(Kv, "R199915", true, false, 31999)]
    [InlineData(Kv, "CR79.15", true, false, 1279)]
    [InlineData(Kv, "DM65533", false, true, 65533)]
    [InlineData(Kv, "EM65533", false, false, 65533)]
    [InlineData(Kv, "FM32766", false, true, 32766)]
    [InlineData(Fx, "X0", true, true)]
    [InlineData(Fx, "M32\0", true, false)]
    [InlineData(Fx, "M32768", true, false)]
    [InlineData(Fx, "Y400", true, false)]
    [InlineData(Fx, "B8000", true, true)]
    [InlineData(Fx, "W7FFF", false, false)]
    [InlineData(Fx, "D7999", false, true)]
    [InlineData(Fx, "R32767", false, false)]
    [InlineData(Fx, "D100", true, true)]
    [InlineData(Fx, "M100", false, true)]
    [InlineData(Fx, "D1F", false, false)]
    [InlineData(Kv, "MR16", true, true)]
    [InlineData(Kv, "MR4000.0", true, false)]
    [InlineData(Kv, "LR1.16", true, false)]
    [InlineData(Kv, "R10", true, true)]
    [InlineData(Kv, "CR7915", true, true)]
    [InlineData(Kv, "CR8000", true, false)]
    [InlineData(Kv, "DM65534", false, false)]
    [InlineData(Kv, "DM1.0", false, true)]
    [InlineData(Kv, "FM32767", false, true)]
    [InlineData(Kv, "MR115", false, false)]
    public void StudioAndRuntimeCheckExactSpanAndReadOnlyAreas(string type, string address, bool bit, bool write,
        int start = -1)
    {
        foreach (var dataType in bit ? new[] { TagDataType.Bool } : new[] { TagDataType.Int, TagDataType.Real })
        {
            var route = new TagRoute("Part", dataType, write ? TagDirection.Output : TagDirection.Input, "Plc", address);
            bool valid = DeviceRules.TryAddress(type, route, out var parsed, out _);
            Assert.Equal(start >= 0, valid);
            if (!valid) continue;
            Assert.Equal(start, parsed.Start);
            Assert.Equal(bit ? 1 : 2, parsed.Width);
            Assert.False(DeviceRules.IsInt16(type, route));
        }
    }

    [Theory]
    [InlineData(Fx, "W1F", "W20", false)]
    [InlineData(Fx, "Y0F", "Yf", true)]
    [InlineData(Kv, "MR115", "mr001.15", true)]
    [InlineData(Kv, "EM12", "EM13", false)]
    public void PhysicalOutputAliasesCannotOverlap(string type, string a, string b, bool bit)
    {
        var plc = Device(type, 1011);
        var other = Device("DBI.Controller.Driver." + type, 1011, "Other");
        TagRoute[] routes =
        [
            new("First", bit ? TagDataType.Bool : TagDataType.Int, TagDirection.Output, plc.Name, a),
            new("Second", bit ? TagDataType.Bool : TagDataType.Real, TagDirection.Output, other.Name, b)
        ];
        Assert.Contains("overlaps", Assert.Single(DeviceRules.Validate([plc, other], routes)));
        other.Settings["Port"] = "1012";
        Assert.Empty(DeviceRules.Validate([plc, other], routes));
    }

    // Các vector TCP được cố định độc lập với bộ giải mã trong DLL.
    private static byte[] Bytes(string message) => message.StartsWith('#')
        ? Convert.FromHexString(message[1..].Replace(" ", "")) : Encoding.ASCII.GetBytes(message);

    private sealed class Peer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(12));
        public Peer() => _listener.Start(1);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public CancellationToken Token => _timeout.Token;
        public async Task ServeAsync(params (string Request, string? Reply)[] steps)
        {
            using var socket = await _listener.AcceptTcpClientAsync(Token);
            var stream = socket.GetStream();
            foreach (var (request, reply) in steps)
            {
                await ExpectAsync(stream, request, Token);
                if (reply == null) return;
                await stream.WriteAsync(Bytes(reply), Token);
            }
        }
        public async Task<NetworkStream> AcceptAsync()
        {
            var socket = await _listener.AcceptSocketAsync(Token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        public void Dispose()
        {
            _timeout.Cancel();
            _listener.Dispose();
            _timeout.Dispose();
        }
    }

    private static async Task ExpectAsync(NetworkStream stream, string request, CancellationToken token)
    {
        var expected = Bytes(request);
        var received = new byte[expected.Length];
        await stream.ReadExactlyAsync(received, token);
        Assert.Equal(expected, received);
    }

    private const string ReadWords = "#500000FFFF0300 0C00 0000 01040000 640000A8 0400";
    private const string ReadBit = "#500000FFFF0300 0C00 0000 01040100 1000009C 0100";
    private const string WriteBit = "#500000FFFF0300 0D00 0000 01140100 1F00009D 0100 ";
    private const string Ack = "#D00000FFFF0300 02000000";

    [Theory]
    [InlineData(Fx)]
    [InlineData(Kv)]
    public async Task RealDll_CoalescesInputs_MapsSignedAndReal_WritesEachOutputAndZerosOnStop(string type)
    {
        using var peer = new Peer();
        bool fx = type == Fx;
        (string, string?)[] reads = fx
            ? [(ReadWords, "#D00000FFFF0300 0A000000 85FFFFFF 00008342"), (ReadBit, "#D00000FFFF0300 0300000010")]
            : [("RDS DM100.U 4\r", "65413 65535 00000 17027\r\n"), ("RD MR115\r", "1\r\n")];
        (string, string?)[] writes = fx
            ? [(WriteBit + "10", Ack), ("#500000FFFF0300 1000 0000 01140000 780000A8 0200 85FFFFFF", Ack),
                ("#500000FFFF0300 1000 0000 01140000 7A0000A8 0200 00008342", Ack)]
            : [("WR LR100 1\r", "OK\r\n"), ("WRS DM120.U 2 65413 65535\r", "OK\r\n"), ("WRS DM122.U 2 00000 17027\r", "OK\r\n")];
        (string, string?)[] zeros = fx
            ? [(WriteBit + "00", Ack), ("#500000FFFF0300 1000 0000 01140000 780000A8 0200 00000000", Ack),
                ("#500000FFFF0300 1000 0000 01140000 7A0000A8 0200 00000000", Ack)]
            : [("WR LR100 0\r", "OK\r\n"), ("WRS DM120.U 2 00000 00000\r", "OK\r\n"), ("WRS DM122.U 2 00000 00000\r", "OK\r\n")];
        var serving = peer.ServeAsync([.. reads, .. writes, .. reads, .. zeros]);
        var manager = new DriverManager { IoTimeoutMs = 3000 };
        var driver = new DriverFactory().Create(Device(type, peer.Port));
        manager.RegisterDriver(driver);
        string words = fx ? "D" : "DM";
        manager.RoutingTable.Load([
            new("Lot", TagDataType.Int, TagDirection.Input, "Plc", words + "100"),
            new("Sensor", TagDataType.Bool, TagDirection.Input, "Plc", fx ? "X10" : "MR1.15"),
            new("Temp", TagDataType.Real, TagDirection.Input, "Plc", words + "102"),
            new("Run", TagDataType.Bool, TagDirection.Output, "Plc", fx ? "Y1F" : "LR1.0"),
            new("Count", TagDataType.Int, TagDirection.Output, "Plc", words + "120"),
            new("Target", TagDataType.Real, TagDirection.Output, "Plc", words + "122")
        ]);
        var image = new MemorySnapshot();
        try
        {
            await manager.ConnectAllAsync(peer.Token);
            await manager.ReadInputsAsync(image);
            image.SwapInputBuffers();
            Assert.Equal(-123, image.GetInt("Lot"));
            Assert.Equal(65.5f, image.GetFloat("Temp"));
            Assert.True(image.GetBool("Sensor"));
            image.SetBool("Run", true);
            image.SetInt("Count", -123);
            image.SetFloat("Target", 65.5f);
            image.SwapOutputBuffers();
            await manager.WriteOutputsAsync(image);
            while (manager.GetDeviceStates()[0].Exchanges != 2)
            {
                if (serving.IsCompleted) await serving;
                Assert.Equal(ConnectionState.Connected, driver.State);
                await Task.Delay(2, peer.Token);
            }
        }
        finally
        {
            try { await manager.StopOutputsAsync(); }
            finally { if (serving.IsFaulted) await serving; }
        }
        await serving;
        Assert.True(manager.IoStopped);
        Assert.Equal(ConnectionState.Disconnected, driver.State);
    }

    [Theory]
    [InlineData(Fx, ReadBit, "#D00000FFFF0300 020051C0")]
    [InlineData(Kv, "RD MR115\r", "E1\r\n")]
    public async Task BadDeviceQualityIsSurfacedWithTag(string type, string request, string reply)
    {
        using var peer = new Peer();
        var serving = peer.ServeAsync((request, reply));
        var driver = RegisterDriverAdapter.FromSpec(Device(type, peer.Port));
        var tag = new TagRoute("Sensor", TagDataType.Bool, TagDirection.Input, "Plc", type == Fx ? "X10" : "MR115");
        try
        {
            await driver.ConnectAsync();
            var error = await Assert.ThrowsAsync<IOException>(() => driver.ReadInputsAsync(new MemorySnapshot(), [tag]));
            Assert.Equal(ConnectionState.Faulted, driver.State);
            Assert.Contains("Sensor", driver.LastError);
            Assert.Contains(tag.Address, error.Message);
            Assert.Contains("Bad", error.Message);
            await serving;
        }
        finally { await driver.DisconnectAsync(); }
    }

    [Theory]
    [InlineData(Fx, WriteBit + "10", null, "Unknown")]
    [InlineData(Kv, "WR LR100 1\r", null, "Unknown")]
    [InlineData(Fx, WriteBit + "10", "#D00000FFFF0300 020051C0", "Rejected")]
    [InlineData(Kv, "WR LR100 1\r", "E1\r\n", "Rejected")]
    public async Task LostAcknowledgementOrDeviceRejectionDoesNotTriggerRetry(string type, string request,
        string? response, string outcome)
    {
        using var peer = new Peer();
        var serving = peer.ServeAsync((request, response));
        var driver = RegisterDriverAdapter.FromSpec(Device(type, peer.Port));
        var image = new MemorySnapshot();
        image.SetBool("Lamp", true);
        image.SwapOutputBuffers();
        try
        {
            await driver.ConnectAsync();
            var tag = new TagRoute("Lamp", TagDataType.Bool, TagDirection.Output, "Plc", type == Fx ? "Y1F" : "LR100");
            var error = await Assert.ThrowsAsync<IOException>(() => driver.WriteOutputsAsync(image, [tag, tag]));
            Assert.Contains(outcome, error.Message);
            Assert.Contains("Lamp", driver.LastError);
            Assert.Equal(ConnectionState.Faulted, driver.State);
            await serving;
        }
        finally { await driver.DisconnectAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopDuringReadOrWrite_DrainsReplyThenSendsZerosOnly(bool stoppingDuringRead)
    {
        using var peer = new Peer();
        var manager = new DriverManager { IoTimeoutMs = 3000 };
        manager.RegisterDriver(RegisterDriverAdapter.FromSpec(Device(Kv, peer.Port)));
        manager.RoutingTable.Load([
            new("Start", TagDataType.Bool, TagDirection.Input, "Plc", "MR115"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "Plc", "LR100"),
            new("Enable", TagDataType.Bool, TagDirection.Output, "Plc", "LR101")
        ]);
        var opening = manager.ConnectAllAsync(peer.Token);
        using var stream = await peer.AcceptAsync();
        await ExpectAsync(stream, "RD MR115\r", peer.Token);
        await stream.WriteAsync(Bytes("1\r\n"), peer.Token);
        await opening;
        try
        {
            var image = new MemorySnapshot();
            image.SetBool("Motor", true);
            image.SetBool("Enable", true);
            image.SwapOutputBuffers();
            await manager.WriteOutputsAsync(image);
            await ExpectAsync(stream, "WR LR100 1\r", peer.Token);
            if (stoppingDuringRead)
            {
                await stream.WriteAsync(Bytes("OK\r\n"), peer.Token);
                await ExpectAsync(stream, "WR LR101 1\r", peer.Token);
                await stream.WriteAsync(Bytes("OK\r\n"), peer.Token);
                await ExpectAsync(stream, "RD MR115\r", peer.Token);
            }
            var stop = manager.StopOutputsAsync();
            Assert.False(stop.IsCompleted);
            await stream.WriteAsync(Bytes(stoppingDuringRead ? "1\r\n" : "OK\r\n"), peer.Token);
            foreach (var relay in new[] { "LR100", "LR101" })
            {
                await ExpectAsync(stream, $"WR {relay} 0\r", peer.Token);
                await stream.WriteAsync(Bytes("OK\r\n"), peer.Token);
            }
            await stop;
            Assert.True(manager.IoStopped);
        }
        finally { await manager.StopOutputsAsync(); }
    }

    [Fact]
    public async Task SparseReadsAreSplitBeforeTheDllRequestLimit()
    {
        using var peer = new Peer();
        var image = new MemorySnapshot();
        var driver = RegisterDriverAdapter.FromSpec(Device(Kv, peer.Port));
        var tags = Enumerable.Range(0, 258)
            .Select(i => new TagRoute($"Part{i}", TagDataType.Int, TagDirection.Input, "Plc", $"DM{i * 3}"))
            .ToArray();
        var serving = peer.ServeAsync(tags.Select((t, i) =>
            ($"RDS {t.Address}.U 2\r", (string?)$"{i:D5} 00000\r\n")).ToArray());
        try
        {
            await driver.ConnectAsync();
            await driver.ReadInputsAsync(image, tags, peer.Token);
            await serving;
            image.SwapInputBuffers();
            for (int i = 0; i < tags.Length; i++) Assert.Equal(i, image.GetInt(tags[i].TagName));
        }
        finally { await driver.DisconnectAsync(); }
    }

    [Fact]
    public async Task NonFiniteFloatIsRejectedBeforePublishingAnInputImage()
    {
        using var peer = new Peer();
        var serving = peer.ServeAsync(("RDS DM100.U 2\r", "00000 32704\r\n"));
        var driver = RegisterDriverAdapter.FromSpec(Device(Kv, peer.Port));
        var tag = new TagRoute("Pressure", TagDataType.Real, TagDirection.Input, "Plc", "DM100");
        try
        {
            await driver.ConnectAsync();
            var error = await Assert.ThrowsAsync<IOException>(() => driver.ReadInputsAsync(new MemorySnapshot(), [tag]));
            Assert.Contains("Pressure", error.Message);
            Assert.Equal(ConnectionState.Faulted, driver.State);
            await serving;
        }
        finally { await driver.DisconnectAsync(); }
    }
}
