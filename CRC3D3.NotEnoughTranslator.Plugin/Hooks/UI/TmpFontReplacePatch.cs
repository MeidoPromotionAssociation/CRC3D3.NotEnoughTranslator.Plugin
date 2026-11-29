using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Logging;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;
using HarmonyLib;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CRC3D3.NotEnoughTranslator.Plugin.Hooks.UI;

internal static class TmpFontReplacePatch
{
    internal const string HarmonyId =
        "github.meidopromotionassociation.crc3d3.notenoughtranslator.plugin.hooks.ui.tmpfontreplacepatch";
    internal const string DefaultOverrideFontPath =
        "BepInEx/NotEnoughTranslator/NotoSansSC_sdf32_optimized_12k_lz4_2020";

    private static readonly HashSet<Material> ReplacementMaterials = new();
    private static ConditionalWeakTable<TMP_Text, OriginalFont> _originals = new();
    private static AccessTools.FieldRef<TMP_Text, Material> _instanceMaterial;
    private static Harmony _harmony;
    private static TMP_FontAsset _overrideFont;
    private static TMP_FontAsset _layoutFont;
    private static (List<TMP_FontAsset> Fonts, TMP_FontAsset Font) _fallback;
    private static bool _applying;
    private static bool _applyFailureLogged;

    private sealed class OriginalFont
    {
        internal TMP_FontAsset Font;
        internal Material Material;
        internal Material InstanceMaterial;
        internal Material ReplacementInstanceMaterial;
    }

    /// <summary>
    /// 启动时按开关加载替换字体，加载配置的回退字体，并刷新已经激活的 TMP 组件。
    /// Load the replacement font when enabled, load the configured fallback, and refresh active TMP components at startup.
    /// </summary>
    internal static void Init(bool enableOverride, string overrideSource, string fallbackSource)
    {
        overrideSource = enableOverride ? (overrideSource?.Trim() ?? string.Empty) : string.Empty;
        fallbackSource = fallbackSource?.Trim() ?? string.Empty;
        LogManager.Log(LogLevel.Debug,
            $"[UI/TMP] Font settings: override enabled={enableOverride}, override='{overrideSource}', fallback='{fallbackSource}'");
        var replacement = LoadFont(overrideSource, "OverrideFontTextMeshPro", overrideSource == DefaultOverrideFontPath);
        var fallback = fallbackSource == overrideSource
            ? replacement
            : LoadFont(fallbackSource, "FallbackFontTextMeshPro");
        if (fallback != null) InstallFallback(fallback);
        if (replacement != null) InstallOverride(replacement);
        if (_overrideFont == null && _fallback.Font == null) return;

        foreach (var label in Object.FindObjectsByType<TMP_Text>(FindObjectsSortMode.None))
        {
            if (!label.isActiveAndEnabled) continue;
            ApplyOverride(label);
            if (_fallback.Font != null) label.havePropertiesChanged = true;
        }
    }

