using System.Text;
using AirBridge.Core;

namespace AirBridge.App;

internal sealed class RuntimeLog : IDisposable
{
    internal const long DefaultMaximumBytes = 2 * 1024 * 1024;
    internal const int DefaultRetainedFiles = 4;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly long _maximumBytes;
    private readonly int _retainedFiles;
    private bool _disposed;

    internal RuntimeLog(string directory, long maximumBytes = DefaultMaximumBytes, int retainedFiles = DefaultRetainedFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (maximumBytes < 1024) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (retainedFiles is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(retainedFiles));
        Directory.CreateDirectory(directory);
        _path = System.IO.Path.Combine(directory, "airbridge.log");
        _maximumBytes = maximumBytes;
        _retainedFiles = retainedFiles;
    }

    internal string Path => _path;

    internal void Write(string level, string area, string message, Exception? exception = null)
    {
        var detail = exception is null ? message : $"{message}{Environment.NewLine}{exception}";
        var line = $"{DateTimeOffset.Now:O} [{Normalize(level)}] [{Normalize(area)}] {AgentActivitySanitizer.RedactTransportIdentifiers(detail)}{Environment.NewLine}";
        lock (_gate)
        {
            if (_disposed) return;
            RotateIfNeeded(_path, Encoding.UTF8.GetByteCount(line), _maximumBytes, _retainedFiles);
            File.AppendAllText(_path, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    internal static void RotateIfNeeded(string path, int incomingBytes, long maximumBytes = DefaultMaximumBytes, int retainedFiles = DefaultRetainedFiles)
    {
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (length + incomingBytes <= maximumBytes) return;
        var oldest = $"{path}.{retainedFiles}";
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var index = retainedFiles - 1; index >= 1; index--)
        {
            var source = $"{path}.{index}";
            if (File.Exists(source)) File.Move(source, $"{path}.{index + 1}");
        }
        if (File.Exists(path)) File.Move(path, $"{path}.1");
    }

    private static string Normalize(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }
}

internal static class AppLog
{
    private static RuntimeLog? _current;
    internal static string DirectoryPath => System.IO.Path.Combine(RuntimeProfile.DataDirectory, "logs");

    internal static void Initialize()
    {
        if (Volatile.Read(ref _current) is not null) return;
        var created = new RuntimeLog(DirectoryPath);
        if (Interlocked.CompareExchange(ref _current, created, null) is not null) created.Dispose();
    }

    internal static void Info(string area, string message) => Volatile.Read(ref _current)?.Write("INFO", area, message);
    internal static void Warning(string area, string message) => Volatile.Read(ref _current)?.Write("WARN", area, message);
    internal static void Error(string area, string message, Exception? exception = null) => Volatile.Read(ref _current)?.Write("ERROR", area, message, exception);

    internal static void Shutdown()
    {
        var current = Interlocked.Exchange(ref _current, null);
        current?.Dispose();
    }
}
