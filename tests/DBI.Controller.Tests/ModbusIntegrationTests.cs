using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DBI.Controller.Core.Models;
using DBI.Controller.Driver.Modbus;
using DBI.Controller.Runtime.Drivers;

namespace DBI.Controller.Tests;

/// <summary>Dùng DLL thật, kiểm tra MBAP và dữ liệu ở đầu kia của kết nối loopback.</summary>
public sealed class ModbusIntegrationTests
{
    private sealed class Endpoint : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
        public Endpoint() => _listener.Start(1);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public async Task ServeAsync(params (string Request, string Response)[] frames)
        {
            var token = _timeout.Token;
            using var connection = await _listener.AcceptTcpClientAsync(token);
            using var stream = connection.GetStream();
            foreach (var (expected, response) in frames)
            {
                byte[] header = new byte[7];
                await stream.ReadExactlyAsync(header, token);
                Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2)));
                Assert.Equal(7, header[6]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                Assert.InRange(length, 2, 254);
                var pdu = new byte[length - 1];
                await stream.ReadExactlyAsync(pdu, token);
                Assert.Equal(expected, Convert.ToHexString(pdu));
                var reply = Convert.FromHexString(response);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)(reply.Length + 1));
                await stream.WriteAsync(header, token);
                await stream.WriteAsync(reply, token);
            }
        }
        public void Dispose()
        {
            _timeout.Cancel();
            _timeout.Dispose();
            _listener.Stop();
        }
    }

    [Fact]
    public async Task ModbusTcp_UsesConfiguredUnitAndFunctionCodes_SignedIntAndBigEndianReal()
    {
        using var server = new Endpoint();
        var serving = server.ServeAsync(
            ("0200030001", "020101"),       // DI 3
            ("0100060001", "010100"),       // Coil 6
            ("0400100001", "0402FF85"),     // IR 16 = -123
            ("0300200002", "030442830000"), // HR 32/33 = 65.5
            ("050002FF00", "050002FF00"),
            ("060005FE38", "060005FE38"),   // -456
            ("100009000204C1480000", "1000090002")); // -12.5
        var adapter = ModbusDriverAdapter.FromSpec(new("PLC", "Modbus",
            new() { ["port"] = server.Port.ToString(), ["slaveId"] = "7", ["ip"] = "127.0.0.1" }));
        var image = new MemorySnapshot();
        TagRoute[] routes =
        [
            new("Limit", TagDataType.Bool, TagDirection.Input, "PLC", "DI:3"),
            new("Feedback", TagDataType.Bool, TagDirection.Input, "PLC", "Coil:6"),
            new("Signed", TagDataType.Int, TagDirection.Input, "PLC", "IR:16"),
            new("Pressure", TagDataType.Real, TagDirection.Input, "PLC", "HR:32"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "PLC", "Coil:2"),
            new("Offset", TagDataType.Int, TagDirection.Output, "PLC", "HR:5"),
            new("Speed", TagDataType.Real, TagDirection.Output, "PLC", "HR:9")
        ];
        await adapter.ConnectAsync();
        try
        {
            await adapter.ReadInputsAsync(image, routes);
            image.SwapInputBuffers();
            Assert.True(image.GetBool("Limit"));
            Assert.False(image.GetBool("Feedback"));
            Assert.Equal(-123, image.GetInt("Signed"));
            Assert.Equal(65.5f, image.GetFloat("Pressure"));
            image.SetBool("Motor", true);
            image.SetInt("Offset", -456);
            image.SetFloat("Speed", -12.5f);
            image.SwapOutputBuffers();
            await adapter.WriteOutputsAsync(image, routes);
            await serving;
        }
        finally { await adapter.DisconnectAsync(); }
        Assert.Equal(ConnectionState.Disconnected, adapter.State);
    }

    [Fact]
    public async Task ModbusTcp_DeviceException_ReportsDeviceAndTag_NoSilentFallback()
    {
        using var server = new Endpoint();
        var serving = server.ServeAsync(("0300100001", "8302"));
        var adapter = new ModbusDriverAdapter("Rack7", port: server.Port, slaveId: 7);
        await adapter.ConnectAsync();
        try
        {
            var route = new TagRoute("Missing", TagDataType.Int, TagDirection.Input, "Rack7", "HR:16");
            await Assert.ThrowsAsync<IOException>(() => adapter.ReadInputsAsync(new MemorySnapshot(), [route]));
            await serving;
            Assert.Equal(ConnectionState.Faulted, adapter.State);
            Assert.Contains("Rack7", adapter.LastError);
            Assert.Contains("Missing", adapter.LastError);
        }
        finally { await adapter.DisconnectAsync(); }
    }

    [Fact]
    public async Task DeltaDvp_RoutesBitsAnd32BitWordsThroughPublishedClient()
    {
        using var server = new Endpoint();
        var serving = server.ServeAsync(
            ("0204030001", "020101"),            // X3
            ("01B0000001", "010100"),            // M1536, vùng coil mở rộng
            ("0310200002", "0304FF85FFFF"),      // D32/33 = -123, word thấp trước
            ("0310220002", "030400004283"),      // D34/35 = 65.5
            ("0F050200010101", "0F05020001"),    // Y2
            ("0F080300010100", "0F08030001"),    // M3
            ("101030000204FE38FFFF", "1010300002"),
            ("1010320002040000C148", "1010320002"));
        var driver = new DriverFactory().Create(new("DVP", "Delta.PLC",
            new() { ["ip"] = "127.0.0.1", ["port"] = server.Port.ToString(), ["slaveId"] = "7" }));
        TagRoute[] routes =
        [
            new("Limit", TagDataType.Bool, TagDirection.Input, "DVP", "X3"),
            new("Relay", TagDataType.Bool, TagDirection.Input, "DVP", "M1536"),
            new("Count", TagDataType.Int, TagDirection.Input, "DVP", "D32"),
            new("Position", TagDataType.Real, TagDirection.Input, "DVP", "D34"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "DVP", "Y2"),
            new("Alarm", TagDataType.Bool, TagDirection.Output, "DVP", "M3"),
            new("Offset", TagDataType.Int, TagDirection.Output, "DVP", "D48"),
            new("Speed", TagDataType.Real, TagDirection.Output, "DVP", "D50")
        ];
        var image = new MemorySnapshot();
        await driver.ConnectAsync();
        try
        {
            await driver.ReadInputsAsync(image, routes);
            image.SwapInputBuffers();
            Assert.True(image.GetBool("Limit"));
            Assert.False(image.GetBool("Relay"));
            Assert.Equal(-123, image.GetInt("Count"));
            Assert.Equal(65.5f, image.GetFloat("Position"));
            image.SetBool("Motor", true);
            image.SetBool("Alarm", false);
            image.SetInt("Offset", -456);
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

    [Fact]
    public async Task FactoryIo_DriverWorker_MapsDigitalSignals_AndWritesZeroOnStop()
    {
        using var server = new Endpoint();
        var serving = server.ServeAsync(("0200000001", "020101"), ("050004FF00", "050004FF00"),
            ("0200000001", "020101"), ("0500040000", "0500040000"));
        var manager = new DriverManager { IoTimeoutMs = 2000 };
        manager.RegisterDriver(new DriverFactory().Create(new("Factory", "FactoryIO",
            new() { ["ip"] = "127.0.0.1", ["port"] = server.Port.ToString(), ["slaveId"] = "7" })));
        manager.RoutingTable.Load([
            new("Start", TagDataType.Bool, TagDirection.Input, "Factory", "Input_0"),
            new("Motor", TagDataType.Bool, TagDirection.Output, "Factory", "Output_4")
        ]);
        var memory = new MemorySnapshot();
        await manager.ConnectAllAsync();
        try
        {
            await manager.ReadInputsAsync(memory);
            memory.SwapInputBuffers();
            Assert.True(memory.GetBool("Start"));
            memory.SetBool("Motor", true);
            memory.SwapOutputBuffers();
            await manager.WriteOutputsAsync(memory);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (manager.GetDeviceStates()[0].Exchanges < 2)
                await Task.Delay(5, timeout.Token);
        }
        finally { await manager.StopOutputsAsync(); }
        await serving;
        Assert.True(manager.IoStopped);
    }
}
