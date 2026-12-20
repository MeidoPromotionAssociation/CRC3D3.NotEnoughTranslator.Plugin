using System;
using BepInEx.Logging;
using CRC3D3.NotEnoughTranslator.Plugin.Hooks.Text;
using CRC3D3.NotEnoughTranslator.Plugin.Loader;
using CRC3D3.NotEnoughTranslator.Plugin.Loader.Processor;
using CRC3D3.NotEnoughTranslator.Plugin.Translation;
using CRC3D3.NotEnoughTranslator.Plugin.Utils;
using HarmonyLib;

namespace CRC3D3.NotEnoughTranslator.Plugin.Manger;

public static class TextTranslateManager
{
    private static readonly TranslatedTextRegistry TranslatedTexts = new();
    private static ResourceModule<TranslationLoadResult> _module;
    private static volatile TranslationCatalog _catalog = TranslationCatalog.Empty;
    private static volatile bool _displayHooksInstalled;
    private static Harmony _displayHarmony;

    public static bool IsLoaded => _module?.IsLoaded == true;
    public static bool IsLoading => _module?.IsLoading == true;
    public static bool IsHookInstalled => _displayHarmony != null || UiTextDisplayPatch.IsInstalled;
    public static int ExactCount => _catalog.ExactCount;
    public static int RegexCount => _catalog.RegexCount;
    public static int EntryCount => ExactCount + RegexCount;
    public static bool AreDisplayHooksInstalled => _displayHooksInstalled;

    /// <summary>
    /// 在 Unity 主线程挂接剧情与界面显示入口，并从 Text 异步加载 JSONL 精确与正则译文。
    /// Patch scenario and UI display entries on Unity's main thread and load JSONL translations asynchronously from Text.
    /// </summary>
    public static void Init()
    {
        if (_module != null || !NotEnoughTranslator.EnableTextTranslation.Value) return;
        try
        {
            _displayHarmony = TextTranslatePatch.Install();
        }
        catch (Exception exception)
        {
            new Harmony(TextTranslatePatch.HarmonyId).UnpatchSelf();
            _displayHarmony = null;
            LogManager.Warning($"[Text] Cannot install display hooks; general text stays query-only/无法安装显示补丁，通用文本仍仅提供查询: {exception.Message}");
        }

        UiTextDisplayPatch.Install();
        RandomNameTranslatePatch.Reload();
        CharacterNameTranslatePatch.Reload();
        SetDisplayHooksInstalled(_displayHarmony != null || UiTextDisplayPatch.IsInstalled);
        LogManager.Log(LogLevel.Debug, $"[Text] Display hooks: script={_displayHarmony != null}, TMP={UiTextDisplayPatch.IsTmpInstalled}");
        _module = new ResourceModule<TranslationLoadResult>("Text", token =>
            AsyncTranslationLoader.LoadOnceAsync("Text", NotEnoughTranslator.TranslationTextPath,
                NotEnoughTranslator.AllowFilesInZipLoadInOrder.Value, token,
                new JsonlTranslationFileProcessor(TimeSpan.FromMilliseconds(
                    NotEnoughTranslator.RegexTimeoutMilliseconds.Value))), ApplyResult);
        _module.Reload();
    }

    /// <summary>
    /// 查询通用文本译文，按配置导出未命中的原文，并在互操作启用时跳过和登记已译文字。
    /// Look up general-text translations, optionally dump misses, and skip or record translated output while interop is active.
    /// </summary>
    /// <param name="sourceText">待翻译的显示文字 / The display text to translate.</param>
    /// <param name="translation">查询成功时返回的译文 / The translated text returned on a successful lookup.</param>
    /// <returns>查询命中时为 true，未命中或跳过已译文字时为 false / True on a match; false on a miss or when skipping recorded output.</returns>
    public static bool TryGetTranslation(string sourceText, out string translation)
    {
        translation = null;
        if (XUATInterop.IsInstalled &&
            (IsNetTranslatedText(sourceText) || UITranslateManager.IsNetTranslatedText(sourceText)))
        {
            LogManager.Log(LogLevel.Debug, $"[Text] Already translated: {sourceText}");
            return false;
        }
        if (!TryGetOriginalTranslation(sourceText, out translation)) return false;
        MarkTranslated(translation);
        return true;
    }

