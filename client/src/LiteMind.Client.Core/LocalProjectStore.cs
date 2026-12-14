using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteMind.Client.Core;

/// <summary>单机本地项目库：每个项目一个 JSON 文件，存放在 %AppData%\LiteMind\projects\。
/// 序列化选项与服务端保持一致（camelCase + 忽略大小写 + 忽略 null），因此服务器导出的项目文件
/// 可直接放入此目录在单机模式下运行，反之本地项目文件也与服务端格式兼容。</summary>
public static class LocalProjectStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    /// <summary>本地项目库目录。</summary>
    public static string FolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LiteMind", "projects");

    private static string FilePathOf(string id) => Path.Combine(FolderPath, id + ".json");

    /// <summary>
    /// 项目 Id 只允许字母、数字、下划线与短横线：服务器下发 / 导入的 Id 若含
    /// 路径分隔符或 ..，会被拼成库目录之外的路径，导致读写错位置甚至删除任意文件。
    /// </summary>
    private static bool IsValidId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128)
        {
            return false;
        }
        foreach (var c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>列出全部本地项目，按更新时间倒序。损坏文件自动跳过。</summary>
    public static List<ProjectDoc> List()
    {
        var list = new List<ProjectDoc>();
        if (!Directory.Exists(FolderPath))
        {
            return list;
        }
        foreach (var file in Directory.EnumerateFiles(FolderPath, "*.json"))
        {
            ProjectDoc? doc = null;
            try
            {
                doc = JsonSerializer.Deserialize<ProjectDoc>(File.ReadAllText(file), Options);
            }
            catch
            {
                // 损坏文件跳过，不影响其它项目。
            }
            if (doc != null && !string.IsNullOrWhiteSpace(doc.Name))
            {
                if (string.IsNullOrEmpty(doc.Id))
                {
                    doc.Id = Path.GetFileNameWithoutExtension(file);
                }
                list.Add(doc);
            }
        }
        return list.OrderByDescending(p => p.UpdatedAt).ToList();
    }

    /// <summary>读取单个本地项目；不存在或损坏返回 null。</summary>
    public static ProjectDoc? Get(string id)
    {
        if (!IsValidId(id))
        {
            return null;
        }
        var file = FilePathOf(id);
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<ProjectDoc>(File.ReadAllText(file), Options);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>保存（新增或覆盖）一个本地项目，自动写入/更新 Id 与时间戳。
    /// touchTimestamp=false 用于从服务器同步：保留服务器的更新时间，避免覆盖比较失效。</summary>
    public static void Save(ProjectDoc project, bool touchTimestamp = true)
    {
        if (!IsValidId(project.Id))
        {
            // 非法 Id（含路径字符）不落盘到奇怪位置，直接换成新生成的 Id。
            project.Id = Guid.NewGuid().ToString("N");
        }
        var now = DateTimeOffset.Now;
        if (project.CreatedAt == default)
        {
            project.CreatedAt = now;
        }
        if (touchTimestamp)
        {
            project.UpdatedAt = now;
        }
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(FilePathOf(project.Id), JsonSerializer.Serialize(project, Options));
    }

    /// <summary>删除所有「来自服务器」的本地副本（Uploaded=true）。这些项目只在运行期缓存，
    /// 下次连接服务器时重新拉取，因此启动时清掉上次运行落盘的副本。</summary>
    public static int PurgeSynced()
    {
        var removed = 0;
        try
        {
            foreach (var project in List().Where(p => p.Uploaded))
            {
                if (Delete(project.Id))
                {
                    removed++;
                }
            }
        }
        catch
        {
            // 清理失败不影响启动，下次再清。
        }
        return removed;
    }

    /// <summary>删除本地项目文件。返回是否实际删除。</summary>
    public static bool Delete(string id)
    {
        if (!IsValidId(id))
        {
            return false;
        }
        var file = FilePathOf(id);
        if (!File.Exists(file))
        {
            return false;
        }
        try
        {
            File.Delete(file);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
