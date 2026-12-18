using System.Windows;

namespace YeyouPlusPlus
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // 启动时按保存的设置应用日 / 夜主题（网页空白问题的真正原因早已通过把标签渲染
            // 推迟到窗口加载之后解决，这里不再需要禁用）。需在 StartupUri 创建主窗口之前执行，
            // 保证标签栏日 / 夜图标与实际主题一致。
            ThemeManager.Apply(AppSettingsStore.Current.IsDarkMode);
        }
    }
}
