using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Waffle.Browse.App.Settings;

namespace Waffle.Browse.App.Diagnostics;

internal static class ApplicationDiagnosticLogger
{
    internal const int MaxRetainedSessionFiles = 10;
    internal const long MaxSessionBytes = 4 * 1024 * 1024;
    private const int MaxQueuedEntries = 2048;
    private const int MaxDetailLength = 2048;

    private static readonly ConcurrentQueue<string> PendingEntries = new();
    private static readonly ConcurrentDictionary<long, ActiveOperationState> ActiveOperations = new();
    private static readonly AutoResetEvent WriterSignal = new(initialState: false);
    private static readonly object LifecycleGate = new();
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    private static Thread? writerThread;
    private static string? logPath;
    private static string? sessionHeaderEntry;
    private static long sessionStartedTimestamp;
    private static long nextSequence;
    private static long nextOperationId;
    private static int pendingEntryCount;
    private static int droppedEntryCount;
    private static int started;
    private static int stopping;

    public static string? LogPath => Volatile.Read(ref logPath);

    public static void StartSession()
    {
        lock (LifecycleGate)
        {
            if (Volatile.Read(ref started) != 0)
            {
                return;
            }

            try
            {
                var directory = Path.Combine(ApplicationDataPath.Resolve(), "diagnostics");
                Directory.CreateDirectory(directory);
                DeleteExpiredSessionFiles(directory);

                var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss.fff", CultureInfo.InvariantCulture);
                logPath = Path.Combine(directory, $"app-{timestamp}-p{Environment.ProcessId}.log");
                sessionStartedTimestamp = Stopwatch.GetTimestamp();
                Volatile.Write(ref started, 1);

                writerThread = new Thread(WriterLoop)
                {
                    IsBackground = true,
                    Name = "Waffle diagnostics writer"
                };
                writerThread.Start();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                logPath = null;
                Volatile.Write(ref started, 1);
            }
        }

        var entryAssembly = Assembly.GetEntryAssembly();
        var version = entryAssembly?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            ?? entryAssembly?.GetName().Version?.ToString()
            ?? "unknown";
        var headerEntry = FormatEntry(
            "session.start",
            $"version={version};runtime={RuntimeInformation.FrameworkDescription};" +
            $"os={RuntimeInformation.OSDescription};architecture={RuntimeInformation.ProcessArchitecture}");
        sessionHeaderEntry = headerEntry;
        if (LogPath is not null)
        {
            Enqueue(headerEntry);
        }
    }

    public static void Shutdown()
    {
        if (Volatile.Read(ref started) == 0 || Interlocked.CompareExchange(ref stopping, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Enqueue(FormatEntry("session.end", null));
        }
        finally
        {
            // State 1 blocks new producers; state 2 lets the writer exit after the final entry.
            Volatile.Write(ref stopping, 2);
            WriterSignal.Set();
        }

        writerThread?.Join(TimeSpan.FromSeconds(2));
    }

    public static void Flush(TimeSpan timeout)
    {
        if (Volatile.Read(ref started) == 0)
        {
            return;
        }

        WriterSignal.Set();
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Volatile.Read(ref pendingEntryCount) > 0 && Stopwatch.GetTimestamp() < deadline)
        {
            Thread.Sleep(10);
        }
    }

    public static void Write(string eventName, string? details = null)
    {
        if (Volatile.Read(ref started) == 0 || Volatile.Read(ref stopping) != 0 || LogPath is null)
        {
            return;
        }

        Enqueue(FormatEntry(eventName, details));
    }

    public static void WriteException(string eventName, Exception exception, string? details = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var exceptionDetails =
            $"exception={exception.GetType().FullName};hresult=0x{exception.HResult:X8};" +
            $"messageLength={exception.Message.Length};stack={SanitizeStackTrace(exception.StackTrace)}";
        Write(eventName, string.IsNullOrWhiteSpace(details) ? exceptionDetails : $"{details};{exceptionDetails}");
    }

    public static DiagnosticOperation BeginOperation(
        string name,
        string? details = null,
        bool logTransitions = true,
        int slowThresholdMilliseconds = 500)
    {
        if (Volatile.Read(ref started) == 0 || Volatile.Read(ref stopping) != 0)
        {
            return DiagnosticOperation.Disabled;
        }

        var id = Interlocked.Increment(ref nextOperationId);
        var state = new ActiveOperationState(
            id,
            NormalizeToken(name),
            Stopwatch.GetTimestamp(),
            logTransitions,
            slowThresholdMilliseconds);
        ActiveOperations[id] = state;
        if (logTransitions)
        {
            Write("operation.begin", OperationDetails(state, details));
        }

        return new DiagnosticOperation(id);
    }

