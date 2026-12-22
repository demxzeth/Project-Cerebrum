using System.Text;
using Longhouse.Core;
using Longhouse.Interop;

namespace Cerebrum.Mod;

/// <summary>
/// Thread-safe file logger writing timestamped entries with auto-flush, log-level filtering,
/// and size-based rotation (<c>cerebrum.log</c> -> <c>cerebrum.1.log</c>) while forwarding
/// messages to the underlying Longhouse <see cref="ILogger"/>.
/// </summary>
public sealed class CerebrumFileLogger : ILogger, IDisposable
{
    private const long MinRotationBytes = 64 * 1024;
    private const long DefaultMaxLogSizeBytes = 5L * 1024 * 1024;

    private readonly ILogger _inner;
    private readonly object _sync = new();
    private StreamWriter? _writer;
    private LhLogLevel _minimumLevel = LhLogLevel.Info;
    private long _maxLogSizeBytes = DefaultMaxLogSizeBytes;
    private long _currentBytes;
    private bool _disposed;

    public string LogFilePath { get; }

    public CerebrumFileLogger(string modDirectory, ILogger inner, string? logLevel = null, long maxLogSizeBytes = DefaultMaxLogSizeBytes)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        string safeDir = string.IsNullOrWhiteSpace(modDirectory) ? AppContext.BaseDirectory : modDirectory;
        LogFilePath = Path.Combine(safeDir, "cerebrum.log");

        Configure(logLevel, maxLogSizeBytes);

        try
        {
            Directory.CreateDirectory(safeDir);
            OpenWriterLocked();
            WriteLineLocked(LhLogLevel.Info, "=== Project Cerebrum session started ===");
        }
        catch (Exception ex)
        {
            _inner.Warn($"[Cerebrum] Could not open dedicated log file '{LogFilePath}': {ex.Message}");
        }
    }

    public void Configure(string? logLevel, long maxLogSizeBytes)
    {
        lock (_sync)
        {
            _minimumLevel = ParseLogLevel(logLevel);
            _maxLogSizeBytes = maxLogSizeBytes >= MinRotationBytes ? maxLogSizeBytes : DefaultMaxLogSizeBytes;
        }
    }

    public void Log(LhLogLevel level, string message)
    {
        LhLogLevel minLevel;
        lock (_sync)
        {
            minLevel = _minimumLevel;
        }

        if (level < minLevel)
        {
            return;
        }

        try
        {
            _inner.Log(level, message);
        }
        catch
        {
            // Never let inner logging failures disrupt gameplay.
        }

        lock (_sync)
        {
            if (_disposed || _writer == null)
            {
                return;
            }

            WriteLineLocked(level, message);
        }
    }

    private void OpenWriterLocked()
    {
        var stream = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _currentBytes = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
    }

    private void WriteLineLocked(LhLogLevel level, string message)
    {
        try
        {
            string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string lvl = level.ToString().ToUpperInvariant();
            string line = $"{ts} [{lvl}] {message}";

            _writer?.WriteLine(line);
            _currentBytes += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;

            if (_currentBytes >= _maxLogSizeBytes)
            {
                RotateLocked();
            }
        }
        catch
        {
            // Ignore file I/O errors during logging.
        }
    }

    private void RotateLocked()
    {
        try
        {
            _writer?.Dispose();
            _writer = null;

            string archivePath = Path.Combine(
                Path.GetDirectoryName(LogFilePath) ?? AppContext.BaseDirectory,
                "cerebrum.1.log");

            if (File.Exists(LogFilePath))
            {
                File.Move(LogFilePath, archivePath, overwrite: true);
            }

            OpenWriterLocked();
        }
        catch
        {
            // Attempt to reopen writer even if rotation failed.
            if (_writer == null)
            {
                try
                {
                    OpenWriterLocked();
                }
                catch
                {
                    // Ignore.
                }
            }
        }
    }

    private static LhLogLevel ParseLogLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return LhLogLevel.Info;
        }

        return level.Trim().ToLowerInvariant() switch
        {
            "trace" => LhLogLevel.Trace,
            "debug" => LhLogLevel.Debug,
            "info" => LhLogLevel.Info,
            "warn" or "warning" => LhLogLevel.Warn,
            "error" => LhLogLevel.Error,
            "fatal" => LhLogLevel.Fatal,
            _ => LhLogLevel.Info
        };
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            WriteLineLocked(LhLogLevel.Info, "=== Project Cerebrum session ended ===");
            _disposed = true;

            try
            {
                _writer?.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }

            _writer = null;
        }
    }
}
