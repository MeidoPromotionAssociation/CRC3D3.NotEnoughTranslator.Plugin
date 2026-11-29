using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx.Logging;
using CRC3D3.NotEnoughTranslator.Plugin.Hooks.UI;
using CRC3D3.NotEnoughTranslator.Plugin.Loader;
using CRC3D3.NotEnoughTranslator.Plugin.Loader.Processor;
using CRC3D3.NotEnoughTranslator.Plugin.Translation;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;
using HarmonyLib;
using I2.Loc;

namespace CRC3D3.NotEnoughTranslator.Plugin.Manger;

public static class UITranslateManager
{
    private static readonly TranslatedTextRegistry TranslatedTexts = new();
    private static readonly ConditionalWeakTable<string, object> DisplayOutputs = new();
    private static readonly object DisplayOutput = new();
    private static ResourceModule<TranslationLoadResult> _module;
    private static ResourceModule<TextureReplacementCatalog> _spriteModule;
    private static volatile TranslationCatalog _catalog = TranslationCatalog.Empty;
    private static bool _refreshPending;
    private static Harmony _textHarmony;

    public static bool IsLoaded => _module?.IsLoaded == true;
    public static bool IsLoading => _module?.IsLoading == true;
    public static bool IsHookInstalled => _textHarmony != null;
    public static int EntryCount => _catalog.ExactCount;

    /// <summary>
    /// 在 Unity 主线程初始化配置的 TMP 字体，以及启用的 I2 与 UI 精灵资源。
    /// Initialize configured TMP fonts and enabled I2 and UI sprite resources on Unity's main thread.
    /// </summary>
    public static void Init()
    {
        TmpFontReplacePatch.Init(NotEnoughTranslator.EnableTMPFontReplace.Value,
            NotEnoughTranslator.OverrideFontTextMeshPro.Value,
            NotEnoughTranslator.FallbackFontTextMeshPro.Value);
        Reload();
    }

    /// <summary>
    /// 安装 I2 与本地化就绪补丁，并从 UI/Text 异步加载词条。
    /// Install the I2 and localization-readiness hooks and load terms asynchronously from UI/Text.
    /// </summary>
    private static void InitText()
    {
        if (_module != null || !NotEnoughTranslator.EnableUITranslation.Value) return;
        try
        {
            _textHarmony = Harmony.CreateAndPatchAll(typeof(UITextTranslatePatch), UITextTranslatePatch.HarmonyId);
            LogManager.Log(LogLevel.Debug, "[UI/I2] Installed translation query hook");
        }
        catch (Exception exception)
        {
            new Harmony(UITextTranslatePatch.HarmonyId).UnpatchSelf();
            _textHarmony = null;
            LogManager.Error($"[UI] Cannot install I2 hook/无法安装 I2 补丁: {exception.Message}");
            return;
        }

        LocalizationReadyPatch.Install();

        _module = new ResourceModule<TranslationLoadResult>("UI", token =>
            AsyncTranslationLoader.LoadOnceAsync("UI", NotEnoughTranslator.UITextPath,
                NotEnoughTranslator.AllowFilesInZipLoadInOrder.Value, token,
                new CsvTranslationFileProcessor()), ApplyResult);
        _module.Reload();
    }

    /// <summary>
    /// 从当前 UI 快照中按 I2 词条键查询译文，不执行参数或格式处理。
    /// Look up an I2 term in the current UI snapshot without processing parameters or formatting.
    /// </summary>
    /// <param name="term">I2 词条键 / The I2 term key.</param>
    /// <param name="translation">查询成功时返回的译文模板 / The translation template returned on a successful lookup.</param>
    /// <returns>命中词条时为 true，否则为 false / True if the term is found; otherwise false.</returns>
    public static bool TryGetTranslation(string term, out string translation)
    {
        return _catalog.TryGetTranslation(term, out translation);
    }

    /// <summary>
    /// 首份快照发布后导出未翻译的 I2 词条，包含发布过程触发的首次 UI 刷新。
    /// Dump untranslated I2 terms after the first snapshot is published, including the initial UI refresh during publication.
    /// </summary>
    /// <param name="term">查询未命中的 I2 词条键 / The I2 term key from an unsuccessful lookup.</param>
    /// <param name="original">游戏返回的原始显示文字 / The original display text returned by the game.</param>
    public static void DumpTerm(string term, string original)
    {
        var catalog = _catalog;
        if (catalog == TranslationCatalog.Empty || catalog.TryGetTranslation(term, out _)) return;
        DumpManager.DumpTerm(term, original);
    }

    /// <summary>
    /// 检查文字是否已登记为 NET 的 UI 译文。
    /// Check whether text is recorded as NET UI output.
    /// </summary>
    /// <param name="text">待检查的文字 / The text to check.</param>
    /// <returns>已登记时为 true，否则为 false / True if the text is recorded; otherwise false.</returns>
    public static bool IsNetTranslatedText(string text)
    {
        return TranslatedTexts.Contains(text);
    }