    public static string DescribeActiveOperations()
    {
        var now = Stopwatch.GetTimestamp();
        var descriptions = ActiveOperations.Values
            .OrderBy(state => state.Id)
            .Take(8)
            .Select(state =>
                $"{state.Id}:{state.Name}/{state.Stage}/{ElapsedMilliseconds(state.StartTimestamp, now):F0}ms")
            .ToArray();
        return descriptions.Length == 0 ? "-" : string.Join(',', descriptions);
    }

    internal static string NormalizeDetailsForTest(string value, int maximumLength = MaxDetailLength) =>
        NormalizeDetails(value, maximumLength);

    internal static void UpdateOperation(long id, string stage, string? details)
    {
        if (!ActiveOperations.TryGetValue(id, out var state))
        {
            return;
        }

        state.Stage = NormalizeToken(stage);
        if (state.LogTransitions)
        {
            Write("operation.stage", OperationDetails(state, details));
        }
    }

    internal static void FailOperation(long id, Exception exception, string? details)
    {
        if (!ActiveOperations.TryGetValue(id, out var state))
        {
            return;
        }

        state.Stage = "error";
        WriteException("operation.error", exception, OperationDetails(state, details));
    }

    internal static void EndOperation(long id, string? details)
    {
        if (!ActiveOperations.TryRemove(id, out var state))
        {
            return;
        }

        var elapsedMilliseconds = ElapsedMilliseconds(state.StartTimestamp, Stopwatch.GetTimestamp());
        if (state.LogTransitions)
        {
            Write("operation.end", OperationDetails(state, details, elapsedMilliseconds));
        }
        else if (elapsedMilliseconds >= state.SlowThresholdMilliseconds)
        {
            Write("operation.slow", OperationDetails(state, details, elapsedMilliseconds));
        }
    }

    private static string OperationDetails(
        ActiveOperationState state,
        string? details,
        double? elapsedMilliseconds = null)
    {
        var value = $"id={state.Id};name={state.Name};stage={state.Stage}";
        if (elapsedMilliseconds is not null)
        {
            value += $";elapsedMs={elapsedMilliseconds.Value:F0}";
        }

        return string.IsNullOrWhiteSpace(details) ? value : $"{value};{details}";
    }

    private static void Enqueue(string entry)
    {
        if (Interlocked.Increment(ref pendingEntryCount) > MaxQueuedEntries)
        {
            Interlocked.Decrement(ref pendingEntryCount);
            Interlocked.Increment(ref droppedEntryCount);
            return;
        }

        PendingEntries.Enqueue(entry);
        WriterSignal.Set();
    }

    private static string FormatEntry(string eventName, string? details)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsedMilliseconds = sessionStartedTimestamp == 0
            ? 0
            : ElapsedMilliseconds(sessionStartedTimestamp, now);
        var builder = new StringBuilder(256);
        builder.Append(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        builder.Append(" seq=").Append(Interlocked.Increment(ref nextSequence));
        builder.Append(" elapsedMs=").Append(elapsedMilliseconds.ToString("F0", CultureInfo.InvariantCulture));
        builder.Append(" pid=").Append(Environment.ProcessId);
        builder.Append(" tid=").Append(GetCurrentThreadId());
        builder.Append(" mtid=").Append(Environment.CurrentManagedThreadId);
        builder.Append(" event=").Append(NormalizeToken(eventName));
        if (!string.IsNullOrWhiteSpace(details))
        {
            builder.Append(" details=").Append(NormalizeDetails(details, MaxDetailLength));
        }

        return builder.ToString();
    }

    private static void WriterLoop()
    {
        while (Volatile.Read(ref stopping) != 2 || Volatile.Read(ref pendingEntryCount) > 0)
        {
            WriterSignal.WaitOne(TimeSpan.FromMilliseconds(500));
            while (WritePendingEntries())
            {
            }
        }

        while (WritePendingEntries())
        {
        }
    }