    /// <summary>
    /// 从 AssetBundle 或游戏 Resources 读取 TMP 字体，默认替换包未安装时静默跳过。
    /// Read a TMP font from an AssetBundle or game Resources, quietly skipping an absent default replacement bundle.
    /// </summary>
    private static TMP_FontAsset LoadFont(string source, string setting, bool optionalBundle = false)
    {
        if (source.Length == 0) return null;
        AssetBundle bundle = null;
        TMP_FontAsset loaded = null;
        try
        {
            var path = Path.Combine(Paths.GameRootPath, source);
            TMP_FontAsset font;
            if (File.Exists(path))
            {
                LogManager.Log(LogLevel.Debug, $"[UI/TMP] Loading AssetBundle: {setting} => {path}");
                bundle = AssetBundle.LoadFromFile(path);
                if (bundle == null) throw new InvalidDataException("Cannot open AssetBundle/无法打开 AssetBundle");
                font = (TMP_FontAsset)bundle.LoadAllAssets(typeof(TMP_FontAsset)).FirstOrDefault();
            }
            else
            {
                if (optionalBundle)
                {
                    LogManager.Log(LogLevel.Debug, $"[UI/TMP] Default font bundle missing: {path}");
                    return null;
                }
                if (Path.IsPathRooted(source))
                    throw new FileNotFoundException("AssetBundle file not found/找不到 AssetBundle 文件");
                LogManager.Log(LogLevel.Debug, $"[UI/TMP] Loading Unity Resources font: {setting} => {source}");
                font = Resources.Load(source.Replace('\\', '/'), typeof(TMP_FontAsset)) as TMP_FontAsset;
            }

            if (font == null) throw new InvalidDataException("TMP_FontAsset not found/未找到 TMP_FontAsset");
            var material = font.material;
            if (material == null) throw new InvalidDataException("Font material not found/未找到字体材质");
            if (material.shader == null || !material.shader.isSupported || material.shader.name == "Hidden/InternalErrorShader")
                throw new InvalidDataException("Font shader is unavailable/字体着色器不可用");

            ShaderUtilities.GetShaderPropertyIDs();
            _ = font.characterLookupTable;
            if (font.atlasTextures is not { Length: > 0 } || font.atlasTexture == null ||
                material.mainTexture != font.atlasTexture)
                throw new InvalidDataException("Font atlas is missing or does not match its material/字体图集缺失或与材质不匹配");

            loaded = font;
            LogManager.Info($"[UI/TMP] {setting}: {font.name} ({source})");
        }
        catch (Exception exception)
        {
            LogManager.Warning($"[UI/TMP] {setting}: cannot load font/无法加载字体 {source}: {exception.Message}");
        }
        finally
        {
            if (bundle != null) bundle.Unload(loaded == null);
        }

        return loaded;
    }

    /// <summary>
    /// 将字体加到 TMP 全局回退列表的有效末尾，保留游戏现有回退顺序。
    /// Append the font to the effective end of TMP's global fallbacks, preserving the game's lookup order.
    /// </summary>
    private static void InstallFallback(TMP_FontAsset font)
    {
        try
        {
            var settings = TMP_Settings.instance;
            if (settings == null) throw new InvalidOperationException("TMP Settings not found/未找到 TMP Settings");

            var fonts = TMP_Settings.fallbackFontAssets;
            if (fonts == null)
            {
                fonts = new List<TMP_FontAsset>();
                AccessTools.Field(typeof(TMP_Settings), "m_fallbackFontAssets").SetValue(settings, fonts);
            }

            var end = fonts.FindIndex(entry => entry == null);
            if (end < 0) end = fonts.Count;
            var existing = fonts.IndexOf(font);
            if (existing >= 0 && existing < end) return;

            fonts.Insert(end, font);
            _fallback = (fonts, font);
            LogManager.Log(LogLevel.Debug, $"[UI/TMP] Registered fallback font: {font.name} (index={end})");
        }
        catch (Exception exception)
        {
            LogManager.Warning($"[UI/TMP] Cannot register fallback font/无法注册回退字体: {exception.Message}");
        }
    }

    /// <summary>
    /// 在 TMP 启用或加载字体后替换字体，并挂接后续材质写入。
    /// Override fonts after TMP enables or loads a font, and hook later material assignments.
    /// </summary>
    private static void InstallOverride(TMP_FontAsset font)
    {
        var harmony = new Harmony(HarmonyId);
        try
        {
            _instanceMaterial = AccessTools.FieldRefAccess<TMP_Text, Material>("m_fontMaterial");
            var hooks = typeof(TmpFontReplacePatch);
            var apply = new HarmonyMethod(hooks, nameof(FontReadyPostfix));
            foreach (var type in new[] { typeof(TextMeshProUGUI), typeof(TextMeshPro) })
            {
                harmony.Patch(AccessTools.DeclaredMethod(type, "OnEnable"), postfix: apply);
                harmony.Patch(AccessTools.DeclaredMethod(type, "LoadFontAsset"), postfix: apply);
            }

            var material = new HarmonyMethod(hooks, nameof(FontMaterialPrefix));
            harmony.Patch(AccessTools.PropertySetter(typeof(TMP_Text), nameof(TMP_Text.fontSharedMaterial)), prefix: material);
            harmony.Patch(AccessTools.PropertySetter(typeof(TMP_Text), nameof(TMP_Text.fontMaterial)), prefix: material);
            _overrideFont = FitGameLineHeight(font);
            _harmony = harmony;
            LogManager.Log(LogLevel.Debug, $"[UI/TMP] Installed TMP font hooks: {_overrideFont.name}");
        }
        catch (Exception exception)
        {
            harmony.UnpatchSelf();
            ReleaseLayoutFont();
            LogManager.Warning($"[UI/TMP] Cannot install font override hooks/无法安装字体替换补丁: {exception.Message}");
        }
    }

