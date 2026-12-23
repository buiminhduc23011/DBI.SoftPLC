using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DBI.Controller.Core.Interfaces;

namespace DBI.Controller.Runtime.Loading;

/// <summary>
/// Nạp DLL đã xác minh trực tiếp từ bộ nhớ. Context riêng chỉ dùng để giải phóng phiên bản cũ,
/// không phải sandbox. Chỉ vận hành mã C# tin cậy.
/// </summary>
public sealed class UserProgramLoader
{
    private AssemblyLoadContext? _context;
    public IControllerProgramContract? CurrentProgram { get; private set; }

    public IControllerProgramContract LoadProgramFromAssembly(string dllPath, IMemoryImage memoryImage) =>
        Load(File.ReadAllBytes(dllPath), memoryImage);

    public IControllerProgramContract Load(byte[] assemblyBytes, IMemoryImage memoryImage)
    {
        var candidate = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = new MemoryStream(assemblyBytes, writable: false);
            var assembly = candidate.LoadFromStream(stream);
            var types = assembly.GetTypes().Where(t => !t.IsAbstract && !t.ContainsGenericParameters &&
                typeof(IControllerProgramContract).IsAssignableFrom(t)).ToArray();
            if (types.Length != 1 || types[0].GetConstructor(Type.EmptyTypes) == null)
                throw new InvalidOperationException("Assembly DLL must contain exactly one ControllerProgram with a public parameterless constructor.");

            // Gói cũ hoặc DLL biên dịch bên ngoài có thể chứa async void. Không tạo instance khi
            // callback vòng đời trả về trước khi hoàn thành và có thể ghi ra ngoài chu kỳ.
            var callbacks = types[0].GetInterfaceMap(typeof(IControllerProgramContract)).TargetMethods;
            foreach (var method in callbacks)
                if (method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false))
                    throw new InvalidOperationException($"DBI003 · {method.Name} must run synchronously. async void is not supported.");

            var program = (IControllerProgramContract)Activator.CreateInstance(types[0])!;
            program.Initialize(memoryImage);
            UnloadProgram();
            _context = candidate;
            return CurrentProgram = program;
        }
        catch
        {
            candidate.Unload();
            throw;
        }
    }

    public void UnloadProgram()
    {
        // RuntimeHost đã gọi OnStop đúng một lần trước khi gỡ.
        CurrentProgram = null;
        _context?.Unload();
        _context = null;
    }
}
