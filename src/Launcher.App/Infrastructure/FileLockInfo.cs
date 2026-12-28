using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PerforceLauncher.App.Infrastructure;

/// <summary>Запрашивает у Windows Restart Manager список приложений, использующих локальный файл.</summary>
public static class FileLockInfo
{
    internal static bool IsLockError(string error) => Regex.IsMatch(error,
        "(?:used|in use|locked) by another process|sharing[ _]violation|another process has locked|" +
        "используется другим процессом|занят другим процессом|заблокирован[ао]? другим процессом|нарушение совместного доступа",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static async Task<string?> FindAsync(string error, string workspaceRoot)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(error) ||
            string.IsNullOrWhiteSpace(workspaceRoot) || !IsLockError(error)) return null;

        try
        {
            // Даже если Restart Manager занят, окно с исходной ошибкой должно открыться.
            return await Task.Run(() => Find(error, workspaceRoot)).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { return null; }
    }

    private static string? Find(string error, string workspaceRoot)
    {
        if (!Regex.IsMatch(workspaceRoot, @"^[A-Za-z]:[\\/]")) return null;
        var root = workspaceRoot.Replace('/', '\\').TrimEnd('\\') + '\\';

        // Сопоставление буквы диска с локальным томом проверяем до обращения к файловой системе.
        var device = new StringBuilder(512);
        if (QueryDosDeviceW(root[..2], device, device.Capacity) == 0 ||
            !Regex.IsMatch(device.ToString(), @"^\\Device\\HarddiskVolume[0-9]+$", RegexOptions.IgnoreCase)) return null;

        using var lines = new StringReader(error);
        while (lines.ReadLine() is { } line)
        {
            // В одном sync могут встретиться ошибки для нескольких разных файлов.
            if (!IsLockError(line)) continue;
            foreach (Match match in Regex.Matches(line,
                """(?:^|[\s"'(=:])(?<path>[A-Za-z]:[\\/][^:"\r\n]*?)(?=:\s|["'](?:[\s,:.]|$)| - (?:The process|Процесс|Sharing violation)|$)""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var path = match.Groups["path"].Value.Replace('/', '\\');
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (IsLocalFile(path)) return GetOwners(path);
                }
                catch (IOException) { /* Временный файл уже мог исчезнуть. */ }
                catch (UnauthorizedAccessException) { /* Пропускаем недоступный путь. */ }
            }
        }
        return null;
    }

    private static bool IsLocalFile(string path)
    {
        // Проверяем от корня диска, чтобы не пройти через ссылку или junction даже в пути к профилю.
        var current = path[..3];
        var attributes = FileAttributes.Directory;
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in path[3..].Split('\\'))
        {
            if (part.Length == 0 || part[^1] is '.' or ' ' || part.Contains('\uFFFD') ||
                part.IndexOfAny(invalid) >= 0) return false;
            current = Path.Join(current, part);
            attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
        }
        return (attributes & FileAttributes.Directory) == 0;
    }

    private static string? GetOwners(string path)
    {
        const int errorMoreData = 234;
        if (RmStartSession(out var session, 0, new StringBuilder(33)) != 0) return null;
        try
        {
            if (RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return null;
            uint count = 0, reasons = 0;
            if (RmGetList(session, out var needed, ref count, null, ref reasons) != errorMoreData || needed == 0)
                return null;

            var apps = new ProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out _, ref count, apps, ref reasons) != 0 || count == 0) return null;
            return string.Join(", ", apps.Take((int)count).Select(app =>
                string.IsNullOrWhiteSpace(app.Name) ? $"PID {app.Pid}" : $"{app.Name} (PID {app.Pid})"));
        }
        finally { RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public uint Pid;
        public FILETIME StartTime;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? ServiceName;
        public uint Type, Status, SessionId;
        public int Restartable;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint QueryDosDeviceW(string name, StringBuilder target, int capacity);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmRegisterResources(uint session, uint files,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] paths,
        uint apps, IntPtr processes, uint services, IntPtr names);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] ProcessInfo[]? apps, ref uint reasons);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmEndSession(uint session);
}
