using System;

namespace CRC3D3.NotEnoughTranslator.Plugin.Translation;

/// <summary>
/// 记录人名来源、字段及可选的角色标识。
/// Holds a name source, its field, and an optional character identifier.
/// </summary>
internal readonly struct NameTextContext : IEquatable<NameTextContext>
{
    public const string Random = "random";
    public const string Cast = "cast";
    public const string Npc = "npc";
    public const string Script = "script";
    public const string LastName = "lastName";
    public const string FirstName = "firstName";
    public const string PlayerName = "playerName";
    public const string Nickname = "nickname";
    public const string SnsName = "snsName";
    public const string Speaker = "speaker";

    public string Source { get; }
    public string Kind { get; }
    public string Id { get; }
    public bool IsEmpty => Kind == null;

    /// <summary>
    /// 保存人名语境，词条可以省略角色标识。
    /// Store a name context whose entry may omit the character identifier.
    /// </summary>
    public NameTextContext(string source, string kind, string id = null)
    {
        Source = source;
        Kind = kind;
        Id = string.IsNullOrWhiteSpace(id) ? null : id;
    }

    /// <summary>
    /// 按来源、字段和词条指定的角色标识匹配。
    /// Match by source, field, and the entry's character identifier when present.
    /// </summary>
    public bool Matches(NameTextContext actual) =>
        Source == actual.Source && Kind == actual.Kind && (Id == null || Id == actual.Id);

    /// <summary>
    /// 比较覆盖和导出去重所用的完整人名语境。
    /// Compare complete name contexts for overrides and dump deduplication.
    /// </summary>
    public bool Equals(NameTextContext other) => Source == other.Source && Kind == other.Kind && Id == other.Id;

    /// <summary>
    /// 判断另一个对象是否具有相同的人名语境。
    /// Check whether another object represents the same name context.
    /// </summary>
    public override bool Equals(object obj) => obj is NameTextContext other && Equals(other);

    /// <summary>
    /// 计算与人名语境相等规则一致的散列值。
    /// Compute a hash code consistent with name context equality.
    /// </summary>
    public override int GetHashCode() => (Source, Kind, Id).GetHashCode();
}