    private static bool WritePendingEntries()
    {
        var path = LogPath;
        if (path is null)
        {
            DrainPendingEntries();
            Interlocked.Exchange(ref droppedEntryCount, 0);
            return false;
        }

        var builder = new StringBuilder();
        var dequeuedEntryCount = 0;
        var dropped = Interlocked.Exchange(ref droppedEntryCount, 0);
        if (dropped > 0)
        {
            builder.AppendLine(FormatEntry("log.entries-dropped", $"count={dropped}"));
        }

        while (PendingEntries.TryDequeue(out var entry))
        {
            dequeuedEntryCount++;
            builder.AppendLine(entry);
            if (builder.Length >= 64 * 1024)
            {
                break;
            }
        }

        if (builder.Length == 0)
        {
            return false;
        }

        try
        {
            var currentLength = File.Exists(path) ? new FileInfo(path).Length : 0;
            var content = builder.ToString();
            var bytes = Utf8WithoutBom.GetByteCount(content);
            if (currentLength + bytes > MaxSessionBytes)
            {
                var rotationMarker = FormatEntry("log.rotated", $"previousBytes={currentLength}");
                var rotatedContent = string.IsNullOrWhiteSpace(sessionHeaderEntry)
                    ? content + rotationMarker + Environment.NewLine
                    : sessionHeaderEntry + Environment.NewLine + content + rotationMarker + Environment.NewLine;
                File.WriteAllText(path, rotatedContent, Utf8WithoutBom);
            }
            else
            {
                File.AppendAllText(path, content, Utf8WithoutBom);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Diagnostics must never change application behavior.
        }
        finally
        {
            if (dequeuedEntryCount > 0)
            {
                Interlocked.Add(ref pendingEntryCount, -dequeuedEntryCount);
            }
        }

        return true;
    }

    private static void DrainPendingEntries()
    {
        while (PendingEntries.TryDequeue(out _))
        {
            Interlocked.Decrement(ref pendingEntryCount);
        }
    }

    private static void DeleteExpiredSessionFiles(string directory)
    {
        try
        {
            var expiredFiles = new DirectoryInfo(directory)
                .EnumerateFiles("app-*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxRetainedSessionFiles - 1)
                .ToArray();
            foreach (var file in expiredFiles)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string NormalizeDetails(string value, int maximumLength)
    {
        var normalized = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ');

        normalized = RedactFolder(normalized, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%");
        normalized = RedactFolder(normalized, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%");
        normalized = RedactFolder(normalized, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%");
        return normalized.Length <= maximumLength ? normalized : normalized[..maximumLength] + "...";
    }

    private static string RedactFolder(string value, string folder, string replacement) =>
        string.IsNullOrWhiteSpace(folder)
            ? value
            : value.Replace(folder, replacement, StringComparison.OrdinalIgnoreCase);

    private static string SanitizeStackTrace(string? stackTrace)
    {
        if (string.IsNullOrWhiteSpace(stackTrace))
        {
            return "-";
        }

        return string.Join(" | ", stackTrace
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(frame =>
            {
                var sourcePathIndex = frame.IndexOf(" in ", StringComparison.Ordinal);
                return sourcePathIndex >= 0 ? frame[..sourcePathIndex] : frame;
            }));
    }

    private static string NormalizeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var characters = value
            .Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_'
                ? character
                : '_')
            .ToArray();
        return new string(characters);
    }

    private static double ElapsedMilliseconds(long start, long end) =>
        (end - start) * 1000d / Stopwatch.Frequency;

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private sealed class ActiveOperationState(
        long id,
        string name,
        long startTimestamp,
        bool logTransitions,
        int slowThresholdMilliseconds)
    {
        public long Id { get; } = id;
        public string Name { get; } = name;
        public long StartTimestamp { get; } = startTimestamp;
        public bool LogTransitions { get; } = logTransitions;
        public int SlowThresholdMilliseconds { get; } = slowThresholdMilliseconds;
        public volatile string Stage = "begin";
    }
}

internal sealed class DiagnosticOperation : IDisposable
{
    internal static readonly DiagnosticOperation Disabled = new(0);

    private readonly long id;
    private int disposed;

    internal DiagnosticOperation(long id)
    {
        this.id = id;
    }

    public void Stage(string stage, string? details = null)
    {
        if (id != 0 && Volatile.Read(ref disposed) == 0)
        {
            ApplicationDiagnosticLogger.UpdateOperation(id, stage, details);
        }
    }

    public void Fail(Exception exception, string? details = null)
    {
        if (id != 0 && Volatile.Read(ref disposed) == 0)
        {
            ApplicationDiagnosticLogger.FailOperation(id, exception, details);
        }
    }

    public void Dispose() => Complete();

    public void Complete(string? details = null)
    {
        if (id == 0 || Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        ApplicationDiagnosticLogger.EndOperation(id, details);
    }
}
