using System.Reflection;

namespace LiteMind.Client.App;

/// <summary>客户端版本与版权信息的统一来源：运行时读取程序集版本，避免硬编码不同步。</summary>
internal static class AppInfo
{
    public const string Product = "弱机智能 LiteMind";
    public const string Author = "cyberzero";
    public const string License = "GPL-3.0";

    public static string Copyright => $"Copyright © 2026 {Author} · 依据 {License} 许可分发";

    private static readonly Lazy<string> _version = new(ReadVersion);

    /// <summary>程序集版本（例如 2026.12.10.3），优先取 InformationalVersion 并去掉源码后缀。</summary>
    public static string Version => _version.Value;

    /// <summary>带 v 前缀的展示文本。</summary>
    public static string VersionDisplay => "v" + Version;

    private static string ReadVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(attr?.InformationalVersion))
        {
            var v = attr.InformationalVersion;
            var plus = v.IndexOf('+');
            if (plus > 0)
            {
                v = v.Substring(0, plus);
            }
            return v;
        }
        return asm.GetName().Version?.ToString() ?? "0.0.0";
    }
}
