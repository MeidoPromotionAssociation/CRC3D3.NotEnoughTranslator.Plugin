using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx.Logging;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;

namespace CRC3D3.NotEnoughTranslator.Plugin.Translation;

/// <summary>
/// 封装编译后的正则模式与译文模板，支持捕获内容二次精确翻译，并在执行超时或参数错误时停用规则。
/// Encapsulates a compiled regex and translation template, supports secondary exact translation of captured content, and disables the rule on timeouts or argument errors.
/// </summary>
public sealed class RegexTranslationRule
{
    private static readonly Regex ReplacementTokens = new(
        @"\$(?:\$|&|`|'|\+|_|[0-9]+|\{[^}]+\})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly Regex _regex;
    private readonly ReplacementPart[] _replacementParts;
    private readonly string _source;
    private int _disabled;

    public string Pattern => _regex.ToString();
    public string Replacement { get; }

    /// <summary>
    /// 编译带超时限制的正则，预解析替换模板并保存诊断来源。
    /// Compile a timeout-bounded regex, parse the replacement template, and store the diagnostic source.
    /// </summary>
    /// <param name="pattern">用于匹配原文的 .NET 正则模式 / The .NET regex pattern used to match source text.</param>
    /// <param name="replacement">使用 .NET 替换标记的译文模板 / The translation template using .NET replacement tokens.</param>
    /// <param name="timeout">单次正则匹配的超时时间 / The timeout for a regex match operation.</param>
    /// <param name="source">用于错误定位的规则来源 / The rule source used in diagnostics.</param>
    public RegexTranslationRule(string pattern, string replacement, TimeSpan timeout, string source)
    {
        _regex = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, timeout);
        Replacement = replacement ?? throw new ArgumentNullException(nameof(replacement));
        _source = source;

        try
        {
            _replacementParts = ParseReplacement(_regex, Replacement);
        }
        catch (RegexMatchTimeoutException exception)
        {
            _replacementParts = Array.Empty<ReplacementPart>();
            Disable(exception.Message);
        }
    }

    /// <summary>
    /// 应用正则替换，并对捕获引用的内容再做一次精确词条查询。
    /// Apply regex replacement and perform an additional exact lookup for captured references.
    /// </summary>
    /// <param name="input">待匹配和替换的原文 / The source text to match and replace.</param>
    /// <param name="translations">用于捕获内容二次翻译的精确词典 / The exact dictionary used for secondary translation of captured content.</param>
    /// <param name="translation">匹配成功时生成的替换结果 / The replacement result produced on a successful match.</param>
    /// <returns>匹配成功时为 true；未命中、已停用或执行失败时为 false / True on a match; false on a miss, a disabled rule, or an execution failure.</returns>
    public bool TryReplace(string input, IReadOnlyDictionary<string, string> translations,
        out string translation)
    {
        translation = null;
        if (Volatile.Read(ref _disabled) != 0) return false;

        try
        {
            var match = _regex.Match(input);
            if (!match.Success) return false;

            var result = new StringBuilder();
            var position = 0;
            do
            {
                result.Append(input, position, match.Index - position);
                AppendReplacement(result, match, translations);
                position = match.Index + match.Length;
                match = match.NextMatch();
            } while (match.Success);

            result.Append(input, position, input.Length - position);
            translation = result.ToString();
            LogManager.Log(LogLevel.Debug, $"[Text/Regex] Matched rule: {_source} ({Pattern})");
            return true;
        }
        catch (RegexMatchTimeoutException exception)
        {
            Disable(exception.Message);
        }
        catch (ArgumentException exception)
        {
            Disable(exception.Message);
        }

        return false;
    }

