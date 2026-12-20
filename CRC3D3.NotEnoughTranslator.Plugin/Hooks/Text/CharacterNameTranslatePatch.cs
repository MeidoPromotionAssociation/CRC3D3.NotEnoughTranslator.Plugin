using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using AdvSystem;
using BepInEx.Logging;
using CRC.Database.Cast;
using CRC.Status;
using CRC3D3.NotEnoughTranslator.Plugin.Manger;
using CRC3D3.NotEnoughTranslator.Plugin.Translation;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;
using HarmonyLib;
using AdvUtility = AdvSystem.Utility;
using LegacyStatus = StatusMaid.Status;

namespace CRC3D3.NotEnoughTranslator.Plugin.Hooks.Text;

/// <summary>
/// 在已知显示调用处翻译固定角色、场景 NPC 和剧情说话人名，保留用于游戏逻辑的原名。
/// Translate cast, scene NPC and scenario speaker names at known display calls while preserving gameplay names.
/// </summary>
internal static class CharacterNameTranslatePatch
{
    internal const string HarmonyId =
        "github.meidopromotionassociation.crc3d3.notenoughtranslator.plugin.hooks.text.characternametranslatepatch";

    private const string CallName = "callName";
    private static Harmony _harmony;
    private static int _failureWarningLogged;
    [ThreadStatic] private static bool _expandingScriptNames;

    private static class BaseStatusMethods
    {
        internal static readonly Func<BaseStatus, string, string> GetFullName =
            (Func<BaseStatus, string, string>)Delegate.CreateDelegate(typeof(Func<BaseStatus, string, string>),
                AccessTools.DeclaredMethod(typeof(BaseStatus), nameof(LegacyStatus.GetFullName), new[] { typeof(string) }));
    }

    /// <summary>
    /// 在主线程按设置安装或移除人名显示补丁。
    /// Install or remove name display hooks on the main thread according to the setting.
    /// </summary>
    internal static void Reload()
    {
        if (!NotEnoughTranslator.EnableCharacterNameTranslation.Value)
        {
            Uninstall();
            return;
        }
        if (_harmony != null) return;

        _harmony = new Harmony(HarmonyId);
        TryPatch(AccessTools.DeclaredConstructor(typeof(MessageData),
            new[] { typeof(string), typeof(string), typeof(VoiceData), typeof(TalkerType) }), nameof(SpeakerTranspiler));
        TryPatch(AccessTools.DeclaredMethod(typeof(AdvUtility), nameof(AdvUtility.ReplaceCharaName),
            new[] { typeof(string), typeof(Maid) }), nameof(DisplayNameTranspiler));
        TryPatch(AccessTools.DeclaredMethod(typeof(AdvUtility), nameof(AdvUtility.ReplaceCharaName),
            new[] { typeof(string) }), prefix: nameof(ScriptExpansionPrefix), finalizer: nameof(ScriptExpansionFinalizer));

        // 只替换已核实的显示调用，包括各界面的同名重载。
        // Replace only verified display calls, including overloads in those screens.
        foreach (var (typeName, methodName) in new[]
                 {
                     ("CRC.UI.MainMenuManager", "ShowHeroineParameter"),
                     ("CRC.UI.NightMaidManager", "SelectItem"),
                     ("CRC.UI.ECardManager", "SetECardInfoOnly"),
                     ("CRC.UI.ECardListItem", "Initialization"),
                     ("CRC.UI.StatusUI_CharacterSelectItem", "Initialization"),
                     ("CRC.UI.StatusUIParam", "Initialization"),
                     ("CRC.UI.ResultUIManager", "MainCharacterUISetting"),
                     ("CRC.UI.EditUIStatus", "Initialization"),
                     ("CRC.UI.TryItOnWindowManager", "GetDisplayName"),
                     ("CRC.UI.AccountItem", "Initialization"),
                     ("CRC.UI.ARMessageWindowManager", "OpenMessageWindow"),
                     ("CRC.MessageAppManager", "SendMessage"),
                     ("CRC.UI.SNS.SNSPostItem", "Initialization"),
                     ("CRC.UI.SNS.SNSExpandWindow", "CreateSNSComment"),
                     ("CRC.UI.MainCharacterSelectItem", "Initialization"),
                     ("CRC.UI.SelectTheMainCharacterManager", "ApplyMainCharacterInformation"),
                     ("CRC.UI.ToDoListUIManager", "OpenConfirm"),
                     ("CRCRomanceSystem.RomanceMenuControl", "OnEnable"),
                     ("MiniGameMode.BowlingDependenciesContainer", "GetPlayerName")
                 })
        {
            var type = typeof(GameMain).Assembly.GetType(typeName);
            if (type == null) continue;
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (method.Name == methodName) TryPatch(method, nameof(DisplayNameTranspiler));
        }

        var resultItem = typeof(GameMain).Assembly.GetType("CRC.UI.ResultCharacterItem");
        if (resultItem != null)
            TryPatch(AccessTools.DeclaredMethod(resultItem, "Initialization", new[]
            {
                typeof(CRC.UI.ResultUIManager), typeof(BaseStatus), typeof(UnityEngine.UI.ToggleGroup)
            }), nameof(DisplayNameTranspiler));
    }

