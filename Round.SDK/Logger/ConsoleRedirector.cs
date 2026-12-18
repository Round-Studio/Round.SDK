using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Round.SDK.Logger;

public class ConsoleRedirector : IDisposable
{
    private static readonly ConcurrentDictionary<int, string> _threadNames = new();
    private readonly TextWriter _originalOutput;
    private readonly StreamWriter _writer;

    public ConsoleRedirector(string filePath, string timestampFormat = "HH:mm:ss.fff")
    {
        FileName = filePath;
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        _originalOutput = Console.Out;
        RegisterThread(Thread.CurrentThread, "Main");

        _writer = new StreamWriter(filePath, false, new UTF8Encoding(false)) { AutoFlush = true };
        Console.OutputEncoding = Encoding.UTF8;
        Console.SetOut(new ThreadAwareTextWriter(_writer, _originalOutput, timestampFormat));
    }

    public static string? FileName { get; private set; } = string.Empty;

    public void Dispose()
    {
        Console.SetOut(_originalOutput);
        _writer?.Dispose();
    }

    public static void RegisterThread(Thread thread, string name) =>
        _threadNames.AddOrUpdate(thread.ManagedThreadId, name, (_, _) => name);

    public static void UnregisterThread(Thread thread) => _threadNames.TryRemove(thread.ManagedThreadId, out _);

    private static string GetCallerLocation()
    {
        try
        {
            var stackTrace = new StackTrace(false);
            for (var i = 0; i < stackTrace.FrameCount; i++)
            {
                var method = stackTrace.GetFrame(i)?.GetMethod();
                if (method == null) continue;

                var declaringType = method.DeclaringType;
                if (declaringType == null) continue;

                var typeName = declaringType.FullName ?? "";
                if (typeName.Contains(nameof(ConsoleRedirector)) || typeName.StartsWith("System.") ||
                    typeName.StartsWith("Microsoft."))
                    continue;

                if (method.Name == "MoveNext" && typeof(IAsyncStateMachine).IsAssignableFrom(declaringType))
                {
                    var realMethod = declaringType.DeclaringType?.GetMethods(BindingFlags.Public |
                                                                             BindingFlags.NonPublic |
                                                                             BindingFlags.Instance |
                                                                             BindingFlags.Static)
                        .FirstOrDefault(m =>
                            m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType == declaringType);

                    if (realMethod != null)
                    {
                        return FormatName(realMethod.DeclaringType?.Name, realMethod.Name);
                    }

                    var rawName = declaringType.Name;
                    if (rawName.StartsWith("<") && rawName.Contains(">"))
                    {
                        var cleanName = rawName.Substring(1, rawName.IndexOf('>') - 1);
                        return FormatName(declaringType.DeclaringType?.Name, cleanName);
                    }
                }

                return FormatName(declaringType.Name, method.Name);
            }
        }
        catch
        {
        }

        return "Unknown";
    }

    private static string FormatName(string? className, string methodName)
    {
        if (string.IsNullOrEmpty(className)) className = "Global";

        var backtickIndex = className.IndexOf('`');
        if (backtickIndex > 0) className = className.Substring(0, backtickIndex);

        if (methodName.StartsWith("<") && methodName.Contains(">"))
        {
            methodName = methodName.Substring(1, methodName.IndexOf('>') - 1);
        }

        return $"{className}.{methodName}";
    }

    private static bool IsErrorMessage(string content)
    {
        if (string.IsNullOrEmpty(content)) return false;

        var errorKeywords = new[]
        {
            "error",
            "exception",
            "fail",
            "failed",
            "fatal",
            "crash",
            "stack trace",
            "   at "
        };

        var lowerContent = content.ToLowerInvariant();
        return errorKeywords.Any(keyword => lowerContent.Contains(keyword));
    }

    private class ThreadAwareTextWriter : TextWriter
    {
        private readonly object _lock = new();
        private readonly TextWriter _fileWriter;
        private readonly TextWriter _consoleOutput;
        private readonly string _tsFormat;
        private readonly StringBuilder _lineBuffer = new();
        private readonly object _consoleLock = new();

        public ThreadAwareTextWriter(TextWriter fileWriter, TextWriter consoleOutput, string tsFormat)
        {
            _fileWriter = fileWriter;
            _consoleOutput = consoleOutput;
            _tsFormat = tsFormat;
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_lock)
            {
                if (value == '\n') FlushBuffer();
                else if (value != '\r') _lineBuffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            foreach (var c in value) Write(c);
        }

        public override void WriteLine(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (value.EndsWith("\n") || value.EndsWith("\r"))
            {
                WriteLine(value.Substring(0, value.Length - 1));
                return;
            }

            Write(value);
            Write('\n');
        }

        private void FlushBuffer()
        {
            var content = _lineBuffer.ToString();
            _lineBuffer.Clear();

            if (string.IsNullOrWhiteSpace(content) && content.Length == 0)
            {
                _consoleOutput.WriteLine();
                _fileWriter.WriteLine();
                return;
            }

            var timestamp = DateTime.Now.ToString(_tsFormat);
            var caller = GetCallerLocation();
            var threadId = Thread.CurrentThread.ManagedThreadId;

            _threadNames.TryGetValue(threadId, out var threadName);
            var threadDisplay = threadName != null ? $"{threadId}({threadName})" : threadId.ToString();

            var contentPrefix = content.StartsWith('[') ? "" : " ";

            var formattedLine = $"[{timestamp}][#{threadDisplay}][{caller}]{contentPrefix}{content}";

            var isError = IsErrorMessage(content);

            lock (_consoleLock)
            {
                try
                {
                    if (isError)
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        _consoleOutput.WriteLine(formattedLine);
                        Console.ResetColor();
                    }
                    else
                    {
                        Console.ForegroundColor = ConsoleColor.DarkGray;
                        _consoleOutput.Write($"[{timestamp}]");

                        Console.ForegroundColor = ConsoleColor.Cyan;
                        _consoleOutput.Write($"[#{threadDisplay}]");

                        Console.ForegroundColor = ConsoleColor.Yellow;
                        _consoleOutput.Write($"[{caller}]");

                        Console.ForegroundColor = ConsoleColor.White;
                        _consoleOutput.Write($"{contentPrefix}{content}");

                        _consoleOutput.WriteLine();

                        Console.ResetColor();
                    }
                }
                catch
                {
                    _consoleOutput.WriteLine(formattedLine);
                }
            }

            _fileWriter.WriteLine(formattedLine);
        }

        public override void Flush()
        {
            lock (_lock)
            {
                if (_lineBuffer.Length > 0) FlushBuffer();
            }

            _fileWriter.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Flush();
            base.Dispose(disposing);
        }
    }
}