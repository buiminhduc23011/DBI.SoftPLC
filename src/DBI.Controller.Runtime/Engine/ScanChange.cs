using DBI.Controller.Core.Interfaces;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Engine;

internal enum ChangeKind { Write, Force, Release, ReleaseAll, Simulate }

/// <summary>
/// Chỉ luồng scan áp dụng lệnh. Hoàn tất phản hồi và journal trên luồng gửi yêu cầu.
/// </summary>
internal sealed class ScanChange(string name, object value, ChangeKind kind)
{
    private readonly TaskCompletionSource<WriteTagResponse> _reply =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly WriteTagResponse Applied = new(true, null);
    public Task<WriteTagResponse> Completion => _reply.Task;

    public void Reject(string message) => _reply.TrySetResult(new(false, message));

    public void Apply(IMemoryImage image)
    {
        try
        {
            if (kind == ChangeKind.Write)
            {
                switch (value)
                {
                    case bool b: image.SetBool(name, b); break;
                    case int i: image.SetInt(name, i); break;
                    case float f: image.SetFloat(name, f); break;
                    default: throw new InvalidOperationException("Kiểu giá trị ghi không hợp lệ.");
                }
            }
            else if (image is IForceLayer layer)
            {
                if (kind == ChangeKind.Force) layer.SetForce(name, value);
                else if (kind == ChangeKind.Release) layer.ClearForce(name);
                else if (kind == ChangeKind.ReleaseAll) layer.ClearAllForces();
                else throw new InvalidOperationException("Lệnh thay đổi không hợp lệ.");
            }
            else throw new InvalidOperationException("Ảnh I/O không hỗ trợ Force.");
            _reply.TrySetResult(Applied);
        }
        catch (Exception ex)
        {
            Reject(ex.Message);
            throw;
        }
    }
}
