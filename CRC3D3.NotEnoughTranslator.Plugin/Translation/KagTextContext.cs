using System;

namespace CRC3D3.NotEnoughTranslator.Plugin.Translation;

/// <summary>
/// 表示 KAG 文本的实际语境，或词条要求匹配的可选条件。
/// Represents the context of KAG text or the optional conditions required by an entry.
/// </summary>
internal readonly struct KagTextContext : IEquatable<KagTextContext>
{
    private const string ScriptExtension = ".ks";
    [ThreadStatic] private static (string Filename, int HashCode) _lastFilenameHash;

    private readonly int _filenameLength;
    private readonly string _speaker;
    private readonly (string Label, string Speaker, string Voice, string Target, int? Line) _fields;

    public string Filename { get; }
    public string Label => _fields.Label;
    public string Speaker => _speaker;
    public string Voice => _fields.Voice;
    public string Target => _fields.Target;
    public int? Line => _fields.Line;
    public bool IsEmpty => Filename == null && Label == null && Speaker == null && Voice == null &&
                           Target == null && !Line.HasValue;

    public (int Count, bool Filename, bool Label, bool Voice, bool Target, bool Speaker, bool Line) Priority
    {
        get
        {
            var hasFilename = Filename != null;
            var hasLabel = Label != null;
            var hasVoice = Voice != null;
            var hasTarget = Target != null;
            var hasSpeaker = Speaker != null;
            var hasLine = Line.HasValue;
            var count = (hasFilename ? 1 : 0) + (hasLabel ? 1 : 0) + (hasVoice ? 1 : 0) +
                        (hasTarget ? 1 : 0) + (hasSpeaker ? 1 : 0) + (hasLine ? 1 : 0);
            return (count, hasFilename, hasLabel, hasVoice, hasTarget, hasSpeaker, hasLine);
        }
    }

    /// <summary>
    /// 保留原始文件名和说话人，并保存文件名比较长度和说话人标记查询键。
    /// Preserve the raw filename and speaker and store the filename comparison length and normalized speaker key.
    /// </summary>
    public KagTextContext(string filename, string label, string speaker, string voice, string target, int? line)
    {
        Filename = filename;
        _filenameLength = filename?.Length ?? 0;
        if (filename?.EndsWith(ScriptExtension, StringComparison.OrdinalIgnoreCase) == true)
            _filenameLength -= ScriptExtension.Length;
        _speaker = speaker;
        _fields = (label, KagNamePlaceholder.Normalize(speaker, out _), voice, target, line);
    }

    /// <summary>
    /// 匹配词条指定的字段，忽略文件名和说话人占位符的大小写。
    /// Match the specified fields, ignoring case in filenames and speaker placeholders.
    /// </summary>
    public bool Matches(KagTextContext actual)
    {
        return (Filename == null || FilenameEquals(actual)) &&
               (Label == null || Label == actual.Label) &&
               (_fields.Speaker == null || _fields.Speaker == actual._fields.Speaker) &&
               (Voice == null || Voice == actual.Voice) &&
               (Target == null || Target == actual.Target) &&
               (!Line.HasValue || Line == actual.Line);
    }

    /// <summary>
    /// 按匹配字段的比较规则判断完整语境是否相等，供词条覆盖和导出去重使用。
    /// Use the matching field comparisons to compare complete contexts for entry replacement and dump deduplication.
    /// </summary>
    public bool Equals(KagTextContext other) =>
        FilenameEquals(other) && _fields.Equals(other._fields);

    /// <summary>
    /// 忽略大小写，直接比较两条原始文件名中去掉 .ks 后缀的部分。
    /// Compare the original filenames case-insensitively up to the .ks suffix.
    /// </summary>
    private bool FilenameEquals(KagTextContext other) =>
        _filenameLength == other._filenameLength &&
        string.Compare(Filename, 0, other.Filename, 0, _filenameLength, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>
    /// 比较另一个对象是否表示相同的 KAG 语境。
    /// Check whether another object represents the same KAG context.
    /// </summary>
    public override bool Equals(object obj) => obj is KagTextContext other && Equals(other);

    /// <summary>
    /// 计算与逐字段相等规则一致的散列值。
    /// Compute a hash code consistent with field-by-field equality.
    /// </summary>
    public override int GetHashCode() => (GetFilenameHashCode(), _fields).GetHashCode();

    /// <summary>
    /// 连续处理同一原始文件名时复用本线程上一次计算的散列值。
    /// Reuse the last filename hash on this thread when successive calls use the same raw filename.
    /// </summary>
    private int GetFilenameHashCode()
    {
        var filename = Filename;
        if (filename == null) return 0;
        if (filename == _lastFilenameHash.Filename) return _lastFilenameHash.HashCode;

        var hashCode = StringComparer.OrdinalIgnoreCase.GetHashCode(filename.Substring(0, _filenameLength));
        _lastFilenameHash = (filename, hashCode);
        return hashCode;
    }
}