    /// <summary>
    /// 查询已知原文并按配置导出未命中项，由调用方登记译文。
    /// Look up known source text and optionally dump misses, leaving the caller to record translated output.
    /// </summary>
    /// <param name="sourceText">待翻译的已知原文 / The known source text to translate.</param>
    /// <param name="translation">命中时返回的译文 / The translation returned on a match.</param>
    /// <param name="context">可选的剧情、界面或名字语境 / The optional scenario, UI, or name context.</param>
    /// <param name="scriptSource">原文来自剧情显示入口时为 true / True if the original comes from a scenario display entry.</param>
    /// <returns>词库命中时为 true / True if the catalog matches.</returns>
    internal static bool TryGetOriginalTranslation(string sourceText, out string translation,
        TextContext context = default, bool scriptSource = false)
    {
        var catalog = _catalog;
        var found = scriptSource
            ? catalog.TryGetScriptTranslation(sourceText, context, out translation)
            : catalog.TryGetTranslation(sourceText, context, out translation);
        if (LogManager.IsEnabled(LogLevel.Debug) && catalog != TranslationCatalog.Empty && !string.IsNullOrWhiteSpace(sourceText))
            LogLookup(sourceText, translation, found, context);
        if (found) return true;
        if (catalog != TranslationCatalog.Empty && NotEnoughTranslator.EnableTextDump.Value)
            DumpManager.DumpText(sourceText, context, scriptSource);
        return false;
    }

    /// <summary>
    /// 先按人名语境查询显示用译名，未命中时回退到通用词库，仅两者都未命中时导出。
    /// Look up a display name by name context first, fall back to the general catalog, and dump only when both miss.
    /// </summary>
    /// <param name="sourceText">待查询的名字原文 / The source name text to look up.</param>
    /// <param name="translation">命中时返回的译文 / The translation returned on a match.</param>
    /// <param name="name">人名来源、字段及角色标识 / The name source, field, and character identifier.</param>
    /// <returns>人名语境词条或通用词条命中时为 true / True when a name-context or general entry matches.</returns>
    internal static bool TryGetNameTranslation(string sourceText, out string translation, NameTextContext name)
    {
        var catalog = _catalog;
        var context = new TextContext(name);
        var found = catalog.TryGetTranslation(sourceText, context, out translation);
        if (!found) found = catalog.TryGetTranslation(sourceText, out translation);
        if (LogManager.IsEnabled(LogLevel.Debug) && catalog != TranslationCatalog.Empty && !string.IsNullOrWhiteSpace(sourceText))
            LogLookup(sourceText, translation, found, context);
        if (found) return true;
        if (catalog != TranslationCatalog.Empty && NotEnoughTranslator.EnableTextDump.Value)
            DumpManager.DumpText(sourceText, context);
        return false;
    }

    /// <summary>
    /// 记录通用文本查询、匹配结果及可用语境。
    /// Log a general-text lookup, its result, and any available context.
    /// </summary>
    private static void LogLookup(string sourceText, string translation, bool found, TextContext context)
    {
        var kag = context.Kag;
        var ui = context.Ui;
        var location = "";
        if (!context.Name.IsEmpty)
            location = $" (name source={context.Name.Source}, kind={context.Name.Kind}, id={context.Name.Id}, file={kag.Filename})";
        else if (!kag.IsEmpty)
            location = $" (KAG file={kag.Filename}, label={kag.Label}, line={kag.Line}, speaker={kag.Speaker}, " +
                       $"voice={kag.Voice}, target={kag.Target})";
        else if (!ui.IsEmpty)
            location = $" (UI scene={ui.Scene}, path={ui.Path}, component={ui.Component})";

        if (found) LogManager.Log(LogLevel.Debug, $"[Text] Hit{location}: {sourceText} => {translation}");
        else LogManager.Log(LogLevel.Debug, $"[Text] Miss{location}: {sourceText}");
    }

