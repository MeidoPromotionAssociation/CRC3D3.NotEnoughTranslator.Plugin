using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace CRC3D3.NotEnoughTranslator.Plugin.Utils;

/// <summary>
///     BepInEx 日志系统的包装，提供分级日志，并按配置过滤。
///     同时负责把过长消息切成多段，避免刷爆控制台。
/// </summary>
public static class LogManager
{
    /// <summary>单条控制台消息的最大长度</summary>
    private const int MaxConsoleMessageLength = 512;
    // 为分段编号 [当前段/总段数] 预留两个 int 和分隔符的位置。
    // Reserve space for two int values and separators in the segment prefix.
    private const int MaxSegmentLength = MaxConsoleMessageLength - 24;

    private static ManualLogSource _logSource;

    /// <summary>上一条 Debug 消息，用于抑制重复刷屏</summary>
    private static string _lastDebugMessage = "";

    private static LogLevel RootLogLevel =>
        NotEnoughTranslator.LogLevelConfig?.Value ?? LogLevel.Info;

    /// <summary>
    /// 判断当前日志设置是否允许指定等级。
    /// Check whether the current logging settings allow the specified level.
    /// </summary>
    internal static bool IsEnabled(LogLevel level) =>
        _logSource != null && level != LogLevel.None && RootLogLevel >= level;

    /// <summary>
    /// 初始化插件使用的 BepInEx 日志源。
    /// Initialize the BepInEx log source used by the plugin.
    /// </summary>
    /// <param name="logSource">接收插件日志的日志源 / The log source receiving plugin messages.</param>
    public static void Init(ManualLogSource logSource)
    {
        _logSource = logSource;
    }

    /// <summary>
    /// 按配置输出调试日志，并抑制与上次相同的调试消息。
    /// Write debug logs according to configuration, suppressing messages identical to the previous debug message.
    /// </summary>
    /// <param name="message">需要安全转换为文字的日志对象 / The log object to convert safely to text.</param>
    public static void Debug(object message) => Log(LogLevel.Debug, message);

    /// <summary>
    /// 当前日志等级允许时，安全输出信息日志。
    /// Safely write an informational log when the configured log level allows it.
    /// </summary>
    /// <param name="message">需要输出的日志对象 / The log object to write.</param>
    public static void Info(object message) => Log(LogLevel.Info, message);

    /// <summary>
    /// 当前日志等级允许时，安全输出警告日志。
    /// Safely write a warning log when the configured log level allows it.
    /// </summary>
    /// <param name="message">需要输出的警告对象 / The warning object to write.</param>
    public static void Warning(object message) => Log(LogLevel.Warning, message);

    /// <summary>
    /// 当前日志等级允许时，安全输出错误日志。
    /// Safely write an error log when the configured log level allows it.
    /// </summary>
    /// <param name="message">需要输出的错误对象 / The error object to write.</param>
    public static void Error(object message) => Log(LogLevel.Error, message);

