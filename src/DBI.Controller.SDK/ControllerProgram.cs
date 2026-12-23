#nullable enable
using System;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.SDK.IO;

namespace DBI.Controller.SDK;

/// <summary>
/// Class cơ sở cho toàn bộ chương trình điều khiển C# của người dùng (tương tự OB1 trong PLC).
/// </summary>
public abstract class ControllerProgram : IControllerProgramContract
{
    private IOContainer? _io;

    /// <summary>
    /// Cổng I/O có kiểu dữ liệu sinh từ bảng tag, ví dụ <c>IO.StartButton</c>.
    /// </summary>
    public IOContainer IO => _io ?? throw new InvalidOperationException(
        "Program has not been initialized with a Memory Image from Runtime.");

    /// <summary>
    /// Alias tương thích ngược của <see cref="IO"/>.
    /// </summary>
    [Obsolete("Use IO.")]
    public IOContainer IOStore => IO;

    /// <summary>
    /// Khởi tạo Memory Image từ Runtime cho chương trình.
    /// </summary>
    public void Initialize(IMemoryImage memoryImage)
    {
        _io = new IOContainer(memoryImage);
    }

    /// <summary>
    /// Gọi một lần trước mỗi lượt RUN. Khởi tạo trạng thái nội bộ cần đặt lại tại đây.
    /// </summary>
    public virtual void OnStart()
    {
    }

    /// <summary>
    /// Gọi đồng bộ theo chu kỳ của dự án. Tránh đợi, I/O chặn luồng và tác vụ bất đồng bộ.
    /// </summary>
    public abstract void Execute();

    /// <summary>
    /// Khởi chạy 1 lần duy nhất khi Soft PLC Runtime dừng.
    /// </summary>
    public virtual void OnStop()
    {
    }
}
