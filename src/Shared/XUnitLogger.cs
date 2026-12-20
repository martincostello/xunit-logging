// Copyright (c) Martin Costello, 2018. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Text;
using Microsoft.Extensions.Logging;

namespace MartinCostello.Logging.XUnit;

/// <summary>
/// A class representing an <see cref="ILogger"/> to use with xunit.
/// </summary>
public partial class XUnitLogger : ILogger
{
    //// Based on https://github.com/dotnet/runtime/blob/65067052e433eda400c5e7cc9f7b21c84640f901/src/libraries/Microsoft.Extensions.Logging.Console/src/ConsoleLogger.cs#L41-L66

    /// <summary>
    /// The padding to use for log levels.
    /// </summary>
    private const string LogLevelPadding = ": ";

    /// <summary>
    /// The initial capacity of the builder cached for each thread to generate log messages.
    /// </summary>
    private const int InitialBuilderCapacity = 256;

    /// <summary>
    /// The maximum capacity of the builder cached for each thread to generate log messages.
    /// </summary>
    private const int MaximumBuilderCapacity = 2048;

    /// <summary>
    /// The approximate length of the timestamp, log level, event Id and new lines of a log message.
    /// </summary>
    private const int MessageOverhead = 64;

    /// <summary>
    /// The padding to use for messages. This field is read-only.
    /// </summary>
    private static readonly string MessagePadding = new(' ', GetLogLevelString(LogLevel.Debug).Length + LogLevelPadding.Length);

    /// <summary>
    /// The padding to use for new lines. This field is read-only.
    /// </summary>
    private static readonly string NewLineWithMessagePadding = Environment.NewLine + MessagePadding;

    /// <summary>
    /// The current builder to use to generate log messages.
    /// </summary>
    [ThreadStatic]
    private static StringBuilder? _logBuilder;

    /// <summary>
    /// The current list to use to enumerate the log scopes.
    /// </summary>
    [ThreadStatic]
    private static List<XUnitLogScope>? _scopes;

    /// <summary>
    /// The format string used to format the timestamp in log messages.
    /// </summary>
    private readonly string _timestampFormat;

#if NET8_0_OR_GREATER

    /// <summary>
    /// The time provider used in log messages.
    /// </summary>
    private readonly TimeProvider _timeProvider;

#endif

    /// <summary>
    /// Gets or sets the filter to use.
    /// </summary>
    private Func<string?, LogLevel, bool> _filter;

    /// <summary>
    /// Initializes a new instance of the <see cref="XUnitLogger"/> class.
    /// </summary>
    /// <param name="name">The name for messages produced by the logger.</param>
    /// <param name="options">The <see cref="XUnitLoggerOptions"/> to use.</param>
    private XUnitLogger(string name, XUnitLoggerOptions? options)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));

        _filter = options?.Filter ?? (static (_, _) => true);
        _messageSinkMessageFactory = options?.MessageSinkMessageFactory ?? (static (message) => new DiagnosticMessage(message));
        _timestampFormat = options?.TimestampFormat ?? "u";
        IncludeScopes = options?.IncludeScopes ?? false;
#if NET8_0_OR_GREATER
        _timeProvider = options?.TimeProvider ?? TimeProvider.System;
        Clock = () => _timeProvider.GetLocalNow();
#else
        Clock = static () => DateTimeOffset.Now;