    /// <summary>
    /// 移除本功能拥有的 Harmony 补丁。
    /// Remove the Harmony patches owned by this feature.
    /// </summary>
    internal static void Uninstall()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
    }

    /// <summary>
    /// 安装一个显示补丁，允许各游戏版本提供不同的显示入口。
    /// Install a display patch, allowing display entries to vary across game versions.
    /// </summary>
    private static void TryPatch(MethodBase method, string transpiler = null, string prefix = null, string finalizer = null)
    {
        if (method == null)
        {
            LogManager.Log(LogLevel.Debug, $"[Text/Name] Display target unavailable: {transpiler ?? prefix}");
            return;
        }

        try
        {
            var patch = typeof(CharacterNameTranslatePatch);
            _harmony.Patch(method,
                prefix: prefix == null ? null : new HarmonyMethod(patch, prefix),
                transpiler: transpiler == null ? null : new HarmonyMethod(patch, transpiler),
                finalizer: finalizer == null ? null : new HarmonyMethod(patch, finalizer));
        }
        catch (Exception exception)
        {
            LogManager.Warning($"[Text/Name] Display hook unavailable/名字显示补丁不可用 {method.DeclaringType?.FullName}.{method.Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// 只在对白或选项调用单参数占位符展开时开启显示语境。
    /// Enable display context only for single-argument placeholder expansion in dialogue and choices.
    /// </summary>
    private static void ScriptExpansionPrefix(out bool? __state)
    {
        __state = _expandingScriptNames;
        _expandingScriptNames = TextTranslatePatch.IsScriptDisplay;
    }

    /// <summary>
    /// 占位符展开结束或抛出异常时恢复外层显示语境。
    /// Restore the enclosing display context when placeholder expansion returns or throws.
    /// </summary>
    private static void ScriptExpansionFinalizer(bool? __state)
    {
        if (__state is bool previous) _expandingScriptNames = previous;
    }

    /// <summary>
    /// 标记写入说话人字段的本地化调用，正文仍走原本的查询。
    /// Mark the localization call that fills the speaker field and keep the dialogue lookup on its existing path.
    /// </summary>
    private static IEnumerable<CodeInstruction> SpeakerTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var localize = AccessTools.DeclaredMethod(typeof(AdvUtility), nameof(AdvUtility.GetLocalizationStringFromScriptText),
            new[] { typeof(string) });
        var speakerField = AccessTools.DeclaredField(typeof(MessageData), nameof(MessageData.charaName));
        var localizeSpeaker = AccessTools.DeclaredMethod(typeof(TextTranslatePatch), nameof(TextTranslatePatch.LocalizeSpeaker));
        for (var i = 0; i < code.Count - 1; i++)
        {
            if (!code[i].Calls(localize) || code[i + 1].opcode != OpCodes.Stfld ||
                !Equals(code[i + 1].operand, speakerField)) continue;
            code[i].operand = localizeSpeaker;
            LogManager.Log(LogLevel.Debug, "[Text/Name] Patched scenario speaker localization");
            return code;
        }

        LogManager.Warning("[Text/Name] Speaker localization call unavailable/没有找到说话人名本地化调用");
        return code;
    }

    /// <summary>
    /// 将显示代码的人名读取改为查词后的值，原始状态属性及 NPC 查找代码仍由游戏直接读取。
    /// Supply translated name reads to display code while gameplay and NPC lookup continue reading the original state.
    /// </summary>
    private static IEnumerable<CodeInstruction> DisplayNameTranspiler(IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        var patch = typeof(CharacterNameTranslatePatch);
        var readName = AccessTools.DeclaredMethod(patch, nameof(ReadName));
        var readLegacyName = AccessTools.DeclaredMethod(patch, nameof(ReadLegacyName));
        var readFullName = AccessTools.DeclaredMethod(patch, nameof(ReadFullName));
        var readLegacyFullName = AccessTools.DeclaredMethod(patch, nameof(ReadLegacyFullName));
        var readSnsName = AccessTools.DeclaredMethod(patch, nameof(ReadSnsName));
        var scopeFlag = original.DeclaringType == typeof(AdvUtility) ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0;
        var reads = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldfld && instruction.operand is FieldInfo field &&
                field.DeclaringType == typeof(CastActor) && field.Name == nameof(CastActor.snsIdName))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = readSnsName;
                reads++;
            }
            else if (instruction.operand is MethodInfo method &&
                     (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                     (method.DeclaringType == typeof(BaseStatus) || method.DeclaringType == typeof(LegacyStatus)))
            {
                var legacy = method.DeclaringType == typeof(LegacyStatus);
                var kind = method.Name switch
                {
                    "get_lastName" => NameTextContext.LastName,
                    "get_firstName" => NameTextContext.FirstName,
                    "get_nickName" => NameTextContext.Nickname,
                    "get_callName" => CallName,
                    _ => null
                };
                if (kind != null)
                {
                    instruction.opcode = OpCodes.Ldstr;
                    instruction.operand = kind;
                    yield return instruction;
                    if (!legacy) yield return new CodeInstruction(scopeFlag);
                    yield return new CodeInstruction(OpCodes.Call, legacy ? readLegacyName : readName);
                    reads++;
                    continue;
                }

                if (method.Name == nameof(LegacyStatus.GetFullName) && method.GetParameters().Length == (legacy ? 2 : 1))
                {
                    reads++;
                    if (legacy)
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = readLegacyFullName;
                    }
                    else
                    {
                        instruction.opcode = scopeFlag;
                        instruction.operand = null;
                        yield return instruction;
                        yield return new CodeInstruction(OpCodes.Call, readFullName);
                        continue;
                    }
                }
            }

            yield return instruction;
        }

        LogManager.Log(LogLevel.Debug, $"[Text/Name] Patched {reads} display name reads in {original.DeclaringType?.FullName}.{original.Name}");
    }

    /// <summary>
    /// 在已知显示位置查询姓、名、昵称或游戏所选称呼。
    /// Look up a surname, given name, nickname, or game-selected form of address for display.
    /// </summary>
    private static string ReadName(BaseStatus status, string kind, bool scriptOnly)
    {
        var original = kind switch
        {
            NameTextContext.LastName => status.lastName,
            NameTextContext.FirstName => status.firstName,
            NameTextContext.Nickname => status.nickName,
            _ => status.callName
        };
        if (scriptOnly && !_expandingScriptNames) return original;
        if (kind == CallName)
        {
            kind = status.callNameType switch
            {
                CallNameType.lastName => NameTextContext.LastName,
                CallNameType.nickName => NameTextContext.Nickname,
                _ => NameTextContext.FirstName
            };
        }

        return TranslateStatusName(status, original, kind);
    }

    /// <summary>
    /// 保留旧式状态类的称呼选择，并从角色状态读取词条标识。
    /// Preserve the legacy status form of address and take the entry identifier from character state.
    /// </summary>
    private static string ReadLegacyName(LegacyStatus status, string kind)
    {
        var original = kind switch
        {
            NameTextContext.LastName => status.lastName,
            NameTextContext.FirstName => status.firstName,
            NameTextContext.Nickname => status.nickName,
            _ => status.callName
        };
        if (kind == CallName) kind = status.isFirstNameCall ? NameTextContext.FirstName : NameTextContext.LastName;
        return TranslateStatusName(status.maid?.baseStatus, original, kind);
    }

    /// <summary>
    /// 按现行状态类的顺序和分隔符显示译名，未命中时沿用游戏格式。
    /// Display translated name parts in the current status order and delimiter, using the game's formatting on a miss.
    /// </summary>
    private static string ReadFullName(BaseStatus status, string separator, bool scriptOnly)
    {
        if (scriptOnly && !_expandingScriptNames) return BaseStatusMethods.GetFullName(status, separator);
        var originalLast = status.lastName;
        var originalFirst = status.firstName;
        var last = TranslateStatusName(status, originalLast, NameTextContext.LastName);
        var first = TranslateStatusName(status, originalFirst, NameTextContext.FirstName);
        if (last == originalLast && first == originalFirst) return BaseStatusMethods.GetFullName(status, separator);

        return (Product.isEnglish ? first + separator + last : last + separator + first).Trim();
    }

    /// <summary>
    /// 按旧式状态类的分隔规则显示译名。
    /// Display translated name parts using the legacy status delimiter rules.
    /// </summary>
    private static string ReadLegacyFullName(LegacyStatus status, string separator, bool forceSeparator)
    {
        var owner = status.maid?.baseStatus;
        var originalLast = status.lastName;
        var originalFirst = status.firstName;
        var last = TranslateStatusName(owner, originalLast, NameTextContext.LastName);
        var first = TranslateStatusName(owner, originalFirst, NameTextContext.FirstName);
        if (last == originalLast && first == originalFirst) return status.GetFullName(separator, forceSeparator);

        if (!forceSeparator && (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(last))) separator = null;
        return Product.isEnglish ? first + separator + last : last + separator + first;
    }

    /// <summary>
    /// 查询电子名片上显示的 SNS 名。
    /// Look up the SNS name displayed on a character card.
    /// </summary>
    private static string ReadSnsName(CastActor actor) =>
        Translate(actor.snsIdName, new NameTextContext(NameTextContext.Cast, NameTextContext.SnsName, actor.uniqueName));

    /// <summary>
    /// 按固定角色或通用 NPC 的内部标识查询显示用译名。
    /// Look up a display name by the internal cast or generic NPC identifier.
    /// </summary>
    private static string TranslateStatusName(BaseStatus status, string original, string kind)
    {
        if (status?.castActor is { } cast)
            return Translate(original, new NameTextContext(NameTextContext.Cast, kind, cast.uniqueName));

        var npc = status?.genericNpcUniqueName;
        return string.IsNullOrWhiteSpace(npc)
            ? original
            : Translate(original, new NameTextContext(NameTextContext.Npc, kind, npc));
    }

    /// <summary>
    /// 查询一个人名字段，失败时保留原名并仅告警一次。
    /// Look up one name field, preserving the original and warning once on failure.
    /// </summary>
    private static string Translate(string original, NameTextContext name)
    {
        if (string.IsNullOrWhiteSpace(original)) return original;
        try
        {
            if (TextTranslateManager.TryGetNameTranslation(original, out var translated, name))
                return translated;
        }
        catch (Exception exception)
        {
            if (Interlocked.Exchange(ref _failureWarningLogged, 1) == 0)
                LogManager.Warning($"[Text/Name] Display name lookup failed/显示名字查询失败: {exception.Message}");
        }

        return original;
    }
}
