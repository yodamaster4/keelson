namespace Keelson;

public interface IOperationLog
{
    string FilePath { get; }
    void Info(string message);
    void Warning(string message);
    void Error(string message, Exception? exception = null);
}

public sealed class FileOperationLog : IOperationLog, IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter _writer;

    public FileOperationLog(string? directory = null)
    {
        var folder = LogLocations.FirstWritable(LogLocations.Candidates(directory))
            ?? throw new IOException(
                "Keelson could not create a log folder in ProgramData, LocalAppData, TEMP, or next to the program.");

        FilePath = Path.Combine(folder, $"keelson-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        _writer = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true
        };
    }

    public string FilePath { get; }

    public void Info(string message) => Write("INFO", message, null);

    public void Warning(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    public void Dispose()
    {
        lock (_gate)
            _writer.Dispose();
    }

    private void Write(string level, string message, Exception? exception)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}";
        if (exception is not null)
            line += Environment.NewLine + exception;
        lock (_gate)
        {
            _writer.WriteLine(line);
            _writer.Flush();
            if (_writer.BaseStream is FileStream file)
                file.Flush(true);
        }
    }
}

public sealed class StartupTrace
{
    private int _number;
    private readonly IOperationLog _log;

    public StartupTrace(IOperationLog log) => _log = log;

    public void Mark(string message)
    {
        var number = Interlocked.Increment(ref _number);
        _log.Info($"{number:00} {message}");
    }
}
