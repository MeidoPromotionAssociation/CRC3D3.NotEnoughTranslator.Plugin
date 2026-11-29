using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BepInEx.Logging;
using CRC.Database;
using CRC.UI;
using CRC3D3.NotEnoughTranslator.Plugin.Manger;
using CRC3D3.NotEnoughTranslator.Plugin.Translation;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;
using HarmonyLib;

namespace CRC3D3.NotEnoughTranslator.Plugin.Hooks.Text;

/// <summary>
/// 在游戏使用随机名字前，按名字类别查询通用文本词库。
/// Look up randomly generated names by kind before the game uses them.
/// </summary>
internal static class RandomNameTranslatePatch
{
    internal const string HarmonyId =
        "github.meidopromotionassociation.crc3d3.notenoughtranslator.plugin.hooks.text.randomnametranslatepatch";

    private static Harmony _harmony;
    private static int _failureWarningLogged;

    /// <summary>
    /// 按配置安装或移除随机名字补丁。
    /// Install or remove the random-name hooks according to the configuration.
    /// </summary>
    internal static void Reload()
    {
        if (!NotEnoughTranslator.EnableRandomNameTranslation.Value)
        {
            Uninstall();
            return;
        }
        if (_harmony != null) return;

        _harmony = new Harmony(HarmonyId);
        TryPatch("MaidRandomName", "GetLastName", Type.EmptyTypes, nameof(LastNamePostfix));
        TryPatch("MaidRandomName", "GetFirstName", Type.EmptyTypes, nameof(FirstNamePostfix));
        TryPatch("MaidRandomName", "GetPlayerName", Type.EmptyTypes, nameof(PlayerNamePostfix));

        var parameterTypes = new[] { typeof(string) };
        foreach (var typeName in new[]
                 {
                     nameof(InitialEditUIName), nameof(HeroineInitialEditUIName),
                     nameof(StatusUIName), nameof(HeroineStatusUIName)
                 })
        {
            TryPatch("CRC.UI." + typeName, nameof(InitialEditUIName.SetRandomName), parameterTypes,
                nameof(SetRandomNameTranspiler), transpiler: true);
        }
    }

    /// <summary>
    /// 移除本功能的 Harmony 补丁。
    /// Remove the Harmony patches owned by this feature.
    /// </summary>
    internal static void Uninstall()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
    }

    /// <summary>
    /// 安装单个名字补丁，个别入口不兼容时继续处理其余入口。
    /// Install one name hook and continue with the remaining targets if it is incompatible.
    /// </summary>
    private static void TryPatch(string typeName, string methodName, Type[] parameterTypes, string patchName,
        bool transpiler = false)
    {
        try
        {
            var type = typeof(GameMain).Assembly.GetType(typeName);
            var target = type == null ? null : AccessTools.DeclaredMethod(type, methodName, parameterTypes);
            if (target == null)
            {
                LogManager.Log(LogLevel.Debug, $"[Text/Name] Hook target unavailable: {typeName}.{methodName}");
                return;
            }

            var patch = new HarmonyMethod(typeof(RandomNameTranslatePatch), patchName);
            _harmony.Patch(target, postfix: transpiler ? null : patch, transpiler: transpiler ? patch : null);
            LogManager.Log(LogLevel.Debug, $"[Text/Name] Patched: {typeName}.{methodName}");
        }
        catch (Exception exception)
        {
            LogManager.Warning($"[Text/Name] Hook unavailable/名字补丁不可用 {typeName}.{methodName}: {exception.Message}");
        }
    }

    /// <summary>
    /// 翻译游戏抽中的默认姓氏。
    /// Translate the default surname selected by the game.
    /// </summary>
    private static void LastNamePostfix(ref string __result) => __result = Translate(__result, NameTextContext.LastName);

    /// <summary>
    /// 翻译游戏抽中的默认女主角名。
    /// Translate the default heroine given name selected by the game.
    /// </summary>
    private static void FirstNamePostfix(ref string __result) => __result = Translate(__result, NameTextContext.FirstName);

    /// <summary>
    /// 翻译游戏抽中的默认玩家名。
    /// Translate the default player given name selected by the game.
    /// </summary>
    private static void PlayerNamePostfix(ref string __result) => __result = Translate(__result, NameTextContext.PlayerName);

    /// <summary>
    /// 翻译从随机名字表读出的字段，让游戏在角色状态和输入框中使用同一个结果。
    /// Translate fields read from the random-name table so the game uses the same result in status and input fields.
    /// </summary>
    private static IEnumerable<CodeInstruction> SetRandomNameTranspiler(IEnumerable<CodeInstruction> instructions,
        MethodBase original)
    {
        var translate = AccessTools.DeclaredMethod(typeof(RandomNameTranslatePatch), nameof(Translate));
        var isPlayer = original.DeclaringType?.Name is nameof(InitialEditUIName) or nameof(StatusUIName);
        var fieldCount = 0;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.opcode != OpCodes.Ldfld || instruction.operand is not FieldInfo field ||
                field.DeclaringType != typeof(InitialEditData.RandomNameText) || field.FieldType != typeof(string)) continue;

            var kind = field.Name switch
            {
                nameof(InitialEditData.RandomNameText.lastName) => NameTextContext.LastName,
                nameof(InitialEditData.RandomNameText.firstName) => isPlayer ? NameTextContext.PlayerName : NameTextContext.FirstName,
                nameof(InitialEditData.RandomNameText.handleName) => NameTextContext.Nickname,
                _ => null
            };
            if (kind == null) continue;

            fieldCount++;
            yield return new CodeInstruction(OpCodes.Ldstr, kind);
            yield return new CodeInstruction(OpCodes.Call, translate);
        }

        if (fieldCount == 0)
            LogManager.Warning($"[Text/Name] No random-name fields found/未找到随机名字字段: {original.DeclaringType?.FullName}.{original.Name}");
        else
            LogManager.Log(LogLevel.Debug, $"[Text/Name] Patched {fieldCount} name reads in {original.DeclaringType?.FullName}.{original.Name}");
    }

    /// <summary>
    /// 查询已知原名和名字类别，未命中或失败时返回游戏抽中的原名。
    /// Look up the original name and its kind, preserving the game's selection on a miss or failure.
    /// </summary>
    private static string Translate(string source, string kind)
    {
        if (string.IsNullOrWhiteSpace(source)) return source;
        try
        {
            if (TextTranslateManager.TryGetOriginalTranslation(source, out var translation, new TextContext(kind)))
                return translation;
        }
        catch (Exception exception)
        {
            if (Interlocked.Exchange(ref _failureWarningLogged, 1) == 0)
                LogManager.Warning($"[Text/Name] Name translation failed/随机名字翻译失败: {exception.Message}");
        }

        return source;
    }
}