    /// <summary>
    /// 只有原文存在界面词条或开启了导出时，才需要读取组件的完整位置。
    /// Resolve a component's full location only when the source has a UI entry or dumping is enabled.
    /// </summary>
    internal static bool NeedsUiContext(string sourceText)
    {
        var catalog = _catalog;
        return catalog.HasUiContext(sourceText) ||
               (catalog != TranslationCatalog.Empty && NotEnoughTranslator.EnableTextDump.Value);
    }

    /// <summary>
    /// 仅探测精确或正则译文，不将候选结果登记为已翻译输出。
    /// Probe exact or regex translations without recording candidates as translated output.
    /// </summary>
    /// <param name="sourceText">待探测的原文 / The source text to probe.</param>
    /// <returns>精确词条或正则规则命中时为 true / True if an exact entry or regex rule matches.</returns>
    public static bool IsInTranslationDictionary(string sourceText)
    {
        return _catalog.TryGetTranslation(sourceText, out _);
    }

    /// <summary>
    /// 检查文字是否已登记为 NET 的通用文本译文。
    /// Check whether text is recorded as NET general-text output.
    /// </summary>
    /// <param name="text">待检查的文字 / The text to check.</param>
    /// <returns>已登记时为 true，否则为 false / True if the text is recorded; otherwise false.</returns>
    public static bool IsNetTranslatedText(string text)
    {
        return TranslatedTexts.Contains(text);
    }

    /// <summary>
    /// XUAT 互操作启用时登记通用文本译文，避免再次翻译。
    /// Record general-text translations while XUAT interop is active to prevent retranslation.
    /// </summary>
    /// <param name="text">已应用的译文或经过游戏处理的显示文本 / The applied translation or game-processed display text.</param>
    public static void MarkTranslated(string text)
    {
        if (XUATInterop.IsInstalled) TranslatedTexts.Add(text);
    }

    /// <summary>
    /// 登记实际显示 Hook 的安装状态，供接入诊断使用。
    /// Track display-hook installation for integration diagnostics.
    /// </summary>
    /// <param name="installed">显示 Hook 确已安装时为 true，移除后为 false / True only after display hooks are installed; false after removal.</param>
    public static void SetDisplayHooksInstalled(bool installed)
    {
        _displayHooksInstalled = installed;
    }

    /// <summary>
    /// 在 Unity 主线程按启用配置初始化、重载或卸载通用文本模块。
    /// Initialize, reload, or unload the general-text module on Unity's main thread according to its enable setting.
    /// </summary>
    public static void Reload()
    {
        if (!NotEnoughTranslator.EnableTextTranslation.Value) Unload();
        else if (_module == null) Init();
        else
        {
            RandomNameTranslatePatch.Reload();
            CharacterNameTranslatePatch.Reload();
            _module.Reload();
        }
    }

    /// <summary>
    /// 移除显示补丁，取消加载，清空通用文本资源及译文登记，并重置显示 Hook 状态。
    /// Remove display patches, cancel loading, clear general-text resources and recorded outputs, and reset display-hook state.
    /// </summary>
    public static void Unload()
    {
        RandomNameTranslatePatch.Uninstall();
        CharacterNameTranslatePatch.Uninstall();
        UiTextDisplayPatch.Uninstall();
        _displayHarmony?.UnpatchSelf();
        _displayHarmony = null;
        _module?.Dispose();
        _module = null;
        _catalog = TranslationCatalog.Empty;
        _displayHooksInstalled = false;
        TranslatedTexts.Clear();
    }

    /// <summary>
    /// 发布新的通用文本快照，并清空本模块上一轮的译文登记。
    /// Publish a new general-text snapshot and clear this module's previously recorded outputs.
    /// </summary>
    /// <param name="result">成功完成的通用文本加载结果 / The successfully loaded general-text resources.</param>
    private static void ApplyResult(TranslationLoadResult result)
    {
        _catalog = new TranslationCatalog(result.TextTranslations, result.TextRegexTranslations,
            result.ContextualTextTranslations, result.ScriptPlaceholderTranslations);
        TranslatedTexts.Clear();
        UiTextDisplayPatch.RefreshVisible();
        LogManager.Info($"[Text] Loaded/已加载 {ExactCount} exact, {RegexCount} regex, " +
                        $"{result.SkippedLines} skipped, {result.ElapsedMilliseconds} ms");
    }
}
