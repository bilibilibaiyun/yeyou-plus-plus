using System.Windows;
using System.Windows.Media;

namespace YeyouPlusPlus
{
    /// <summary>
    /// 主题管理：日间（浅灰顶栏 + 白色卡片 + 蓝色强调）/ 夜间（深灰底 + 浅色文字）。
    /// 通过替换 Application.Resources 里的 Theme.* 画刷实现，所有
    /// 界面均以 DynamicResource 引用，替换后即时刷新。
    /// </summary>
    public static class ThemeManager
    {
        private sealed class ThemeColor
        {
            public readonly string Key;
            public readonly string Light;
            public readonly string Dark;

            public ThemeColor(string key, string light, string dark)
            {
                Key = key;
                Light = light;
                Dark = dark;
            }
        }

        private static readonly ThemeColor[] ThemeColors =
        {
            new ThemeColor("Theme.WindowBg",     "#F6F7F9", "#202124"),
            new ThemeColor("Theme.SidebarBg",    "#FFFFFF", "#2B2C2F"),
            new ThemeColor("Theme.CardBg",       "#FFFFFF", "#2B2C2F"),
            new ThemeColor("Theme.Accent",       "#2F7BF5", "#4C8DF6"),
            new ThemeColor("Theme.AccentHover",  "#2A6FE0", "#5C9AF8"),
            new ThemeColor("Theme.TextPrimary",  "#2B2B2B", "#E6E7EA"),
            new ThemeColor("Theme.TextSecondary","#7A7F87", "#9AA0A8"),
            new ThemeColor("Theme.Border",       "#E3E6EA", "#3A3C42"),
            new ThemeColor("Theme.Hover",        "#E5E7EB", "#33353A"),
            new ThemeColor("Theme.Danger",       "#E5484D", "#FF6B6B"),
            new ThemeColor("Theme.TabBarBg",     "#F6F7F9", "#202124"),
            new ThemeColor("Theme.AddressBg",    "#EEF0F3", "#33353A"),
        };

        /// <summary>当前是否为夜间模式。</summary>
        public static bool IsDark { get; private set; }

        /// <summary>应用主题（dark=true 夜间，false 日间）。</summary>
        public static void Apply(bool dark)
        {
            IsDark = dark;
            var res = Application.Current.Resources;
            foreach (var tc in ThemeColors)
            {
                var color = (Color)ColorConverter.ConvertFromString(dark ? tc.Dark : tc.Light);
                res[tc.Key] = new SolidColorBrush(color);
            }
        }
    }
}
