using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls
{
    /// <summary>统一应用「下拉按最长选项定宽 + 输入/选择文字居中」等 UI 参数。</summary>
    public static class UiHelpers
    {
        public static void ApplyCenteringAndComboWidths(DependencyObject root) => ApplyTo(root, UiSettings.Load());

        public static void ApplyTo(DependencyObject root, UiSettings s)
        {
            if (root == null || s == null) return;
            foreach (var cb in FindVisualChildren<ComboBox>(root)) AutoSizeCombo(cb, s);
            foreach (var tb in FindVisualChildren<TextBox>(root))
            {
                tb.FontSize = s.InputFontSize;
                if (!tb.AcceptsReturn) tb.TextAlignment = ToTextAlign(s.InputTextAlign);
            }
        }

        public static void AutoSizeCombo(ComboBox cb) => AutoSizeCombo(cb, UiSettings.Load());

        public static void AutoSizeCombo(ComboBox cb, UiSettings s)
        {
            // 通道表里用星号列 + 拉伸排布的下拉框，宽度交给布局，不再按最长项定死。
            if (cb.HorizontalAlignment == HorizontalAlignment.Stretch) return;
            if (cb == null || s == null) return;
            // 外观项（字号/高度/对齐）总是应用
            cb.FontSize = s.ComboFontSize;
            if (s.ComboHeight > 0) cb.Height = s.ComboHeight;
            cb.HorizontalContentAlignment = ToHAlign(s.ComboTextAlign);

            if (s.ComboWidthMode == "Off") return;
            if (s.ComboWidthMode == "Fixed")
            {
                double fw = Math.Max(s.ComboMinWidth, s.ComboFixedWidth);
                if (s.ComboMaxWidth > 0 && fw > s.ComboMaxWidth) fw = s.ComboMaxWidth;
                cb.Width = fw;
                cb.HorizontalAlignment = HorizontalAlignment.Left;
                return;
            }

            double max = 0;
            var tf = new Typeface(cb.FontFamily, cb.FontStyle, cb.FontWeight, cb.FontStretch);
            double dpi = 1.0;
            try { dpi = VisualTreeHelper.GetDpi(cb).PixelsPerDip; } catch { }
            foreach (var item in cb.Items)
            {
                string text = item is ComboBoxItem ci ? (ci.Content?.ToString() ?? "") : (item?.ToString() ?? "");
                if (text.Length == 0) continue;
                var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    tf, cb.FontSize, Brushes.Black, dpi);
                if (ft.Width > max) max = ft.Width;
            }
            if (max <= 0) return;
            double w = Math.Ceiling(max + s.ComboExtraPadding + 16);
            if (w < s.ComboMinWidth) w = s.ComboMinWidth;
            if (s.ComboMaxWidth > 0 && w > s.ComboMaxWidth) w = s.ComboMaxWidth;
            cb.Width = w;
            cb.HorizontalAlignment = HorizontalAlignment.Left;
        }

        private static TextAlignment ToTextAlign(string a) =>
            a == "Left" ? TextAlignment.Left : a == "Right" ? TextAlignment.Right : TextAlignment.Center;

        private static HorizontalAlignment ToHAlign(string a) =>
            a == "Left" ? HorizontalAlignment.Left : a == "Right" ? HorizontalAlignment.Right : HorizontalAlignment.Center;

        public static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T t) yield return t;
                foreach (var d in FindVisualChildren<T>(child)) yield return d;
            }
        }
    }
}