    /// <summary>
    /// 将译文模板拆为字面文本与替换标记，并记录可直接读取的编号组。
    /// Split the replacement template into literals and tokens, recording numbered groups that can be read directly.
    /// </summary>
    private static ReplacementPart[] ParseReplacement(Regex regex, string replacement)
    {
        var parts = new List<ReplacementPart>();
        var position = 0;
        for (var tokenMatch = ReplacementTokens.Match(replacement); tokenMatch.Success;
             tokenMatch = tokenMatch.NextMatch())
        {
            if (tokenMatch.Index > position)
                parts.Add(new ReplacementPart(replacement.Substring(position, tokenMatch.Index - position)));

            var token = tokenMatch.Value;
            var groupNumber = -1;
            if (token[1] is >= '0' and <= '9')
            {
                var groupName = token.Substring(1);
                // 只有编号和名称指向同一组时，才跳过 Match.Result 直接读取该组。
                // Skip Match.Result only when the number and name resolve to the same group.
                if (int.TryParse(groupName, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    regex.GroupNumberFromName(groupName) == number)
                    groupNumber = number;
            }

            parts.Add(new ReplacementPart(token, isToken: true, groupNumber: groupNumber));
            position = tokenMatch.Index + tokenMatch.Length;
        }

        if (position < replacement.Length) parts.Add(new ReplacementPart(replacement.Substring(position)));
        return parts.ToArray();
    }

    /// <summary>
    /// 展开当前匹配的译文模板，对符合条件的捕获内容查询精确词条。
    /// Expand the replacement for the current match and look up eligible captures in the exact dictionary.
    /// </summary>
    private void AppendReplacement(StringBuilder result, Match match, IReadOnlyDictionary<string, string> translations)
    {
        foreach (var part in _replacementParts)
        {
            if (!part.IsToken)
            {
                result.Append(part.Text);
                continue;
            }

            string value;
            bool translateCapture;
            if (part.GroupNumber >= 0)
            {
                var group = match.Groups[part.GroupNumber];
                value = group.Value;
                translateCapture = group.Success;
            }
            else
            {
                value = match.Result(part.Text);
                translateCapture = IsCaptureReference(match, part.Text);
            }

            if (translateCapture && translations.TryGetValue(value, out var capturedTranslation))
                value = capturedTranslation;
            result.Append(value);
        }
    }

    /// <summary>
    /// 判断替换标记是否引用捕获内容，以决定是否执行二次翻译。
    /// Determine whether a replacement token refers to captured content eligible for secondary translation.
    /// </summary>
    /// <param name="match">当前正则匹配及其捕获组 / The current regex match and its capture groups.</param>
    /// <param name="token">已识别的 .NET 替换标记 / The recognized .NET replacement token.</param>
    /// <returns>标记引用可用于二次翻译的捕获内容时为 true / True if the token references captured content eligible for secondary translation.</returns>
    private static bool IsCaptureReference(Match match, string token)
    {
        switch (token[1])
        {
            case '&':
            case '+':
                return true;
            case '$':
            case '`':
            case '\'':
            case '_':
                return false;
            case '{':
                return match.Groups[token.Substring(2, token.Length - 3)].Success;
            default:
                return match.Groups[token.Substring(1)].Success;
        }
    }

    /// <summary>
    /// 停用当前规则并仅记录一次告警，资源重载后由新规则恢复处理。
    /// Disable this rule and log once; resource reloading creates a new active rule.
    /// </summary>
    /// <param name="reason">正则停用的诊断原因 / The diagnostic reason for disabling the regex.</param>
    private void Disable(string reason)
    {
        if (Interlocked.Exchange(ref _disabled, 1) != 0) return;
        LogManager.Warning($"[Text] Regex disabled until reload/正则规则已停用，重载后恢复: {_source}: {reason}");
    }

    /// <summary>
    /// 译文模板中的字面文本或替换标记，记录可直接读取的组号。
    /// A literal or token in the replacement template, with a group number for direct lookup when available.
    /// </summary>
    private readonly struct ReplacementPart
    {
        public readonly string Text;
        public readonly bool IsToken;
        public readonly int GroupNumber;

        /// <summary>
        /// 保存字面文本或替换标记，直接读取分组时一并保存组号。
        /// Store a literal or token and its group number when it can be read directly.
        /// </summary>
        public ReplacementPart(string text, bool isToken = false, int groupNumber = -1)
        {
            Text = text;
            IsToken = isToken;
            GroupNumber = groupNumber;
        }
    }
}