    /// <summary>
    /// 登记 I2 返回的最终字串，并在互操作启用时保护其内容免于 XUAT 重译。
    /// Track the final string returned by I2 and protect its contents from XUAT while interop is active.
    /// </summary>
    /// <param name="text">参数展开和格式处理完成后的译文 / The translation after parameter expansion and formatting.</param>
    public static void MarkTranslated(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        DisplayOutputs.GetValue(text, _ => DisplayOutput);
        if (XUATInterop.IsInstalled) TranslatedTexts.Add(text);
    }

    /// <summary>
    /// 通过字串实例识别直接写入组件的 I2 译文。
    /// Identify an I2 translation passed directly to a component by string identity.
    /// </summary>
    internal static bool IsI2Output(string text) => text != null && DisplayOutputs.TryGetValue(text, out _);

    /// <summary>
    /// 在 Unity 主线程按启用配置初始化、重载或卸载 UI 模块。
    /// Initialize, reload, or unload the UI module on Unity's main thread according to its enable setting.
    /// </summary>
    public static void Reload()
    {
        if (!NotEnoughTranslator.EnableUITranslation.Value) UnloadText();
        else if (_module == null) InitText();
        else _module.Reload();

        if (NotEnoughTranslator.EnableUISpriteReplace.Value)
        {
            _spriteModule ??= new ResourceModule<TextureReplacementCatalog>("UI/Sprite", token =>
                Task.Run(() => TextureReplacementCatalog.Load(NotEnoughTranslator.UISpritePath, token), token),
                UISpriteReplacePatch.ApplyCatalog);
            _spriteModule.Reload();
        }
        else UnloadSprites();
    }

    /// <summary>
    /// 卸载 I2 和精灵资源，移除 UI 补丁并还原显示。
    /// Unload I2 and sprite resources, remove UI hooks, and restore display values.
    /// </summary>
    public static void Unload()
    {
        UnloadText();
        UnloadSprites();
    }

    /// <summary>
    /// 取消精灵索引加载并还原已替换的 uGUI 精灵。
    /// Cancel sprite indexing and restore replaced uGUI sprites.
    /// </summary>
    private static void UnloadSprites()
    {
        _spriteModule?.Dispose();
        _spriteModule = null;
        UISpriteReplacePatch.Unload();
    }

    /// <summary>
    /// 卸载 UI 资源和翻译补丁并请求原生刷新，保留就绪回调直到插件退出。
    /// Unload UI resources and translation hooks and request a native refresh, retaining readiness callbacks until plugin shutdown.
    /// </summary>
    private static void UnloadText()
    {
        var hadTranslations = EntryCount != 0;
        _module?.Dispose();
        _module = null;
        _catalog = TranslationCatalog.Empty;
        TranslatedTexts.Clear();
        _textHarmony?.UnpatchSelf();
        _textHarmony = null;
        UITextTranslatePatch.ClearWarnings();
        _refreshPending |= hadTranslations;
        RefreshIfReady();
    }

    /// <summary>
    /// 插件销毁时卸载 UI 和 TMP 字体，清空待刷新状态并移除本地化就绪补丁。
    /// Unload UI and TMP fonts on plugin destruction, clear pending refresh state, and remove the localization-readiness hook.
    /// </summary>
    internal static void Shutdown()
    {
        Unload();
        TmpFontReplacePatch.Unload();
        _refreshPending = false;
        LocalizationReadyPatch.Uninstall();
    }

    /// <summary>
    /// 在主线程发布 UI 词条快照，清理旧登记记录并请求刷新显示。
    /// Publish the UI term snapshot on the main thread, clear old recorded outputs, and request a display refresh.
    /// </summary>
    /// <param name="result">成功完成的 UI 资源加载结果 / The successfully loaded UI resources.</param>
    private static void ApplyResult(TranslationLoadResult result)
    {
        _catalog = new TranslationCatalog(result.I2Terms, Array.Empty<RegexTranslationRule>());
        TranslatedTexts.Clear();
        UITextTranslatePatch.ClearWarnings();
        _refreshPending = true;
        LogManager.Info($"[UI] Loaded/已加载 {EntryCount} terms, {result.SkippedLines} skipped, {result.ElapsedMilliseconds} ms");
        if (!LocalizeManager.isSetupCompleted)
            LogManager.Log(LogLevel.Debug, "[UI/I2] Waiting for game localization setup");
        RefreshIfReady();
    }

    /// <summary>
    /// 本地化初始化完成且存在待处理刷新时，强制刷新 I2 组件。
    /// Force an I2 component refresh only when localization setup is complete and a refresh is pending.
    /// </summary>
    internal static void RefreshIfReady()
    {
        if (!_refreshPending || !LocalizeManager.isSetupCompleted) return;
        _refreshPending = false;
        try
        {
            LocalizationManager.LocalizeAll(true);
            LogManager.Log(LogLevel.Debug, "[UI/I2] Refreshed localized objects");
        }
        catch (Exception exception)
        {
            LogManager.Warning($"[UI] Cannot refresh localized objects/无法刷新本地化组件: {exception.Message}");
        }
    }
}