    /// <summary>
    /// 用游戏的默认字体行高约束较高的静态替换字体，防止固定高度的标签截掉第一行。
    /// Fit a taller static replacement font to the game's default line metrics so fixed-height labels can render their first line.
    /// </summary>
    private static TMP_FontAsset FitGameLineHeight(TMP_FontAsset font)
    {
        if (font.atlasPopulationMode != AtlasPopulationMode.Static) return font;
        var gameFont = TMP_Settings.GetFontAsset();
        if (gameFont == null || gameFont == font) return font;

        var game = gameFont.faceInfo;
        var face = font.faceInfo;
        if (game.pointSize <= 0 || game.scale <= 0 || face.pointSize <= 0 || face.scale <= 0 ||
            game.ascentLine <= game.descentLine || game.lineHeight <= 0) return font;

        var ratio = (game.scale / game.pointSize) / (face.scale / face.pointSize);
        var ascent = game.ascentLine * ratio;
        var descent = game.descentLine * ratio;
        LogManager.Log(LogLevel.Debug,
            $"[UI/TMP] Line metrics in replacement font units: {font.name}={face.ascentLine - face.descentLine}, {gameFont.name}={ascent - descent}");
        if (face.ascentLine - face.descentLine <= ascent - descent) return font;

        face.ascentLine = ascent;
        face.descentLine = descent;
        face.lineHeight = game.lineHeight * ratio;
        _layoutFont = Object.Instantiate(font);
        _layoutFont.hideFlags = HideFlags.HideAndDontSave;
        _layoutFont.faceInfo = face;
        LogManager.Info($"[UI/TMP] Fitted replacement line height to {gameFont.name}/已按游戏字体调整替换字体行高");
        return _layoutFont;
    }

    /// <summary>
    /// 释放为行高适配创建的字体副本。
    /// Release the font copy created for line-height fitting.
    /// </summary>
    private static void ReleaseLayoutFont()
    {
        if (_layoutFont != null) Object.Destroy(_layoutFont);
        _layoutFont = null;
    }

    /// <summary>
    /// 等 TMP 自身初始化完成后再替换，允许游戏先把占位字体换成实际字体。
    /// Wait for TMP initialization before overriding so the game can resolve its placeholder fonts first.
    /// </summary>
    private static void FontReadyPostfix(TMP_Text __instance, bool ___m_isAwake)
    {
        if (___m_isAwake) ApplyOverride(__instance);
    }

