using System.Windows;

namespace ScopeWorkbench.Services;

/// <summary>
/// 从主题令牌（Themes/DesignTokens.xaml）读尺寸/间距，供 C# 动态构建的控件使用，
/// 避免代码里散落 96 / 30 / 118 这类魔法数字。改页面只需改令牌。
/// </summary>
public static class UiTokens
{
    public static double D(string key, double fallback)
        => Application.Current?.TryFindResource(key) is double v ? v : fallback;

    public static Thickness T(string key, Thickness fallback)
        => Application.Current?.TryFindResource(key) is Thickness t ? t : fallback;
}
