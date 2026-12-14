using System.Text.Json;

namespace LiteMind.Client.Core;

public sealed class ClientSettings
{
    public string ServerUrl { get; set; } = "http://192.168.3.201:7801";
    public string ClientToken { get; set; } = "";
    public string ClientName { get; set; } = Environment.MachineName;
    public string Username { get; set; } = "";

    /// <summary>登录服务端账号后获得的会话令牌，用于调用需鉴权的客户端接口。空表示未认证。</summary>
    public string SessionToken { get; set; } = "";

    /// <summary>上一次成功认证的用户名，供登录窗预填。</summary>
    public string AuthUsername { get; set; } = "";

    /// <summary>是否进入单机模式：为 true 时启动不连接服务器，项目全部走本地项目库，
    /// 可独立录制/保存/手工执行选中项目。点“连接服务器”会重置为 false。</summary>
    public bool OfflineMode { get; set; } = false;

    /// <summary>定位模式总开关：默认 false = 高精度定位，严格按录制/校准坐标点击，不做找图校正；
    /// 为 true 时开启找图定位，点击/拖动前用录制参考模板在目标附近搜索真实按钮位置校正落点。
    /// 注意：手动校准过坐标的节点（findImage=false）即使总开关开启也仍按精确坐标执行。</summary>
    public bool FindImagePositioning { get; set; } = false;

    /// <summary>自动接受远程任务：默认 false = 收到服务器下发任务时弹窗等待手动确认；
    /// 为 true 时弹窗显示 10 秒倒计时，倒计时结束自动按服务器项目数据开始执行，倒计时内可点「忽略」或按 Esc 取消。</summary>
    public bool AutoAcceptTasks { get; set; } = false;

    /// <summary>高精度任务：默认关闭。开启后任何卡片执行异常都会暂停任务并弹窗，
    /// 由人工选择继续（重试当前卡片）或退出；不自动跳过异常。</summary>
    public bool HighPrecisionTask { get; set; } = false;

    /// <summary>全局快捷键配置：录制启停、停止执行、步进、录制中插入人工卡片等，可在快捷键设置页自定义。</summary>
    public ShortcutSettings Shortcuts { get; set; } = new();

    /// <summary>上次关闭或拖动结束时的窗口左上角 X（屏幕像素）；为 null 表示没有记录，启动时居中显示。</summary>
    public int? WindowLeft { get; set; }
    /// <summary>上次关闭或拖动结束时的窗口左上角 Y（屏幕像素）；为 null 表示没有记录，启动时居中显示。</summary>
    public int? WindowTop { get; set; }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LiteMind",
        "settings.json");

    public static ClientSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new ClientSettings();
            }
            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<ClientSettings>(json) ?? new ClientSettings();
            settings.Shortcuts ??= new ShortcutSettings();
            settings.Shortcuts.Normalize();
            return settings;
        }
        catch
        {
            return new ClientSettings();
        }
    }

    public static void Save(ClientSettings settings)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Options));
    }
}
