using System;
using System.IO;
using System.Text.Json.Serialization;

namespace ScopeWorkbench.Services;

/// <summary>可调的 UI 参数（用于「界面参数微调」页），持久化到 ui-settings.json。</summary>
/// <remarks>
/// B1 起「宽度模式」组全部退役：宽度改由 <c>Controls/TextMetrics.cs</c> 按文字实测，
/// 不再允许"固定统一宽度 / 最长选项+额外内边距 / 最小最大宽度"这些与"禁硬编码"冲突的开关。
/// 旧 ui-settings.json 里的这些键仍会被反序列化忽略（不会报错），无需手工清理。
/// </remarks>
public sealed class UiSettings
{
    // ---- 下拉框 ----
    /// <summary>下拉选中文字对齐：Left/Center/Right。</summary>
    public string ComboTextAlign { get; set; } = "Center";
    public double ComboFontSize { get; set; } = 13;
    public double ComboHeight { get; set; } = 32;

    // ---- 输入框 ----
    public string InputTextAlign { get; set; } = "Center";
    public double InputFontSize { get; set; } = 13;

    [JsonIgnore]
    public bool IsReadOnly { get; private set; }

    [JsonIgnore]
    public string? LoadError { get; private set; }

    public UiSettings Clone() => (UiSettings)MemberwiseClone();

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "ui-settings.json");

    public static UiSettings Load()
    {
        // SW-06 / P0-4: 读取失败/损坏时回退默认对象并进入只读保护。
        var result = JsonFileStore.Load<UiSettings>(FilePath);
        if (result.Status == JsonLoadStatus.Loaded && result.Value != null)
            return result.Value;
        return new UiSettings
        {
            IsReadOnly = result.IsFailure,
            LoadError = result.Message,
        };
    }

    public void Save()
    {
        // SW-06: 原子写；避免半截 JSON 让下次启动把所有界面微调参数（含通道行宽）全部回默认。
        JsonFileStore.Save(FilePath, this);
    }
}
