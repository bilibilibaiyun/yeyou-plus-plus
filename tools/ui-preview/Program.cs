using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UiPreview
{
    /// <summary>
    /// Offscreen UI preview tool. Loads the real App.xaml resources and MainWindow.xaml
    /// (events / x:Class stripped, heavy custom controls replaced by placeholders),
    /// fills in sample dynamic content, and renders PNGs for several sizes / themes / views.
    /// No window is ever shown and no user data is touched.
    /// </summary>
    internal static class Program
    {
        private static string repoRoot;
        private static string outDir;
        private static FontFamily iconFont = new FontFamily("Segoe MDL2 Assets");

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                repoRoot = FindRepoRoot();
                outDir = Path.Combine(repoRoot, "tools", "ui-preview", "out");
                Directory.CreateDirectory(outDir);

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                LoadAppResources(app);
                if (args.Length > 0 && args[0] == "glyphs")
                {
                    return RenderGlyphProbe(app);
                }
                var palette = LoadPalette(Path.Combine(repoRoot, "cs", "src", "ThemeManager.cs"));
                string windowXaml = PrepareWindowXaml();
                var tips = LoadTips(Path.Combine(repoRoot, "cs", "src", "MainWindow.xaml.cs"));

                // Default sizes, or explicit ones like "UiPreview.exe 880x560 1400x900".
                var sizes = new List<Size>();
                foreach (var arg in args)
                {
                    var m = Regex.Match(arg, "^(\\d+)[xX](\\d+)$");
                    if (m.Success)
                    {
                        sizes.Add(new Size(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)));
                    }
                }
                if (sizes.Count == 0)
                {
                    sizes.Add(new Size(1180, 720));
                    sizes.Add(new Size(1920, 1080));
                    sizes.Add(new Size(960, 600));
                    sizes.Add(new Size(880, 560));
                    sizes.Add(new Size(1400, 900));
                }
                int count = 0;
                foreach (var theme in new[] { "light", "dark" })
                {
                    ApplyPalette(app, palette, theme);
                    foreach (var size in sizes)
                    {
                        foreach (var view in new[] { "home", "browser" })
                        {
                            var window = (Window)XamlReader.Parse(windowXaml);
                            Populate(window, view, theme, tips, size);
                            Layout(window, size, view);
                            var file = Path.Combine(outDir, view + "-" + (int)size.Width + "x" + (int)size.Height + "-" + theme + ".png");
                            Render(window, size, file);
                            count++;
                            Console.WriteLine("wrote " + file);
                        }
                    }
                }
                Console.WriteLine("done: " + count + " images");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
        }

        // ================= locate repo =================

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "cs", "src", "MainWindow.xaml")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new InvalidOperationException("repo root not found");
        }

        private static string FileUri(string relativePath)
        {
            var full = Path.Combine(repoRoot, relativePath);
            return new Uri(full, UriKind.Absolute).AbsoluteUri;
        }

        // ================= resources & palette =================

        private static void LoadAppResources(Application app)
        {
            var text = File.ReadAllText(Path.Combine(repoRoot, "cs", "src", "App.xaml"), Encoding.UTF8);
            int start = text.IndexOf("<Application.Resources>", StringComparison.Ordinal);
            int end = text.IndexOf("</Application.Resources>", StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                throw new InvalidOperationException("Application.Resources block not found");
            }
            string inner = text.Substring(start + "<Application.Resources>".Length, end - start - "<Application.Resources>".Length);
            var dict = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" + inner + "</ResourceDictionary>");
            foreach (var key in dict.Keys)
            {
                app.Resources[key] = dict[key];
            }
        }

        private static Dictionary<string, string[]> LoadPalette(string themeManagerPath)
        {
            var result = new Dictionary<string, string[]>();
            var text = File.ReadAllText(themeManagerPath, Encoding.UTF8);
            foreach (Match m in Regex.Matches(text, "new ThemeColor\\(\"([^\"]+)\",\\s*\"(#[0-9A-Fa-f]{6})\",\\s*\"(#[0-9A-Fa-f]{6})\"\\)"))
            {
                result[m.Groups[1].Value] = new[] { m.Groups[2].Value, m.Groups[3].Value };
            }
            if (result.Count == 0)
            {
                throw new InvalidOperationException("palette entries not found in ThemeManager.cs");
            }
            return result;
        }

        private static void ApplyPalette(Application app, Dictionary<string, string[]> palette, string theme)
        {
            int index = theme == "dark" ? 1 : 0;
            foreach (var pair in palette)
            {
                app.Resources[pair.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pair.Value[index]));
            }
        }

        // ================= main window xaml =================

        private static string PrepareWindowXaml()
        {
            var text = File.ReadAllText(Path.Combine(repoRoot, "cs", "src", "MainWindow.xaml"), Encoding.UTF8);

            // Strip code-behind coupling.
            text = Regex.Replace(text, "\\s+x:Class=\"[^\"]*\"", string.Empty);
            text = Regex.Replace(text, "\\s+WindowState=\"[^\"]*\"", string.Empty);
            text = Regex.Replace(text, "\\s+(Click|KeyDown|TextChanged|SelectionChanged|ValueChanged|MouseDoubleClick|MouseLeftButtonUp|Checked|Unchecked|SizeChanged)=\"[^\"]*\"", string.Empty);

            // Site-of-origin assets -> absolute file URIs (app icon, wallpaper).
            text = text.Replace("pack://siteoforigin:,,,/Assets/app-64.png", FileUri("assets/icon/app-64.png"));
            text = text.Replace("pack://siteoforigin:,,,/Assets/wallpaper/home-bg.jpg", FileUri("assets/wallpaper/home-bg.jpg"));

            // Heavy custom controls -> lightweight placeholders with the same names.
            text = Regex.Replace(text, "<local:BookmarkBar[^>]*/>",
                "<Border x:Name=\"BookmarkBar\" Grid.Row=\"2\" Visibility=\"Visible\" Height=\"30\" Background=\"{DynamicResource Theme.TabBarBg}\" BorderBrush=\"{DynamicResource Theme.Border}\" BorderThickness=\"0,0,0,1\">" +
                "<ScrollViewer HorizontalScrollBarVisibility=\"Hidden\" VerticalScrollBarVisibility=\"Disabled\" Padding=\"8,0\">" +
                "<StackPanel x:Name=\"ItemsPanel\" Orientation=\"Horizontal\" VerticalAlignment=\"Center\"/></ScrollViewer></Border>");
            text = Regex.Replace(text, "<local:VolumeBar[^>]*/>",
                "<Border x:Name=\"VolumeBar\" VerticalAlignment=\"Center\"><Slider Width=\"110\" Minimum=\"0\" Maximum=\"100\" Value=\"70\"/></Border>");
            text = Regex.Replace(text, "<local:PhoneBoxPanel[^>]*/>",
                "<Grid x:Name=\"PhoneBoxPanel\" Grid.Row=\"3\" Visibility=\"Collapsed\"/>");
            return text;
        }

        private static List<string> LoadTips(string mainWindowCs)
        {
            // Extract the HomeTipChips array (the short home-page chip texts, same as the real app).
            var text = File.ReadAllText(mainWindowCs, Encoding.UTF8);
            var block = Regex.Match(text, "HomeTipChips\\s*=\\s*\\{([^}]*)\\}");
            var list = new List<string>();
            if (block.Success)
            {
                foreach (Match m in Regex.Matches(block.Groups[1].Value, "\"([^\"]+)\""))
                {
                    list.Add(m.Groups[1].Value);
                }
            }
            return list;
        }

        // ================= sample content =================

        private static T Find<T>(Window window, string name) where T : class
        {
            return window.FindName(name) as T;
        }

        private static object Res(Window window, string key)
        {
            return window.FindResource(key);
        }

        private static void Populate(Window window, string view, string theme, List<string> tips, Size size)
        {
            var toggle = Find<Button>(window, "ThemeToggleButton");
            toggle.Content = theme == "dark" ? "\uE706" : "\uE708";

            bool home = view == "home";
            Find<Grid>(window, "HomePanel").Visibility = home ? Visibility.Visible : Visibility.Collapsed;
            Find<Grid>(window, "BrowserView").Visibility = home ? Visibility.Collapsed : Visibility.Visible;
            Find<Border>(window, "BookmarkBar").Visibility = Visibility.Visible;
            // The wallpaper lives in the outer grid (spans content + status rows) and is home-view only.
            Find<Image>(window, "HomeWallpaper").Visibility = home ? Visibility.Visible : Visibility.Collapsed;

            AddTabs(window);
            AddBookmarks(window);
            AddTips(window, tips);
            AddQuickLinks(window);
            AddFakePage(window);

            var address = Find<TextBox>(window, "AddressBox");
            var addressHint = Find<TextBlock>(window, "AddressHint");
            address.Text = home ? string.Empty : "https://www.4399.com";
            addressHint.Visibility = home ? Visibility.Visible : Visibility.Collapsed;

            var shadowDot = Find<System.Windows.Shapes.Ellipse>(window, "ShadowDot");
            shadowDot.Visibility = Visibility.Visible;

            Find<TextBlock>(window, "StatusText").Text = home ? "\u5c31\u7eea" : "\u5df2\u5b8c\u6210";
            Find<TextBlock>(window, "FpsText").Text = "60 FPS";
            var tipsText = Find<TextBlock>(window, "TipsText");
            if (tips.Count > 1)
            {
                tipsText.Text = tips[1];
            }

            // Theme / sound buttons (shown to verify placement on the wallpaper).
            Find<Button>(window, "ThemeSwitchButton").Visibility = home ? Visibility.Visible : Visibility.Collapsed;
            var weather = Find<Border>(window, "HomeWeatherPanel");
            weather.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>(window, "WeatherCityText").Text = "\u6cc9\u5dde\u5e02";
            SetWeatherIcon(window, size.Width >= 1900 ? "rain" : (size.Width <= 1000 ? "snow" : "partly"));
            Find<TextBlock>(window, "WeatherTempText").Text = "20\u00b0C";

            ApplyStatusBarMode(window, home);
        }

        private static void ApplyStatusBarMode(Window window, bool home)
        {
            var bar = Find<Border>(window, "StatusBarBorder");
            var capsule = Find<Border>(window, "StatusCapsule");
            var status = Find<TextBlock>(window, "StatusText");
            if (home)
            {
                bar.Background = Brushes.Transparent;
                bar.BorderThickness = new Thickness(0);
                bar.Padding = new Thickness(10, 4, 10, 10);
                capsule.Background = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
                capsule.Padding = new Thickness(12, 4, 12, 4);
                capsule.HorizontalAlignment = HorizontalAlignment.Center;
                status.Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47));
                status.TextAlignment = TextAlignment.Center;
                Grid.SetColumn(capsule, 1);
                Find<TextBlock>(window, "TipsText").Visibility = Visibility.Collapsed;
                // Home view keeps the volume bar (over the wallpaper); the red FPS text is hidden.
                Find<StackPanel>(window, "StatusRightPanel").Visibility = Visibility.Visible;
                Find<TextBlock>(window, "FpsText").Visibility = Visibility.Collapsed;
            }
            else
            {
                bar.Background = (Brush)Res(window, "Theme.CardBg");
                bar.BorderThickness = new Thickness(0, 1, 0, 0);
                bar.Padding = new Thickness(10, 0, 10, 0);
                capsule.Background = Brushes.Transparent;
                capsule.Padding = new Thickness(0);
                capsule.HorizontalAlignment = HorizontalAlignment.Left;
                status.Foreground = (Brush)Res(window, "Theme.TextSecondary");
                status.TextAlignment = TextAlignment.Left;
                Grid.SetColumn(capsule, 0);
                Find<TextBlock>(window, "TipsText").Visibility = Visibility.Visible;
                Find<StackPanel>(window, "StatusRightPanel").Visibility = Visibility.Visible;
                Find<TextBlock>(window, "FpsText").Visibility = Visibility.Visible;
            }
        }

        /// <summary>Mirror of MainWindow.SetWeatherIcon (XAML-drawn cloud / rain / snow / thunder).</summary>
        private static void SetWeatherIcon(Window window, string kind)
        {
            bool clear = kind == "clear";
            Find<TextBlock>(window, "WeatherIconText").Visibility = clear ? Visibility.Visible : Visibility.Collapsed;
            Find<Viewbox>(window, "WeatherIconDrawing").Visibility = clear ? Visibility.Collapsed : Visibility.Visible;
            if (clear)
            {
                Find<TextBlock>(window, "WeatherIconText").Text = "\uE706";
                return;
            }
            Find<System.Windows.Shapes.Ellipse>(window, "WeatherSunDot").Visibility =
                kind == "partly" ? Visibility.Visible : Visibility.Collapsed;
            bool precipitation = kind == "rain" || kind == "snow" || kind == "thunder";
            var cloud = new GeometryGroup();
            cloud.Children.Add(new EllipseGeometry(new Point(9, 13.5), 4.5, 4.5));
            cloud.Children.Add(new EllipseGeometry(new Point(15, 11.5), 5.5, 5.5));
            cloud.Children.Add(new RectangleGeometry(new Rect(7, 12.5, 12, 6)));
            if (precipitation)
            {
                cloud.Transform = new TranslateTransform(0, -2);
            }
            var fill = new GeometryGroup();
            fill.Children.Add(cloud);
            var strokes = new GeometryGroup();
            switch (kind)
            {
                case "rain":
                    strokes.Children.Add(Line(9, 18.5, 8, 22));
                    strokes.Children.Add(Line(13.5, 18.5, 12.5, 22));
                    strokes.Children.Add(Line(18, 18.5, 17, 22));
                    break;
                case "snow":
                    fill.Children.Add(new EllipseGeometry(new Point(9, 20.5), 1.3, 1.3));
                    fill.Children.Add(new EllipseGeometry(new Point(13.5, 21.5), 1.3, 1.3));
                    fill.Children.Add(new EllipseGeometry(new Point(18, 20.5), 1.3, 1.3));
                    break;
                case "thunder":
                    var bolt = new StreamGeometry();
                    using (var ctx = bolt.Open())
                    {
                        ctx.BeginFigure(new Point(13.5, 16.5), true, true);
                        ctx.LineTo(new Point(10.5, 21), true, true);
                        ctx.LineTo(new Point(13, 21), true, true);
                        ctx.LineTo(new Point(12, 24), true, true);
                        ctx.LineTo(new Point(15.5, 19.5), true, true);
                        ctx.LineTo(new Point(13.2, 19.5), true, true);
                    }
                    fill.Children.Add(bolt);
                    break;
            }
            Find<System.Windows.Shapes.Path>(window, "WeatherIconFill").Data = fill;
            Find<System.Windows.Shapes.Path>(window, "WeatherIconStroke").Data = strokes;
        }

        private static StreamGeometry Line(double x1, double y1, double x2, double y2)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x1, y1), false, false);
                ctx.LineTo(new Point(x2, y2), true, false);
            }
            return g;
        }

        private static void AddTabs(Window window)
        {
            var strip = Find<StackPanel>(window, "TabStrip");
            var titles = new[] { "\u65b0\u6807\u7b7e\u9875", "4399 \u6e38\u620f", "\u54d4\u54e9\u54d4\u54e9" };
            for (int i = 0; i < titles.Length; i++)
            {
                var grid = new Grid { Width = 168 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var title = new TextBlock
                {
                    Text = titles[i],
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 0)
                };
                Grid.SetColumn(title, 0);
                grid.Children.Add(title);
                var close = new Button
                {
                    Style = (Style)Res(window, "TabCloseButton"),
                    Content = "\uE711",
                    FontFamily = iconFont
                };
                Grid.SetColumn(close, 1);
                grid.Children.Add(close);
                strip.Children.Add(new ToggleButton
                {
                    Style = (Style)Res(window, "TabButton"),
                    IsChecked = i == 0,
                    Content = grid,
                    Margin = new Thickness(0, 0, 2, 0)
                });
            }
        }

        private static void AddBookmarks(Window window)
        {
            var panel = Find<StackPanel>(window, "ItemsPanel");
            var items = new[]
            {
                new { Glyph = "\uE8B7", Text = "\u6e38\u620f\u5e38\u7528\u5de5\u5177", IsFolder = true },
                new { Glyph = "\uE774", Text = "4399 \u5c0f\u6e38\u620f", IsFolder = false },
                new { Glyph = "\uE774", Text = "7k7k", IsFolder = false },
                new { Glyph = "\uE774", Text = "\u6dd8\u6c38\u5c0f\u6e38\u620f", IsFolder = false },
                new { Glyph = "\uE774", Text = "www.bilibili.com", IsFolder = false },
                new { Glyph = "\uE8B7", Text = "\u9875\u6e38\u8d44\u6e90", IsFolder = true }
            };
            foreach (var item in items)
            {
                var stack = new StackPanel { Orientation = Orientation.Horizontal };
                UIElement icon;
                if (item.IsFolder)
                {
                    // Same XAML folder as BookmarkBar.CreateFolderIcon.
                    icon = new Viewbox
                    {
                        Width = 12,
                        Height = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new System.Windows.Shapes.Path
                        {
                            Data = Geometry.Parse("M1,2.5 L5.4,2.5 L6.8,4 L13,4 L13,11.5 L1,11.5 Z"),
                            Fill = (Brush)Res(window, "Theme.TextSecondary")
                        }
                    };
                }
                else
                {
                    icon = new TextBlock
                    {
                        Text = item.Glyph,
                        FontFamily = iconFont,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = (Brush)Res(window, "Theme.Accent")
                    };
                }
                stack.Children.Add(icon);
                stack.Children.Add(new TextBlock
                {
                    Text = item.Text,
                    FontSize = 12,
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)Res(window, "Theme.TextSecondary")
                });
                panel.Children.Add(new Button
                {
                    Style = (Style)Res(window, "BookmarkButton"),
                    Height = 24,
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(0, 0, 2, 0),
                    Content = stack
                });
            }
        }

        private static void AddTips(Window window, List<string> tips)
        {
            var panel = Find<WrapPanel>(window, "HomeTipPanel");
            int count = Math.Min(4, tips.Count);
            for (int i = 0; i < count; i++)
            {
                panel.Children.Add(new Border
                {
                    Style = (Style)Res(window, "TipChip"),
                    ToolTip = tips[i],
                    Child = new TextBlock
                    {
                        Text = tips[i],
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47))
                    }
                });
            }
        }

        private static void AddQuickLinks(Window window)
        {
            var panel = Find<StackPanel>(window, "QuickLinkPanel");
            var buttonStyle = (Style)Res(window, "QuickLinkButton");
            var blockStyle = (Style)Res(window, "QuickLinkIconBlock");
            var shadow = (System.Windows.Media.Effects.Effect)Res(window, "HomeTextShadow");
            var labels = new[] { "4399 \u6e38\u620f", "\u6dd8\u6c38\u5c0f\u6e38\u620f", "\u9875\u6e38\u5e73\u53f0" };
            foreach (var label in labels)
            {
                var block = new Border { Style = blockStyle };
                block.Child = new TextBlock
                {
                    Text = "\uE774",
                    FontFamily = iconFont,
                    FontSize = 24,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)Res(window, "Theme.Accent")
                };
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(block);
                stack.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 11,
                    Margin = new Thickness(0, 6, 0, 0),
                    MaxWidth = 76,
                    TextAlignment = TextAlignment.Center,
                    Foreground = Brushes.White,
                    Effect = shadow
                });
                panel.Children.Add(new Button { Style = buttonStyle, Content = stack });
            }
            var addBlock = new Border { Style = blockStyle };
            addBlock.Child = new TextBlock
            {
                Text = "\uE710",
                FontFamily = iconFont,
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47))
            };
            var addStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            addStack.Children.Add(addBlock);
            addStack.Children.Add(new TextBlock
            {
                Text = "\u6dfb\u52a0\u5feb\u6377\u65b9\u5f0f",
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = Brushes.White,
                Effect = shadow
            });
            panel.Children.Add(new Button { Style = buttonStyle, Content = addStack });
        }

        private static void AddFakePage(Window window)
        {
            var container = Find<Grid>(window, "BrowserContainer");
            var page = new Border { Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFA)) };
            page.Child = new TextBlock
            {
                Text = "[ web page area ]",
                FontSize = 20,
                Foreground = Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            container.Children.Add(page);
        }

        // ================= layout & render =================

        /// <summary>Renders one glyph to a 40x40 bitmap and returns its raw pixels (used to detect missing glyphs).</summary>
        private static byte[] RenderGlyphPixels(int code)
        {
            var tb = new TextBlock
            {
                Text = char.ConvertFromUtf32(code),
                FontFamily = iconFont,
                FontSize = 28,
                Foreground = Brushes.Black,
                Background = Brushes.White,
                Width = 40,
                Height = 40,
                TextAlignment = TextAlignment.Center
            };
            tb.Measure(new Size(40, 40));
            tb.Arrange(new Rect(0, 0, 40, 40));
            var rtb = new RenderTargetBitmap(40, 40, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(tb);
            var pixels = new byte[40 * 40 * 4];
            rtb.CopyPixels(pixels, 160, 0);
            return pixels;
        }

        /// <summary>Renders a table of candidate icon-font glyphs (with their code) to out/glyphs.png.</summary>
        private static int RenderGlyphProbe(Application app)
        {
            var codes = new[]
            {
                0xE774, 0xE721, 0xE710, 0xE711, 0xE706, 0xE708, 0xE72B, 0xE72A, 0xE72C, 0xE80F, 0xE8A3,
                0xE734, 0xE735, 0xE700, 0xE716, 0xE717, 0xE81C, 0xE896, 0xE74D, 0xE8E5, 0xE713, 0xE70F,
                0xE74F, 0xE767, 0xE7F4, 0xE8B7, 0xE838, 0xE8B8, 0xE8C8, 0xE76B, 0xE76A, 0xE8EA, 0xE839,
                0xE714, 0xE7A8, 0xE8B9, 0xE8BA, 0xE8C5, 0xE8C6, 0xE8CB, 0xE8CC, 0xE8D4, 0xE8D5, 0xE8E3, 0xE8E4,
                0xE9D4, 0xE9F9, 0xE768, 0xE769, 0xE76B, 0xE8A5, 0xE8A6, 0xE8B2, 0xE8B9, 0xE8C7, 0xE946, 0xE945, 0xE7C3, 0xE895, 0xE8A9, 0xE8AA, 0xE8D2, 0xE7F8, 0xE7F7, 0xE8C9
            };
            // Notdef reference: E9D4 is known to be missing on this machine (renders as an empty box).
            var reference = RenderGlyphPixels(0xE9D4);
            foreach (int code in codes)
            {
                var pixels = RenderGlyphPixels(code);
                bool same = true;
                for (int i = 0; i < pixels.Length && same; i++)
                {
                    if (pixels[i] != reference[i])
                    {
                        same = false;
                    }
                }
                Console.WriteLine("glyph " + code.ToString("X4") + (same ? " MISSING" : " ok"));
            }
            var wrap = new WrapPanel { Width = 900, Background = Brushes.White };
            foreach (int code in codes)
            {
                var cell = new StackPanel { Margin = new Thickness(14), Orientation = Orientation.Vertical };
                cell.Children.Add(new TextBlock
                {
                    Text = char.ConvertFromUtf32(code),
                    FontFamily = iconFont,
                    FontSize = 28,
                    Foreground = Brushes.Black
                });
                cell.Children.Add(new TextBlock { Text = code.ToString("X4"), FontSize = 10, Foreground = Brushes.Gray });
                wrap.Children.Add(cell);
            }
            // Second row: the folder / file candidates rendered at their real UI size (12px) next to sample text.
            var small = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 20, 14, 0) };
            foreach (int code in new[] { 0xE8B7, 0xE838, 0xE8B8, 0xE8E5, 0xE768, 0xE8A5, 0xE8B9, 0xE8B2, 0xE8C7, 0xE8C8, 0xE8C9 })
            {
                var cell = new StackPanel { Margin = new Thickness(14, 0, 14, 0), Orientation = Orientation.Horizontal };
                cell.Children.Add(new TextBlock
                {
                    Text = char.ConvertFromUtf32(code),
                    FontFamily = iconFont,
                    FontSize = 12,
                    Foreground = Brushes.Black,
                    VerticalAlignment = VerticalAlignment.Center
                });
                cell.Children.Add(new TextBlock
                {
                    Text = " " + code.ToString("X4"),
                    FontSize = 12,
                    Foreground = Brushes.Black,
                    VerticalAlignment = VerticalAlignment.Center
                });
                small.Children.Add(cell);
            }
            var panel = new StackPanel { Background = Brushes.White };
            panel.Children.Add(wrap);
            panel.Children.Add(small);
            panel.Measure(new Size(1000, 500));
            panel.Arrange(new Rect(0, 0, 1000, 500));
            panel.UpdateLayout();
            var rtb = new RenderTargetBitmap(1000, 500, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(panel);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            var file = Path.Combine(outDir, "glyphs.png");
            using (var stream = File.Create(file))
            {
                encoder.Save(stream);
            }
            Console.WriteLine("wrote " + file);
            return 0;
        }

        private static void Layout(Window window, Size size, string view)
        {
            // The window is never shown, so its template is not applied: the root grid fills the full size
            // and carries the window background for the render.
            var root = (Grid)window.Content;
            root.Background = window.Background;
            // The unshown Window applies no template, so lay out the root grid directly (logical parent stays the
            // window, keeping DynamicResource lookup alive through Application resources).
            root.Measure(size);
            root.Arrange(new Rect(0, 0, size.Width, size.Height));
            root.UpdateLayout();

            // Same rule as MainWindow.BrowserToolbar_SizeChanged (address pill = 45% of toolbar,
            // 280..760, never wider than the middle star column; star column is the fallback when < 280, min 120).
            var toolbar = Find<Border>(window, "BrowserToolbar");
            var left = Find<StackPanel>(window, "ToolbarLeftGroup");
            var right = Find<StackPanel>(window, "ToolbarRightGroup");
            double available = toolbar.ActualWidth - left.ActualWidth - right.ActualWidth - 26;
            double pill = toolbar.ActualWidth * 0.45;
            if (pill > available)
            {
                pill = available;
            }
            if (pill > 760)
            {
                pill = 760;
            }
            if (pill < 280)
            {
                pill = Math.Max(available, 120);
            }
            Find<Border>(window, "AddressPill").Width = Math.Round(pill);
            root.UpdateLayout();

            if (view == "home")
            {
                // Same rule as MainWindow.HomePanel_SizeChanged (search box center at 28% of the window height).
                var home = Find<Grid>(window, "HomePanel");
                var center = Find<StackPanel>(window, "HomeCenterPanel");
                var search = Find<Grid>(window, "HomeSearchPanel");
                double topBars = Find<Border>(window, "TabBarBorder").ActualHeight
                                + toolbar.ActualHeight + Find<Border>(window, "BookmarkBar").ActualHeight;
                double windowHeight = home.ActualHeight + topBars + Find<Border>(window, "StatusBarBorder").ActualHeight;
                double top = Math.Max(0, 0.28 * windowHeight - topBars - search.Height / 2);
                center.Margin = new Thickness(0, Math.Round(top), 0, 0);
                var tipsPanel = Find<WrapPanel>(window, "HomeTipPanel");
                tipsPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                tipsPanel.Width = Math.Min(tipsPanel.DesiredSize.Width, Math.Max(0, home.ActualWidth - 32));
                double width = Math.Min(560, Math.Round(home.ActualWidth * 0.56));
                if (width < 280)
                {
                    width = 280;
                }
                search.Width = width;
                home.UpdateLayout();
            }
        }

        private static void Render(Window window, Size size, string file)
        {
            var rtb = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render((Visual)window.Content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (var stream = File.Create(file))
            {
                encoder.Save(stream);
            }
        }
    }
}
