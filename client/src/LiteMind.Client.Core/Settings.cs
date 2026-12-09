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
            return JsonSerializer.Deserialize<ClientSettings>(json) ?? new ClientSettings();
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
