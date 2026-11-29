using System;
using System.Text;

namespace CRC3D3.NotEnoughTranslator.Plugin.Translation;

/// <summary>
/// 识别游戏支持的 KAG 角色名占位符，统一查询键中的标记大小写。
/// Recognize KAG character-name placeholders and normalize their case in lookup keys.
/// </summary>
internal static class KagNamePlaceholder
{
    /// <summary>
    /// 将有效占位符中的字母转为大写，保留其余字符和槽位数字。
    /// Uppercase letters in valid placeholders while preserving other characters and slot digits.
    /// </summary>
    internal static string Normalize(string text, out bool hasPlaceholder)
    {
        hasPlaceholder = false;
        if (text == null) return null;

        StringBuilder normalized = null;
        for (var start = text.IndexOf('['); start >= 0; start = text.IndexOf('[', start + 1))
        {
            if (!TryRead(text, start, out var end, out var prefixEnd)) continue;
            hasPlaceholder = true;
            for (var index = start + 1; index < prefixEnd; index++)
            {
                var upper = ToUpperAscii(text[index]);
                if (upper == text[index]) continue;
                if (start == 0 && end == text.Length - 1) return text.ToUpperInvariant();
                normalized ??= new StringBuilder(text);
                normalized[index] = upper;
            }
            start = end;
        }

        return normalized?.ToString() ?? text;
    }

    /// <summary>
    /// 判断原文去掉首尾空白后是否恰好是一个角色名占位符。
    /// Check whether the source consists of one character-name placeholder surrounded by optional whitespace.
    /// </summary>
    internal static bool IsStandalone(string text)
    {
        if (text == null) return false;
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        if (start == text.Length || text[start] != '[' || !TryRead(text, start, out var end, out _)) return false;

        for (var index = end + 1; index < text.Length; index++)
            if (!char.IsWhiteSpace(text[index])) return false;
        return true;
    }

    /// <summary>
    /// 读取 SF 或带有可选非负 Int32 槽位号的 HF、HL、HLF 和 HN 标记。
    /// Read SF or an HF, HL, HLF, or HN tag with an optional nonnegative Int32 slot.
    /// </summary>
    private static bool TryRead(string text, int start, out int end, out int prefixEnd)
    {
        end = 0;
        prefixEnd = start + 3;
        if (text.Length - start < 4) return false;

        var first = ToUpperAscii(text[start + 1]);
        var second = ToUpperAscii(text[start + 2]);
        if (first == 'S')
        {
            end = prefixEnd;
            return second == 'F' && text[end] == ']';
        }
        if (first != 'H' || second is not ('F' or 'L' or 'N')) return false;
        if (second == 'L' && ToUpperAscii(text[prefixEnd]) == 'F') prefixEnd++;

        var slot = 0;
        for (var index = prefixEnd; index < text.Length; index++)
        {
            if (text[index] == ']')
            {
                end = index;
                return true;
            }
            var digit = text[index] - '0';
            if ((uint)digit > 9 || slot > (int.MaxValue - digit) / 10) return false;
            slot = slot * 10 + digit;
        }

        return false;
    }

    /// <summary>
    /// 将标记中的 ASCII 字母转为大写。
    /// Uppercase ASCII letters used in tags.
    /// </summary>
    private static char ToUpperAscii(char value) => value is >= 'a' and <= 'z' ? (char)(value - ('a' - 'A')) : value;
}