#endif
    }

    /// <summary>
    /// Gets or sets the category filter to apply to logs.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="value"/> is <see langword="null"/>.
    /// </exception>
    public Func<string?, LogLevel, bool> Filter
    {
        get => _filter;
        set => _filter = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Gets or sets a value indicating whether to include scopes.
    /// </summary>
    public bool IncludeScopes { get; set; }

    /// <summary>
    /// Gets the name of the logger.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets or sets a delegate representing the system clock.
    /// </summary>
    internal Func<DateTimeOffset> Clock { get; set; }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
         where TState : notnull
    {
        ArgumentNullException.ThrowIfNull(state);

        return XUnitLogScope.Push(state);
    }

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel)
    {
        if (logLevel == LogLevel.None)
        {
            return false;
        }

        return Filter(Name, logLevel);
    }

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);

        string? message = formatter(state, exception);

        if (!string.IsNullOrEmpty(message) || exception != null)
        {
            WriteMessage(logLevel, eventId.Id, message, exception);
        }
    }

    /// <summary>
    /// Writes a message to the <see cref="ITestOutputHelper"/> or <see cref="IMessageSink"/> associated with the instance.
    /// </summary>
    /// <param name="logLevel">The message to write will be written on this level.</param>
    /// <param name="eventId">The Id of the event.</param>
    /// <param name="message">The message to write.</param>
    /// <param name="exception">The exception related to this message.</param>
    public virtual void WriteMessage(LogLevel logLevel, int eventId, string? message, Exception? exception)
    {
        ITestOutputHelper? outputHelper = _outputHelperAccessor?.OutputHelper;
        IMessageSink? messageSink = _messageSinkAccessor?.MessageSink;

        if (outputHelper is null && messageSink is null)
        {
            return;
        }

        string logLevelString = GetLogLevelString(logLevel);
        string? exceptionString = exception?.ToString();

        int capacity = MessageOverhead + Name.Length + (message?.Length ?? 0) + (exceptionString?.Length ?? 0);

        StringBuilder logBuilder = RentBuilder(capacity);

        // Format the message so it renders like this:
        // [{timestamp}] {logLevelString}{message}
        logBuilder.Append('[');
        AppendTimestamp(logBuilder);
        logBuilder.Append("] ");
        logBuilder.Append(logLevelString);
        logBuilder.Append(LogLevelPadding);
        logBuilder.Append(Name);
        logBuilder.Append('[');
        logBuilder.Append(eventId);
        logBuilder.Append(']');
        logBuilder.AppendLine();

        if (IncludeScopes)
        {
            AppendScopeInformation(logBuilder);
        }

        bool hasMessage = !string.IsNullOrEmpty(message);

        if (hasMessage)
        {
            logBuilder.Append(MessagePadding);
            AppendMessage(logBuilder, message!);
        }

        if (exception != null)
        {
            if (hasMessage)
            {
                logBuilder.AppendLine();
            }

            logBuilder.Append(exceptionString);
        }

        string line = logBuilder.ToString();

        try
        {
            outputHelper?.WriteLine(line);

            if (messageSink != null)
            {
                var sinkMessage = _messageSinkMessageFactory(line);
                messageSink.OnMessage(sinkMessage);
            }
        }
        catch (InvalidOperationException)
        {
            // Ignore exception if the application tries to log after the test ends
            // but before the ITestOutputHelper is detached, e.g. "There is no currently active test."
        }

        ReturnBuilder(logBuilder);
    }

    /// <summary>
    /// Returns the string to use for the specified logging level.
    /// </summary>
    /// <param name="logLevel">The log level to get the representation for.</param>
    /// <returns>
    /// A <see cref="string"/> containing the text representation of <paramref name="logLevel"/>.
    /// </returns>
    private static string GetLogLevelString(LogLevel logLevel)
    {
        return logLevel switch
        {
            LogLevel.Critical => "crit",
            LogLevel.Debug => "dbug",
            LogLevel.Error => "fail",
            LogLevel.Information => "info",
            LogLevel.Trace => "trce",
            LogLevel.Warning => "warn",
            _ => throw new ArgumentOutOfRangeException(nameof(logLevel)),
        };
    }

    /// <summary>
    /// Gets a builder to use to generate a log message of approximately the specified length.
    /// </summary>
    /// <param name="capacity">The estimated length of the log message.</param>
    /// <returns>
    /// The <see cref="StringBuilder"/> to use to generate the log message.
    /// </returns>
    private static StringBuilder RentBuilder(int capacity)
    {
        StringBuilder? builder = _logBuilder;

        if (builder is null)
        {
            return new(Math.Max(capacity, InitialBuilderCapacity));
        }

        // The estimate does not include any scopes or the padding for multi-line messages,
        // so only grow the cached builder if there is headroom before its maximum capacity.
        if (capacity > builder.Capacity && capacity > MaximumBuilderCapacity / 2)
        {
            return new(capacity);
        }

        _logBuilder = null;
        return builder;
    }

    /// <summary>
    /// Caches the specified builder for reuse by the current thread if it has not grown too large.
    /// </summary>
    /// <param name="builder">The <see cref="StringBuilder"/> to cache.</param>
    private static void ReturnBuilder(StringBuilder builder)
    {
        if (builder.Capacity <= MaximumBuilderCapacity)
        {
            builder.Clear();
            _logBuilder = builder;
        }
    }

    /// <summary>
    /// Appends the message to the builder, indenting any new lines with the message padding.
    /// </summary>
    /// <param name="builder">The <see cref="StringBuilder"/> to write the message to.</param>
    /// <param name="message">The message to append.</param>
    private static void AppendMessage(StringBuilder builder, string message)
    {
        string newLine = Environment.NewLine;
        int start = 0;
        int index;

        while ((index = message.IndexOf(newLine, start, StringComparison.Ordinal)) >= 0)
        {
            builder.Append(message, start, index - start)
                   .Append(NewLineWithMessagePadding);

            start = index + newLine.Length;
        }

        builder.Append(message, start, message.Length - start);
    }

    /// <summary>
    /// Appends the scope information for the current operation.
    /// </summary>
    /// <param name="builder">The <see cref="StringBuilder"/> to write the scope to.</param>
    private static void AppendScopeInformation(StringBuilder builder)
    {
        var current = XUnitLogScope.Current;

        if (current is null)
        {
            return;
        }

        List<XUnitLogScope>? scopes = _scopes;
        _scopes = null;

        scopes ??= [];

        do
        {
            scopes.Add(current);
            current = current.Parent;
        }
        while (current != null);

        int depth = 0;

        for (int i = scopes.Count - 1; i >= 0; i--)
        {
            AppendScope(builder, scopes[i], depth++);
        }

        scopes.Clear();
        _scopes = scopes;
    }

    /// <summary>
    /// Appends one or more stringified properties from the log scope.
    /// </summary>
    /// <param name="builder">The <see cref="StringBuilder"/> to write the scope to.</param>
    /// <param name="scope">The <see cref="XUnitLogScope"/> to stringify.</param>
    /// <param name="depth">The depth of the scope.</param>
    private static void AppendScope(StringBuilder builder, XUnitLogScope scope, int depth)
    {
        if (scope.State is IReadOnlyList<KeyValuePair<string, object>> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var pair = list[i];
                AppendPair(builder, depth, pair);
            }
        }
        else if (scope.State is IEnumerable<KeyValuePair<string, object>> pairs)
        {
            foreach (var pair in pairs)
            {
                AppendPair(builder, depth, pair);
            }
        }
        else if (scope.State is IEnumerable<string> entries)
        {
            foreach (var entry in entries)
            {
                AppendScopePadding(builder, depth).Append(entry).AppendLine();
            }
        }
        else
        {
            AppendScopePadding(builder, depth).Append(scope).AppendLine();
        }

        static StringBuilder AppendScopePadding(StringBuilder builder, int depth)
            => builder.Append(MessagePadding).Append(' ', depth * 2).Append("=> ");

        static void AppendPair(StringBuilder builder, int depth, KeyValuePair<string, object> pair)
        {
            AppendScopePadding(builder, depth);

#if NET8_0_OR_GREATER
            builder.Append(CultureInfo.CurrentCulture, $"{pair.Key}: {pair.Value}");
#else
            builder.AppendFormat(CultureInfo.CurrentCulture, "{0}: {1}", pair.Key, pair.Value);
#endif

            builder.AppendLine();
        }
    }

    /// <summary>
    /// Appends the current timestamp to the builder.
    /// </summary>
    /// <param name="builder">The <see cref="StringBuilder"/> to write the timestamp to.</param>
    private void AppendTimestamp(StringBuilder builder)
    {
        DateTimeOffset timestamp = Clock();

#if NET8_0_OR_GREATER
        Span<char> buffer = stackalloc char[64];

        if (timestamp.TryFormat(buffer, out int written, _timestampFormat, CultureInfo.CurrentCulture))
        {
            builder.Append(buffer[..written]);
            return;
        }
#endif

        builder.Append(timestamp.ToString(_timestampFormat, CultureInfo.CurrentCulture));
    }
}
