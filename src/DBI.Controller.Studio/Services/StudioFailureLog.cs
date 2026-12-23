using System.Diagnostics;
using System.IO;
using System.Text;

namespace DBI.Controller.Studio.Services;

/// <summary>Giữ tối đa 20 báo cáo lỗi ứng dụng, không ghi mã nguồn hay bộ nhớ PLC.</summary>
internal static class StudioFailureLog
{
    public static string? Record(Exception error)
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DBI.SoftPLC", "Studio", "Logs");
            var directory = Directory.CreateDirectory(folder);
            if (directory.LinkTarget != null) return null;
            string name = $"Studio-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Environment.ProcessId}.log";
            string path = Path.Combine(folder, name);
            string message = $"{DateTimeOffset.Now:O} | DBI.SoftPLC {typeof(App).Assembly.GetName().Version}\n{error}";
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                file.Write(Encoding.UTF8.GetBytes(message[..Math.Min(message.Length, 128 * 1024)]));
            foreach (var entry in directory.EnumerateFiles("Studio-????????-??????-???????-*.log")
                .Where(f => f.LinkTarget == null && f.Name.Split('-').Last().Split('.')[0].All(char.IsAsciiDigit))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(20))
            {
                try { entry.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
            }
            return path;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }
}