    /// <summary>
    /// 切换字体并更新共享及实例材质的图集，记录原值以便还原。
    /// Switch the font and update the atlas on shared and instance materials, recording the originals for restoration.
    /// </summary>
    private static void ApplyOverride(TMP_Text label)
    {
        if (_applying || _overrideFont == null || label == null || label.font == null || label.font == _overrideFont)
            return;

        var font = label.font;
        var material = label.fontSharedMaterial;
        var instanceMaterial = _instanceMaterial(label);
        var original = _originals.GetValue(label, _ => new OriginalFont());
        var originalInstanceMaterial = instanceMaterial == original.ReplacementInstanceMaterial
            ? original.InstanceMaterial
            : instanceMaterial;
        _applying = true;
        try
        {
            var replacement = WithReplacementAtlas(material);
            label.font = _overrideFont;
            if (instanceMaterial != null)
                _instanceMaterial(label) = instanceMaterial == material ? replacement : WithReplacementAtlas(instanceMaterial);
            label.fontSharedMaterial = replacement;
            label.UpdateMeshPadding();
            original.Font = font;
            original.Material = material;
            original.InstanceMaterial = originalInstanceMaterial;
            original.ReplacementInstanceMaterial = _instanceMaterial(label);
            LogManager.Log(LogLevel.Debug,
                $"[UI/TMP] Replaced label font: {label.GetType().Name} {label.name} | {font.name} => {_overrideFont.name}");
        }
        catch (Exception exception)
        {
            RestoreFont(label, font, material, originalInstanceMaterial);
            _originals.Remove(label);
            WarnApplyFailure(exception);
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// 游戏或 I2 在替换后写入原材质时，保留其样式并使用新字体的图集。
    /// Preserve the material's styling and use the replacement atlas when the game or I2 assigns a material after the override.
    /// </summary>
    private static void FontMaterialPrefix(TMP_Text __instance, ref Material __0)
    {
        if (_overrideFont == null || __instance.font != _overrideFont || __0 == null ||
            __0.mainTexture == _overrideFont.atlasTexture) return;

        if (_originals.TryGetValue(__instance, out var original) && original.Material != null &&
            __0.mainTexture == original.Material.mainTexture)
            original.Material = __0;
        try
        {
            __0 = WithReplacementAtlas(__0);
        }
        catch (Exception exception)
        {
            __0 = _overrideFont.material;
            WarnApplyFailure(exception);
        }
    }

    /// <summary>
    /// 使用 TMP 的材质缓存保留原 SDF 着色器、遮罩和描边，并复制新图集的参数。
    /// Use TMP's material cache to retain the original SDF shader, masking, and outline while copying the new atlas settings.
    /// </summary>
    private static Material WithReplacementAtlas(Material source)
    {
        var target = _overrideFont.material;
        if (source == null || source == target) return target;
        if (source.mainTexture == _overrideFont.atlasTexture) return source;
        if (!source.HasProperty(ShaderUtilities.ID_GradientScale) || !target.HasProperty(ShaderUtilities.ID_GradientScale))
            return target;

        var material = TMP_MaterialManager.GetFallbackMaterial(source, target);
        if (ReplacementMaterials.Add(material)) TMP_MaterialManager.AddFallbackMaterialReference(material);
        return material;
    }

    /// <summary>
    /// 插件退出时移除补丁和全局回退项，并还原记录过的存活组件。
    /// Remove hooks and the global fallback on shutdown, restoring surviving components that were recorded.
    /// </summary>
    internal static void Unload()
    {
        _fallback.Fonts?.Remove(_fallback.Font);
        _fallback = default;
        if (_harmony == null) return;

        _harmony.UnpatchSelf();
        _harmony = null;
        foreach (var label in Resources.FindObjectsOfTypeAll<TMP_Text>())
            if (label != null && label.font == _overrideFont && _originals.TryGetValue(label, out var original))
                RestoreFont(label, original.Font, original.Material, original.InstanceMaterial);
        foreach (var material in ReplacementMaterials) TMP_MaterialManager.ReleaseFallbackMaterial(material);
        ReplacementMaterials.Clear();
        _originals = new ConditionalWeakTable<TMP_Text, OriginalFont>();
        _overrideFont = null;
        ReleaseLayoutFont();
    }

    /// <summary>
    /// 还原组件此前使用的字体、共享材质和实例材质。
    /// Restore the component's previous font, shared material, and instance material.
    /// </summary>
    private static void RestoreFont(TMP_Text label, TMP_FontAsset font, Material material, Material instanceMaterial)
    {
        try
        {
            if (font == null) return;
            label.font = font;
            _instanceMaterial(label) = instanceMaterial;
            if (material != null) label.fontSharedMaterial = material;
            label.UpdateMeshPadding();
        }
        catch (Exception exception)
        {
            WarnApplyFailure(exception);
        }
    }

    /// <summary>
    /// 字体应用失败时只记录一次警告，避免重复控件刷屏。
    /// Log only one application failure to avoid repeated warnings from multiple controls.
    /// </summary>
    private static void WarnApplyFailure(Exception exception)
    {
        if (_applyFailureLogged) return;
        _applyFailureLogged = true;
        LogManager.Warning($"[UI/TMP] Font override failed/字体替换失败: {exception.Message}");
    }
}
