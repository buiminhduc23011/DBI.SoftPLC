using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

/// <summary>
/// Nội dung mẫu cho khối mới. Mọi mẫu phải biên dịch được ngay mà không cần sửa gì.
/// </summary>
public static class BlockTemplates
{
    /// <summary>Namespace của toàn bộ code người dùng — cố định để phase-07 nạp assembly biết chỗ tìm.</summary>
    public const string UserNamespace = "UserProgram";

    public static string For(BlockKind kind, string blockName) => kind switch
    {
        BlockKind.Main => Main(blockName),
        BlockKind.FunctionBlock => FunctionBlock(blockName),
        BlockKind.Function => Function(blockName),
        BlockKind.DataBlock => DataBlock(blockName),
        _ => FunctionBlock(blockName)
    };

    /// <summary>Khối chính — Runtime gọi <c>Execute()</c> mỗi chu kỳ quét (tương tự OB1).</summary>
    public static string Main(string blockName = "Main") => $$"""
        using System;
        using DBI.Controller.SDK;
        using DBI.Controller.SDK.IO;
        using DBI.Controller.SDK.Primitives;

        namespace {{UserNamespace}};

        /// <summary>
        /// Main program block (Main / OB1).
        /// Runtime calls Execute() repeatedly on each scan cycle (Scan Interval).
        /// </summary>
        public class {{blockName}} : ControllerProgram
        {
            // Declare shared Function Blocks, Timers, and Counters here
            // private readonly Conveyor _conveyor = new();

            /// <summary>Runs before each RUN cycle. Reset internal variables and timers that need re-initialization.</summary>
            public override void OnStart()
            {
            }

            /// <summary>Main scan loop — executes continuously every cycle.</summary>
            public override void Execute()
            {
                // Basic control example:
                // IO["ConveyorRun"] = IO["StartButton"] && !IO["StopButton"];
            }

            /// <summary>Runs once when the Runtime stops.</summary>
            public override void OnStop()
            {
            }
        }
        """;

    /// <summary>Khối chức năng có trạng thái riêng — giữ timer, counter, cờ nội bộ giữa các chu kỳ.</summary>
    public static string FunctionBlock(string blockName) => $$"""
        using System;
        using DBI.Controller.SDK;
        using DBI.Controller.SDK.IO;
        using DBI.Controller.SDK.Primitives;

        namespace {{UserNamespace}};

        /// <summary>
        /// Stateful Function Block.
        /// Preserves timers, counters, and internal state across scan cycles.
        /// </summary>
        public class {{blockName}}
        {
            // Declare Timers, Counters, or internal state here
            // private readonly Ton _timer = new();
            // private readonly CounterUp _counter = new();

            /// <summary>Executes the block logic on each scan cycle.</summary>
            public void Execute(IOContainer IO)
            {
                // Write control logic here
            }
        }
        """;

    /// <summary>Hàm thuần không trạng thái — vào ra rõ ràng, gọi lúc nào cũng cho cùng kết quả.</summary>
    public static string Function(string blockName) => $$"""
        using System;

        namespace {{UserNamespace}};

        /// <summary>
        /// Pure stateless Function — retains no state between scan cycles.
        /// </summary>
        public static class {{blockName}}
        {
            public static double Scale(double rawValue, double inMin, double inMax, double outMin, double outMax)
            {
                if (Math.Abs(inMax - inMin) < double.Epsilon) return outMin;
                return (rawValue - inMin) / (inMax - inMin) * (outMax - outMin) + outMin;
            }
        }
        """;

    /// <summary>Khối dữ liệu — hằng số công thức, tham số máy.</summary>
    public static string DataBlock(string blockName) => $$"""
        namespace {{UserNamespace}};

        /// <summary>
        /// Data Block: recipe constants and machine configuration parameters.
        /// </summary>
        public static class {{blockName}}
        {
            public const int DefaultSpeed = 100;
            public const int MaxTimeoutMs = 5000;
        }
        """;

    /// <summary>
    /// <c>.gitignore</c> sinh kèm project mới. <c>.dbistudio/</c> chứa layout AvalonDock của
    /// từng máy — không commit.
    /// </summary>
    public const string GitIgnore = """
        # DBI.SoftPLC window layout — machine-specific, do not commit
        .dbistudio/

        # Build outputs
        bin/
        obj/
        """;
}
