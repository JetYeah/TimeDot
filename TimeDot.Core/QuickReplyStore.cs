using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeDot.Core;

/// <summary>一条快捷回复短语(点击即复制到剪贴板)。</summary>
public sealed class QuickReply
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public string Created { get; set; } = "";
}

/// <summary>
/// 快捷回复仓库:独立于工时记录,存于 DataDir/quickreplies.json。
/// 量级小(几十条),直接整文件同步读写,不需要 JSONL 追加与防抖。
/// </summary>
public sealed class QuickReplyStore
{
    private readonly string _path;
    private readonly List<QuickReply> _items = new();
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public QuickReplyStore(string? dataDir = null)
    {
        _path = Path.Combine(dataDir ?? RecordStore.DefaultDataDir, "quickreplies.json");
        Load();
    }

    public IReadOnlyList<QuickReply> Items { get { lock (_lock) return _items.ToList(); } }

    /// <summary>追加一条(去空白;全量去重:同文已存在时返回 null 不重复入库)。</summary>
    public QuickReply? Add(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        lock (_lock)
        {
            if (_items.Any(x => x.Text == text)) return null;
            var q = new QuickReply { Text = text, Created = DateTime.Now.ToString("o") };
            _items.Insert(0, q); // 新的在前
            Save();
            return q;
        }
    }

    /// <summary>按 Id 删除;不存在返回 false。</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            var q = _items.FirstOrDefault(x => x.Id == id);
            if (q == null) return false;
            _items.Remove(q);
            Save();
            return true;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var list = JsonSerializer.Deserialize<List<QuickReply>>(File.ReadAllText(_path), JsonOpts);
            if (list == null) return;
            _items.AddRange(list.Where(x => !string.IsNullOrWhiteSpace(x.Text)));
        }
        catch
        {
            // 文件损坏时静默从空开始,不阻断启动(下次保存会覆盖坏文件)
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_items, JsonOpts));
        }
        catch
        {
            // 只读目录等场景写不进不影响内存态
        }
    }
}