    /// <summary>
    /// 按指定等级记录插值消息，关闭该等级时跳过插值表达式求值。
    /// Write an interpolated message at the specified level, skipping interpolation expressions when disabled.
    /// </summary>
    internal static void Log(LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] ref LogMessage message)
    {
        if (message.Text is { } text) SafeLog(level, text);
    }

    /// <summary>
    /// 按指定等级记录已有对象，先检查等级再转换为字符串。
    /// Write an existing object at the specified level, checking the level before converting it to text.
    /// </summary>
    internal static void Log(LogLevel level, object message)
    {
        if (IsEnabled(level)) SafeLog(level, SafeToString(message));
    }

    /// <summary>
    /// 安全地将对象转换为字符串，转换失败时返回诊断文字而不抛出异常。
    /// Convert an object to a string safely, returning diagnostic text instead of throwing on conversion failure.
    /// </summary>
    /// <param name="message">待转换的日志对象 / The log object to convert.</param>
    /// <returns>对象文字或表示空值、转换失败的诊断文字 / The object text or diagnostic text for null values or conversion failures.</returns>
    private static string SafeToString(object message)
    {
        try
        {
            return message?.ToString() ?? "<error>";
        }
        catch (Exception e)
        {
            return "<log message threw: " + e.Message + ">";
        }
    }

    /// <summary>
    /// 分段输出超长日志，并吞掉日志系统自身的异常以保护插件运行。
    /// Split long log messages and suppress logging-system exceptions to protect plugin execution.
    /// </summary>
    /// <param name="level">日志消息等级 / The log message level.</param>
    /// <param name="message">已转换为字符串的完整消息 / The complete message already converted to a string.</param>
    private static void SafeLog(LogLevel level, string message)
    {
        if (level == LogLevel.Debug && message == Interlocked.Exchange(ref _lastDebugMessage, message)) return;
        try
        {
            var logSource = _logSource;
            if (logSource == null) return;

            if (message.Length <= MaxConsoleMessageLength)
            {
                logSource.Log(level, message);
                return;
            }

            var parts = SplitForConsole(message);
            for (var i = 0; i < parts.Count; i++)
                logSource.Log(level, $"[{i + 1}/{parts.Count}] {parts[i]}");
        }
        catch
        {
            // 日志本身出错不应影响插件运行
        }
    }

    /// <summary>
    /// 将消息切成不超过控制台长度上限的片段，切分时避免截断 UTF-16 代理对。
    /// Split a message into console-sized segments without breaking UTF-16 surrogate pairs at split boundaries.
    /// </summary>
    /// <param name="message">待切分的完整日志消息 / The complete log message to split.</param>
    /// <returns>为分段编号预留空间的消息片段 / Message segments with room for their prefixes.</returns>
    private static List<string> SplitForConsole(string message)
    {
        var parts = new List<string>();
        var i = 0;
        while (i < message.Length)
        {
            var end = i + Math.Min(message.Length - i, MaxSegmentLength);

            // 不要在代理对中间切开
            if (end < message.Length &&
                char.IsHighSurrogate(message[end - 1]) &&
                char.IsLowSurrogate(message[end]))
                end--;

            parts.Add(message.Substring(i, end - i));
            i = end;
        }

        return parts;
    }

    /// <summary>
    /// 根据日志等级决定编译器是否求值并拼接插值消息。
    /// Tell the compiler whether to evaluate and append an interpolated message at the given level.
    /// </summary>
    [InterpolatedStringHandler]
    internal readonly struct LogMessage
    {
        private readonly StringBuilder _builder;

        internal string Text => _builder?.ToString();

        /// <summary>
        /// 仅在启用该等级时为消息分配缓冲区。
        /// Allocate the message buffer only when the requested level is enabled.
        /// </summary>
        public LogMessage(int literalLength, int formattedCount, LogLevel level, out bool shouldAppend)
        {
            shouldAppend = IsEnabled(level);
            _builder = shouldAppend ? new StringBuilder(literalLength + formattedCount * 8) : null;
        }

        /// <summary>
        /// 添加插值字符串中的字面文本。
        /// Append literal text from the interpolated string.
        /// </summary>
        public void AppendLiteral(string text) => _builder.Append(text);

        /// <summary>
        /// 按当前区域设置和可选格式添加插值，并按指定宽度对齐。
        /// Append a value with the current culture, optional format, and requested alignment.
        /// </summary>
        public void AppendFormatted<T>(T value, int alignment = 0, string format = null)
        {
            var text = value is IFormattable formattable
                ? formattable.ToString(format, CultureInfo.CurrentCulture)
                : value?.ToString();
            var padding = Math.Abs(alignment) - (text?.Length ?? 0);
            if (padding > 0 && alignment > 0) _builder.Append(' ', padding);
            _builder.Append(text);
            if (padding > 0 && alignment < 0) _builder.Append(' ', padding);
        }
    }
}
