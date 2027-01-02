using System;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace BubuTranslar.Services;

/// <summary>
/// 现代语义色板（CSS Token 的 WPF ResourceDictionary 等价实现）
/// 统一驱动亮色 / 暗色主题、输入区与目标区视觉区分、便利贴质感与滑动开关
/// </summary>
public static class ThemeManager
{
    public static void ApplyTheme(bool isDark)
    {
        var app = Application.Current;
        if (app == null) return;

        try
        {
            ApplicationThemeManager.Apply(isDark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        }
        catch { }

        var res = app.Resources;

        if (isDark)
        {
            SetBrush(res, "AccentBrandBrush", "#60A5FA");
            SetBrush(res, "AppCanvasBrush", "#0F172A");
            SetBrush(res, "TopBarBrush", "#1E293B");
            SetBrush(res, "TopBarBorderBrush", "#334155");
            SetBrush(res, "FooterBarBrush", "#111827");

            SetBrush(res, "TextPrimaryBrush", "#F1F5F9");
            SetBrush(res, "TextSecondaryBrush", "#94A3B8");
            SetBrush(res, "TextMutedBrush", "#64748B");

            // 输入区（冷蓝语义） vs 目标区（翠绿/靛蓝语义）
            SetBrush(res, "SourceCardBgBrush", "#162032");
            SetBrush(res, "SourceCardBorderBrush", "#2563EB");
            SetBrush(res, "SourceBadgeBgBrush", "#1E3A8A");
            SetBrush(res, "SourceBadgeFgBrush", "#93C5FD");
            SetBrush(res, "SourceComboBgBrush", "#1E293B");

            SetBrush(res, "TargetCardBgBrush", "#132620");
            SetBrush(res, "TargetCardBorderBrush", "#059669");
            SetBrush(res, "TargetBadgeBgBrush", "#064E3B");
            SetBrush(res, "TargetBadgeFgBrush", "#6EE7B7");
            SetBrush(res, "TargetComboBgBrush", "#182C26");

            SetBrush(res, "SurfaceCardBrush", "#1E293B");
            SetBrush(res, "SurfaceSubtleBrush", "#273549");
            SetBrush(res, "SurfaceElevatedBrush", "#1F2937");
            SetBrush(res, "BorderLightBrush", "#334155");
            SetBrush(res, "BorderStrongBrush", "#475569");
            SetBrush(res, "DrawerBgBrush", "#1E293B");
            SetBrush(res, "InputBgBrush", "#0F172A");
            SetBrush(res, "InputBorderBrush", "#334155");

            // 警告横幅与语义徽章
            SetBrush(res, "WarningBannerBgBrush", "#3B2A12");
            SetBrush(res, "WarningBannerBorderBrush", "#B45309");
            SetBrush(res, "WarningBannerFgBrush", "#FDE68A");
            SetBrush(res, "AccentBadgeBgBrush", "#312E81");
            SetBrush(res, "AccentBadgeFgBrush", "#C7D2FE");
            SetBrush(res, "AccentHighlightFgBrush", "#818CF8");
            SetBrush(res, "AccentBannerBgBrush", "#1E2547");
            SetBrush(res, "AccentBannerBorderBrush", "#4338CA");
            SetBrush(res, "SuccessBadgeBgBrush", "#064E3B");
            SetBrush(res, "SuccessBadgeFgBrush", "#6EE7B7");
            SetBrush(res, "DictBadgeBgBrush", "#134E4A");
            SetBrush(res, "DictBadgeFgBrush", "#5EEAD4");
            SetBrush(res, "DictWordBgBrush", "#113B38");
            SetBrush(res, "DictWordFgBrush", "#99F6E4");

            // 错误反馈与禁用按钮
            SetBrush(res, "ErrorTextBrush", "#F87171");
            SetBrush(res, "ButtonDisabledBgBrush", "#273549");
            SetBrush(res, "ButtonDisabledBorderBrush", "#334155");
            SetBrush(res, "ButtonDisabledFgBrush", "#94A3B8");

            // 行内 Diff 高亮
            SetBrush(res, "DiffDelBgBrush", "#4C1D24");
            SetBrush(res, "DiffDelFgBrush", "#FDA4AF");
            SetBrush(res, "DiffInsBgBrush", "#064E3B");
            SetBrush(res, "DiffInsFgBrush", "#6EE7B7");

            // 便利贴暗色纸张质感
            SetBrush(res, "StickyBgBrush", "#2B2618");
            SetBrush(res, "StickyLineBrush", "#3F3822");
            SetBrush(res, "StickyBorderBrush", "#78652B");
            SetBrush(res, "StickyFoldBrush", "#4A3F1F");
            SetBrush(res, "StickyTextBrush", "#FEF3C7");
        }
        else
        {
            SetBrush(res, "AccentBrandBrush", "#2563EB");
            SetBrush(res, "AppCanvasBrush", "#F8FAFC");
            SetBrush(res, "TopBarBrush", "#F8FAFC");
            SetBrush(res, "TopBarBorderBrush", "#E2E8F0");
            SetBrush(res, "FooterBarBrush", "#F1F5F9");

            SetBrush(res, "TextPrimaryBrush", "#1E293B");
            SetBrush(res, "TextSecondaryBrush", "#475569");
            SetBrush(res, "TextMutedBrush", "#94A3B8");

            // 输入区（冷蓝语义） vs 目标区（翠绿语义）清晰区分
            SetBrush(res, "SourceCardBgBrush", "#FFFFFF");
            SetBrush(res, "SourceCardBorderBrush", "#93C5FD");
            SetBrush(res, "SourceBadgeBgBrush", "#DBEAFE");
            SetBrush(res, "SourceBadgeFgBrush", "#1D4ED8");
            SetBrush(res, "SourceComboBgBrush", "#EFF6FF");

            SetBrush(res, "TargetCardBgBrush", "#F4FBF7");
            SetBrush(res, "TargetCardBorderBrush", "#6EE7B7");
            SetBrush(res, "TargetBadgeBgBrush", "#D1FAE5");
            SetBrush(res, "TargetBadgeFgBrush", "#047857");
            SetBrush(res, "TargetComboBgBrush", "#ECFDF5");

            SetBrush(res, "SurfaceCardBrush", "#F8FAFC");
            SetBrush(res, "SurfaceSubtleBrush", "#F1F5F9");
            SetBrush(res, "SurfaceElevatedBrush", "#FFFFFF");
            SetBrush(res, "BorderLightBrush", "#E2E8F0");
            SetBrush(res, "BorderStrongBrush", "#CBD5E1");
            SetBrush(res, "DrawerBgBrush", "#FFFFFF");
            SetBrush(res, "InputBgBrush", "#FFFFFF");
            SetBrush(res, "InputBorderBrush", "#E2E8F0");

            // 警告横幅与语义徽章
            SetBrush(res, "WarningBannerBgBrush", "#FEF3C7");
            SetBrush(res, "WarningBannerBorderBrush", "#FCD34D");
            SetBrush(res, "WarningBannerFgBrush", "#B45309");
            SetBrush(res, "AccentBadgeBgBrush", "#E0E7FF");
            SetBrush(res, "AccentBadgeFgBrush", "#4338CA");
            SetBrush(res, "AccentHighlightFgBrush", "#4F46E5");
            SetBrush(res, "AccentBannerBgBrush", "#EEF2FF");
            SetBrush(res, "AccentBannerBorderBrush", "#C7D2FE");
            SetBrush(res, "SuccessBadgeBgBrush", "#D1FAE5");
            SetBrush(res, "SuccessBadgeFgBrush", "#065F46");
            SetBrush(res, "DictBadgeBgBrush", "#CCFBF1");
            SetBrush(res, "DictBadgeFgBrush", "#0D9488");
            SetBrush(res, "DictWordBgBrush", "#F0FDFA");
            SetBrush(res, "DictWordFgBrush", "#0F766E");

            // 错误反馈与禁用按钮
            SetBrush(res, "ErrorTextBrush", "#B42318");
            SetBrush(res, "ButtonDisabledBgBrush", "#E2E8F0");
            SetBrush(res, "ButtonDisabledBorderBrush", "#CBD5E1");
            SetBrush(res, "ButtonDisabledFgBrush", "#475569");

            // 行内 Diff 高亮
            SetBrush(res, "DiffDelBgBrush", "#FFE4E6");
            SetBrush(res, "DiffDelFgBrush", "#BE123C");
            SetBrush(res, "DiffInsBgBrush", "#D1FAE5");
            SetBrush(res, "DiffInsFgBrush", "#047857");

            // 便利贴经典横线便签纸质感
            SetBrush(res, "StickyBgBrush", "#FFFBEB");
            SetBrush(res, "StickyLineBrush", "#FDE68A");
            SetBrush(res, "StickyBorderBrush", "#F59E0B");
            SetBrush(res, "StickyFoldBrush", "#FDE68A");
            SetBrush(res, "StickyTextBrush", "#451A03");
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        res[key] = new SolidColorBrush(color);
    }
}
