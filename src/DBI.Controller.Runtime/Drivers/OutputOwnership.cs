using System.Security.Cryptography;
using System.Text;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Drivers;

internal sealed class OutputBusyException(string message, Exception? cause = null)
    : InvalidOperationException(message, cause);

/// <summary>
/// Một Runtime có quyền ghi trên mỗi đích vật lý. Chỉ giữ handle, không sở hữu mutex
/// theo luồng, vì RUN và STOP có thể chạy trên hai luồng khác nhau.
/// </summary>
internal sealed class OutputOwnership : IDisposable
{
    private readonly List<Mutex> _held = [];

    public static OutputOwnership Acquire(IEnumerable<DeviceSpec> devices, IEnumerable<TagRoute> routes)
    {
        var writers = routes.Where(r => r.Direction == TagDirection.Output)
            .Select(r => r.Device).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var endpoints = devices.Where(d => writers.Contains(d.Name))
            .Select(d => (Device: d, Key: DeviceRules.OutputEndpoint(d)))
            .Where(e => e.Key != null).DistinctBy(e => e.Key).OrderBy(e => e.Key, StringComparer.Ordinal);
        var owner = new OutputOwnership();
        try
        {
            foreach (var (device, key) in endpoints)
            {
                string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key!)));
                string prefix = OperatingSystem.IsWindows() ? @"Global\" : "";
                string detail = $"'{device.Name}' ({DeploymentDevice.From(device).Endpoint})";
                try
                {
                    var handle = new Mutex(false, $"{prefix}DBI.SoftPLC.Output.v1.{id}", out bool created);
                    owner._held.Add(handle);
                    if (!created)
                        throw new OutputBusyException($"Cannot start RUN. Another Runtime holds output ownership for {detail}. " +
                            "Check that Runtime and the device state before retrying.");
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
                {
                    throw new OutputBusyException($"Unable to verify output ownership for {detail}. " +
                        "Check running Runtimes and Windows permissions on this machine.", e);
                }
            }
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var handle in _held) handle.Dispose();
        _held.Clear();
    }
}
