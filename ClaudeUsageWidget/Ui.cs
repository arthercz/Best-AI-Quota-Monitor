using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace ClaudeUsageWidgetProvider;

// Presentation only. Never change process culture, Git output, account IDs or history keys.
internal sealed class Ui : INotifyPropertyChanged
{
    internal static Ui Current { get; } = new();
    public bool IsEnglish { get; private set; }
    internal static bool English => Current.IsEnglish;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal static event Action? Changed;

    internal static bool UseEnglish(string? saved, CultureInfo windows) => saved switch
    {
        "en" => true,
        "zh" => false,
        _ => windows.TwoLetterISOLanguageName != "zh"
    };

    internal static void Toggle() => SetEnglish(!English);

    internal static void SetEnglish(bool english)
    {
        if (English == english) return;
        Current.IsEnglish = english;
        Current.PropertyChanged?.Invoke(Current, new PropertyChangedEventArgs(nameof(IsEnglish)));
        Changed?.Invoke();
    }

    internal static string Pick(string zh, string en) => English ? en : zh;

    // Clients and Git parsers retain their original status strings. Translate only at
    // the view boundary, including results already cached when the language changes.
    internal static string? Status(string? value)
    {
        if (!English) return value switch
        {
            "No credentials found" => "未找到登录信息",
            "No usage data available" => "暂无额度数据",
            "Token expired and refresh failed" => "登录已过期，刷新失败",
            "CLI account changed — restart the widget to load the new account" => "命令行账号已切换，请重启组件",
            "Invalid credentials — re-login with Claude CLI" => "请重新登录 Claude CLI",
            "Invalid credentials — re-login with Codex CLI" => "请重新登录 Codex CLI",
            _ => value
        };
        return value switch
        {
            "远端未核对" => "Not checked",
            "已同步" => "In sync",
            "上游已移除" => "Upstream gone",
            "状态未知" => "Unknown",
            "尚无提交" => "No commits",
            "分离 HEAD" => "Detached HEAD",
            "未跟踪上游" => "No upstream",
            "远端不同" => "Different tips",
            "本地不可用" => "Unavailable",
            "缺少 gh" => "gh not installed",
            "分支已变化" => "Branch changed",
            "非 GitHub 源" => "Not GitHub",
            "核对失败" => "Check failed",
            "核对超时" or "检查超时" => "Timed out",
            "请检查仓库根目录或大小" => "Check repository root or size",
            "请检查 Git 安装" => "Check your Git installation",
            "请检查仓库与权限" => "Check the repository and access permissions",
            "刷新失败，稍后自动重试" => "Refresh failed. Retrying later.",
            "请求失败" => "Request failed",
            "请先登录" => "Sign in",
            "需重新登录" => "Sign in again",
            "请重启组件" => "Restart app",
            "权限不足" => "No access",
            "请求受限" => "Rate limited",
            "请求超时" => "Timed out",
            "网络异常" => "Offline",
            "无法读取 Codex 登录状态，请检查 CLI 登录" => "Check your Codex CLI sign-in.",
            "Codex 请求受限，稍后自动重试" or "Antigravity 请求受限，稍后自动重试" => "Rate limited. Retrying later.",
            "未找到 Antigravity 登录，请先登录 Antigravity" => "Sign in to Antigravity first.",
            "Antigravity 登录已过期，请在 Antigravity 中重新登录" => "Session expired. Sign in to Antigravity again.",
            "Antigravity 拒绝访问，请检查当前账户的额度权限" => "Antigravity denied access. Check quota permissions.",
            "Antigravity 额度查询失败，请检查 agy usage" => "Quota check failed. Try agy usage.",
            "未找到 Grok 登录，请运行 grok login" or "登录已失效，请运行 grok login" => "Run grok login to sign in.",
            "未找到 Kimi 登录，请运行 kimi login" or "登录已失效，请运行 kimi login" => "Run kimi login to sign in.",
            "Grok 登录账户已变更，请重启小组件" or "Kimi 登录账户已变更，请重启小组件" or "Antigravity 登录账户已变更，请重启小组件" => "Account changed. Restart the widget.",
            "Grok 暂时无法读取额度" or "Kimi 暂时无法读取额度" or "Antigravity 暂时无法读取额度" => "Usage temporarily unavailable.",
            "Grok 请求超时，请稍后重试" or "Kimi 请求超时，请稍后重试" or "Antigravity 请求超时，请稍后重试" => "Request timed out. Try again later.",
            "Grok 网络暂时不可用" or "Kimi 网络暂时不可用" or "Antigravity 网络暂时不可用" => "Network unavailable.",
            "Grok 服务暂时不可用" or "Kimi 服务暂时不可用" or "Antigravity 服务暂时不可用" => "Service unavailable.",
            "Grok 请求暂时失败" or "Kimi 请求暂时失败" or "Antigravity 请求暂时失败" => "Request failed. Try again later.",
            _ => value
        };
    }
}

// Localized XAML values update in place, so switching languages preserves focus and selections.
public sealed class TrExtension(string zh, string en) : MarkupExtension, IValueConverter
{
    public override object ProvideValue(IServiceProvider provider) => new Binding(nameof(Ui.IsEnglish))
    {
        Source = Ui.Current,
        Mode = BindingMode.OneWay,
        Converter = this
    }.ProvideValue(provider);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? en : zh;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
