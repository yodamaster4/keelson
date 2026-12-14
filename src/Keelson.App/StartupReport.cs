using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows;

namespace Keelson;

internal static class CrashReport
{
    private static int _shown;
    private static IOperationLog? _log;

    public static void Attach(IOperationLog log) => _log = log;

    public static void Show(string summary, Exception? exception)
    {
        var text = new StringBuilder();
        text.AppendLine(summary);
        text.AppendLine();
        if (exception is not null)
            text.AppendLine(exception.ToString());
        string? path = null;
        try
        {
            _log?.Error(summary, exception);
            path = string.IsNullOrWhiteSpace(_log?.FilePath) ? null : _log.FilePath;
        }
        catch (Exception)
        {
            // The operation log may already be closed. A separate crash file is written next.
        }

        path ??= LogLocations.WriteText("keelson-crash", text.ToString());
        if (Interlocked.Exchange(ref _shown, 1) != 0)
            return;
        var body = summary;
        if (exception is not null)
            body += Environment.NewLine + Environment.NewLine + exception.Message;
        body += path is null
            ? Environment.NewLine + Environment.NewLine + "Keelson could not write a log file."
            : Environment.NewLine + Environment.NewLine + "The full exception was written to:" + Environment.NewLine + path;
        try
        {
            MessageBox.Show(body, "Keelson", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception)
        {
            // The windowing system is already failing. The log file is the remaining record.
        }
    }
}

internal static class ProcessFacts
{
    public static int ParentProcessId()
    {
        var info = new ProcessBasicInformation();
        var status = NtQueryInformationProcess(GetCurrentProcess(), 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
        return status == 0 ? info.InheritedFromUniqueProcessId.ToInt32() : -1;
    }

    public static string Elevation()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity is null)
                return "user=(none) role=false tokenElevationType=unknown elevated=false";
            var role = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            var tokenType = TokenElevationType(identity.Token);
            var elevated = role || tokenType == 2;
            return $"user={identity.Name} role={role} tokenElevationType={tokenType} elevated={elevated}";
        }
        catch (Exception ex)
        {
            return "elevation check failed: " + ex.Message;
        }
    }

    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity is null)
                return false;
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return true;
            return TokenElevationType(identity.Token) == 2;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int TokenElevationType(IntPtr token)
    {
        // TokenElevationType = 18. 1 = default, 2 = full, 3 = limited.
        if (!GetTokenInformation(token, 18, out var elevation, sizeof(int), out _))
            return -1;
        return elevation;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out int elevationType, int length, out int returned);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }
}

internal static class StartupReport
{
    public static string Summary(string logPath)
    {
        var lines = new StringBuilder();
        lines.AppendLine($"Keelson {BuildStamp.Version} commit {BuildStamp.Commit} built {BuildStamp.BuiltAtUtc}");
        lines.AppendLine("Command line: " + Environment.CommandLine);
        lines.AppendLine($"pid={Environment.ProcessId} parent={ProcessFacts.ParentProcessId()}");
        lines.AppendLine(ProcessFacts.Elevation());
        lines.AppendLine("Process: " + Environment.ProcessPath);
        lines.AppendLine("OS: " + Environment.OSVersion);
        lines.AppendLine("Bundle extract: " + Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR"));
        lines.AppendLine("Log: " + logPath);
        lines.AppendLine("Disk listing starts after the window is on screen and is appended to that log.");
        return lines.ToString();
    }

    public static void WriteToParentConsole(string text)
    {
        if (!AttachConsole(-1))
            return;
        try
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.WriteLine(text);
        }
        catch (Exception)
        {
            // A GUI process has no console of its own. The log and message box still carry the text.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
