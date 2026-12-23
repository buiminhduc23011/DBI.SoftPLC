namespace DBI.Controller.Studio.Core.Services;

/// <summary>Studio.Core được dùng từ WPF và console, không có Visual Studio JoinableTaskFactory.</summary>
internal static class UiDispatch
{
    public static void Post(SynchronizationContext? context, Action action)
    {
        if (context is null || context == SynchronizationContext.Current) action();
        else
        {
#pragma warning disable VSTHRD001 // Điểm chuyển duy nhất về context của WPF, không có phụ thuộc Visual Studio.
            context.Post(static callback => ((Action)callback!).Invoke(), action);
#pragma warning restore VSTHRD001
        }
    }
}
