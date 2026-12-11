using System;
using System.IO;

namespace ScopeWorkbench.Services;

/// <summary>可调的 UI 参数（用于「界面参数微调」页），持久化到 ui-settings.json。</summary>
public sealed class UiSettings
{
    // ---- 下拉框 ----
    /// <summary>宽度模式：Longest=按最长选项 / Fixed=固定统一宽 / Off=不自动。 </summary>
    public string ComboWidthMode { get; set; } = "Longest";
    /// <summary>在最长选项宽度上额外加的左右内边距(px)。</summary>
    public double ComboExtraPadding { get; set; } = 14;
    public double ComboMinWidth { get; set; } = 56;
    /// <summary>最大宽度(px)，0 表示不限制。</summary>
    public double ComboMaxWidth { get; set; } = 0;
    public double ComboFixedWidth { get; set; } = 120;
    /// <summary>下拉选中文字对齐：Left/Center/Right。</summary>
    public string ComboTextAlign { get; set; } = "Center";
    public double ComboFontSize { get; set; } = 13;
    public double ComboHeight { get; set; } = 32;

    // ---- 输入框 ----
    public string InputTextAlign { get; set; } = "Center";
    public double InputFontSize { get; set; } = 13;

    public UiSettings Clone() => (UiSettings)MemberwiseClone();

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "ui-settings.json");

    public static UiSettings Load()
    {
        // SW-06: 原子读；损坏文件由 JsonFileStore 归档成 ui-settings.json.bad-* 后回退默认值。
        return JsonFileStore.Load<UiSettings>(FilePath) ?? new UiSettings();
    }

    public void Save()
    {
        // SW-06: 原子写；避免半截 JSON 让下次启动把所有界面微调参数（含通道行宽）全部回默认。
        JsonFileStore.Save(FilePath, this);
    }
}