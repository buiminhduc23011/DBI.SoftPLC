using DBI.Controller.Core.Interfaces;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Loading;

namespace DBI.Controller.Runtime.Host;

public record SwapResult(bool Ok, IControllerProgramContract? Program, string? Error = null, string? ErrorCode = null)
{
    public static SwapResult Failure(string error, string errorCode) => new(false, null, error, errorCode);
}

/// <summary>
/// Thay chương trình đang chạy. ADR-004: v1 chỉ Cold Restart, nhưng để sẵn đường cho Hot Reload
/// bằng cách đi qua interface này thay vì gọi thẳng <see cref="UserProgramLoader"/>.
/// </summary>
public interface IProgramSwapper
{
    Task<SwapResult> SwapAsync(byte[] assemblyBytes, SwapMode mode, IMemoryImage memoryImage, CancellationToken ct = default);

    /// <summary>Gỡ chương trình đang nạp. Host chịu trách nhiệm gọi OnStop trước đó.</summary>
    void Unload();
}

public sealed class ColdRestartSwapper : IProgramSwapper
{
    private readonly UserProgramLoader _loader = new();

    public Task<SwapResult> SwapAsync(
        byte[] assemblyBytes,
        SwapMode mode,
        IMemoryImage memoryImage,
        CancellationToken ct = default)
    {
        if (mode == SwapMode.HotReload)
        {
            return Task.FromResult(SwapResult.Failure(
                "Runtime này chưa hỗ trợ Hot Reload. Dùng Cold Restart: Runtime sẽ dừng, nạp " +
                "chương trình mới rồi chạy lại.",
                ErrorCodes.HotReloadUnsupported));
        }

        if (assemblyBytes.Length == 0)
        {
            return Task.FromResult(SwapResult.Failure(
                "Assembly rỗng — không có gì để nạp.", ErrorCodes.AssemblyLoadFailed));
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            var program = _loader.Load(assemblyBytes, memoryImage);
            return Task.FromResult(new SwapResult(true, program));
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult(SwapResult.Failure(ex.Message, ErrorCodes.NoProgramEntryPoint));
        }
        catch (Exception ex)
        {
            return Task.FromResult(SwapResult.Failure(
                $"Nạp assembly thất bại: {ex.Message}", ErrorCodes.AssemblyLoadFailed));
        }
    }

    public void Unload() => _loader.UnloadProgram();
}
