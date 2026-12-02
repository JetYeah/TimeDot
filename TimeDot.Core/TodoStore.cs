using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeDot.Core;

/// <summary>一条待办事项。BlockedBy 为前置依赖(NextTodo 思想:A 完成后才能做本条)。</summary>
public sealed class TodoItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public string Created { get; set; } = "";
    public string? DoneAt { get; set; }
    /// <summary>前置待办的 Id 列表:全部完成后本条才"可做";不存在的前置(已删)视为通过。</summary>
    public List<string> BlockedBy { get; set; } = new();
    /// <summary>截止时间(本地 ISO 字符串);null=未设置——不着色、不提醒。</summary>
    public string? Due { get; set; }
    /// <summary>相关人员姓名列表(自由文本,展示为 @,参与搜索)。</summary>
    public List<string> People { get; set; } = new();
    /// <summary>短语标签(可多选/自填,去空白去重,参与搜索);老数据无此字段加载为空列表。
    /// 常驻快捷芯片另存 AppConfig.TodoTagHistory(用过的自动常驻)。</summary>
    public List<string> Tags { get; set; } = new();
    /// <summary>关闭前三选一的归属分类:运维/运营/开发;重开后保留作历史,再关闭可重选。</summary>
    public string? CloseTag { get; set; }
    /// <summary>已完成条目可被批量隐藏:常规视图不再显示,批量模式里可恢复。</summary>
    public bool Hidden { get; set; }
    /// <summary>到期提醒已弹过的时刻(防重复弹窗);修改截止时间后重置,允许再次提醒。</summary>
    public string? RemindedAt { get; set; }
}

/// <summary>删除快照:撤销删除时恢复条目本体与双向依赖(谁被我挡过)。</summary>
public sealed record TodoRemovalSnapshot(TodoItem Item, List<string> WasBlockedBy);

/// <summary>
/// 待办仓库:独立于工时记录,存于 DataDir/todos.json。
/// 与快捷回复同套路:量级小,整文件同步读写。
/// 先后关系(NextTodo):事项间可设前置依赖组成有向无环图——
/// 前置未全完成的为"等待中",全部完成后自动变"可做";成环拒绝;删除连带拆线。
/// </summary>
public sealed class TodoStore
{
    private readonly string _path;
    private readonly List<TodoItem> _items = new();
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public TodoStore(string? dataDir = null)
    {
        _path = Path.Combine(dataDir ?? RecordStore.DefaultDataDir, "todos.json");
        Load();
    }

    /// <summary>展示排序:未完成在前(可做在前、等待中在后,均新的在前),已完成置尾(最近完成在前)——
    /// 打开面板先看到"接下来能做的事"(NextTodo 的"接下来"视图)。已隐藏条目不参与常规视图。</summary>
    public IReadOnlyList<TodoItem> Items
    {
        get
        {
            lock (_lock)
            {
                var visible = _items.Where(t => !t.Hidden).ToList();
                var open = visible.Where(t => !t.Done).ToList();
                var ready = open.Where(t => IsReady(t, _items))
                                .OrderByDescending(t => t.Created ?? "");
                var waiting = open.Where(t => !IsReady(t, _items))
                                  .OrderByDescending(t => t.Created ?? "");
                var done = visible.Where(t => t.Done)
                                  .OrderByDescending(t => t.DoneAt ?? "");
                return ready.Concat(waiting).Concat(done).ToList();
            }
        }
    }

    /// <summary>已隐藏条目(最近完成在前):仅批量模式展示,供恢复隐藏。</summary>
    public IReadOnlyList<TodoItem> HiddenItems
    {
        get { lock (_lock) return _items.Where(t => t.Hidden).OrderByDescending(t => t.DoneAt ?? "").ToList(); }
    }

    /// <summary>未完成的原始条目(不排序,供批量状态计算)。</summary>
    public IReadOnlyList<TodoItem> RawItems
    {
        get { lock (_lock) return _items.ToList(); }
    }

    // ---------- 依赖(先后关系) ----------

    /// <summary>可做 = 未完成且所有前置都已完成(不存在的前置视为已通过)。</summary>
    public static bool IsReady(TodoItem t, IReadOnlyList<TodoItem> all)
    {
        if (t.Done) return false;
        if (t.BlockedBy.Count == 0) return true;
        var map = all.ToDictionary(x => x.Id);
        return t.BlockedBy.All(b => !map.TryGetValue(b, out var p) || p.Done);
    }

    /// <summary>未完成前置数(等待提示"等待 N 项前置")。</summary>
    public static int OpenBlockers(TodoItem t, IReadOnlyList<TodoItem> all)
    {
        if (t.Done) return 0;
        var map = all.ToDictionary(x => x.Id);
        return t.BlockedBy.Count(b => map.TryGetValue(b, out var p) && !p.Done);
    }

    /// <summary>未完成前置的文本列表(等待条目展示"在等谁",顺序与 BlockedBy 一致)。</summary>
    public static List<string> OpenBlockerTexts(TodoItem t, IReadOnlyList<TodoItem> all)
    {
        var map = all.ToDictionary(x => x.Id);
        return t.BlockedBy.Where(b => map.TryGetValue(b, out var p) && !p.Done)
                          .Select(b => map[b].Text)
                          .ToList();
    }

    /// <summary>完成 blocker 后能解锁几项:被它挡住、且其余前置也已全部通过的未完成项数。
    /// 已完成的 blocker 挡不了任何人,一律返回 0(不显示"解锁 N")。</summary>
    public static int UnlockCount(string blockerId, IReadOnlyList<TodoItem> all)
    {
        var map = all.ToDictionary(x => x.Id);
        if (map.TryGetValue(blockerId, out var self) && self.Done) return 0;
        return all.Count(x => !x.Done
                               && x.BlockedBy.Contains(blockerId)
                               && x.BlockedBy.Where(b => b != blockerId)
                                             .All(b => !map.TryGetValue(b, out var p) || p.Done));
    }

    /// <summary>加一条依赖:blocker 是 dependent 的前置(blocker 完成后才能做 dependent)。
    /// 成环或指向自身返回 false;已存在则幂等返回 true。</summary>
    public bool SetDependency(string blockerId, string dependentId)
    {
        lock (_lock)
        {
            if (blockerId == dependentId) return false;
            var blocker = _items.FirstOrDefault(x => x.Id == blockerId);
            var dependent = _items.FirstOrDefault(x => x.Id == dependentId);
            if (blocker == null || dependent == null) return false;
            if (dependent.BlockedBy.Contains(blockerId)) return true; // 幂等

            // 环检测:从 blocker 沿其 BlockedBy 向上走,若能到达 dependent,加这条边就成环
            var seen = new HashSet<string>();
            var stack = new Stack<string>(blocker.BlockedBy);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == dependentId) return false; // 成环
                if (!seen.Add(cur)) continue;
                if (_items.FirstOrDefault(x => x.Id == cur) is { } p)
                    foreach (var up in p.BlockedBy) stack.Push(up);
            }

            dependent.BlockedBy.Add(blockerId);
            Save();
            return true;
        }
    }

    /// <summary>拆除依赖:不再是 dependent 的前置。不存在返回 false(幂等安全)。</summary>
    public bool ClearDependency(string blockerId, string dependentId)
    {
        lock (_lock)
        {
            var dependent = _items.FirstOrDefault(x => x.Id == dependentId);
            if (dependent == null) return false;
            var ok = dependent.BlockedBy.Remove(blockerId);
            if (ok) Save();
            return ok;
        }
    }

    // ---------- 增删改 ----------

    /// <summary>添加一条待办(去空白,空文本不入库)。</summary>
    public TodoItem? Add(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        lock (_lock)
        {
            var t = new TodoItem { Text = text, Created = DateTime.Now.ToString("o") };
            _items.Add(t);
            Save();
            return t;
        }
    }

    /// <summary>批量添加(多行粘贴拆条:一段话一次入库)。返回成功添加的条数。</summary>
    public int AddMany(IEnumerable<string> lines)
    {
        var added = 0;
        lock (_lock)
        {
            foreach (var raw in lines)
            {
                var text = raw.Trim();
                if (text.Length == 0) continue;
                _items.Add(new TodoItem { Text = text, Created = DateTime.Now.ToString("o") });
                added++;
            }
            if (added > 0) Save();
        }
        return added;
    }

    /// <summary>翻转完成状态(完成记时间,重新打开清空时间)。
    /// 等待中的项也允许直接完成(NextTodo 跳步:现实里常有;重开后其后续自动回到等待中)。
    /// 带分类的关闭走 Close();本方法保留给"重新打开"与数据层通用翻转。</summary>
    public bool Toggle(string id)
    {
        lock (_lock)
        {
            var t = _items.FirstOrDefault(x => x.Id == id);
            if (t == null) return false;
            t.Done = !t.Done;
            t.DoneAt = t.Done ? DateTime.Now.ToString("o") : null;
            Save();
            return true;
        }
    }

    // ---------- 截止时间 / 人员 / 关闭分类 / 隐藏 / 提醒 ----------

    /// <summary>关闭前必选的三个归属分类。</summary>
    public static readonly string[] CloseTags = { "运维", "运营", "开发" };

    /// <summary>带分类关闭:分类必须是三选一,否则拒绝(保证每条已关闭待办都有归属)。</summary>
    public bool Close(string id, string tag)
    {
        if (!CloseTags.Contains(tag)) return false;
        lock (_lock)
        {
            var t = _items.FirstOrDefault(x => x.Id == id);
            if (t == null) return false;
            t.Done = true;
            t.DoneAt = DateTime.Now.ToString("o");
            t.CloseTag = tag;
            Save();
            return true;
        }
    }

    /// <summary>重新编辑待办:内容/截止时间/相关人员/标签。空内容拒绝;
    /// 截止时间变化时重置提醒状态(新时间允许再弹一次);人员/标签去空白去重。</summary>
    public bool Update(string id, string text, string? due, IEnumerable<string>? people,
        IEnumerable<string>? tags = null)
    {
        text = text.Trim();
        if (text.Length == 0) return false;
        lock (_lock)
        {
            var t = _items.FirstOrDefault(x => x.Id == id);
            if (t == null) return false;
            if ((t.Due ?? "") != (due ?? "")) t.RemindedAt = null;
            t.Text = text;
            t.Due = due;
            t.People = (people ?? Enumerable.Empty<string>())
                .Select(p => p.Trim()).Where(p => p.Length > 0).Distinct().ToList();
            // tags=null 表示不动标签(老调用点兼容);传列表(含空)=整体替换
            if (tags != null)
                t.Tags = tags.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
            Save();
            return true;
        }
    }

    /// <summary>批量隐藏/恢复:只允许隐藏已完成条目(未完成必须保持可见);恢复无限制。
    /// 返回实际变更条数(幂等:重复隐藏/恢复不计)。</summary>
    public int SetHidden(IEnumerable<string> ids, bool hidden)
    {
        lock (_lock)
        {
            var set = ids.ToHashSet();
            var n = 0;
            foreach (var t in _items.Where(t => set.Contains(t.Id)))
            {
                if (hidden && !t.Done) continue;
                if (t.Hidden == hidden) continue;
                t.Hidden = hidden;
                n++;
            }
            if (n > 0) Save();
            return n;
        }
    }

    // ---------- 周报汇总 ----------

    /// <summary>一周之始(周一):周日归入前一周,与待办"当周"筛选同口径。</summary>
    public static DateTime WeekStart(DateTime day)
        => day.Date.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>[start, end) 内完成的条目(含已隐藏:隐藏只影响列表可见性,不抹历史);
    /// 老数据 Done 但无 DoneAt 时回退 Created。按完成时刻升序(周报汇总用)。</summary>
    public IReadOnlyList<TodoItem> CompletedInRange(DateTime start, DateTime end)
    {
        lock (_lock)
        {
            return _items.Where(t => t.Done)
                .Select(t => (Item: t, At: DateTime.TryParse(t.DoneAt ?? t.Created,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var dt) ? dt : (DateTime?)null))
                .Where(x => x.At != null && x.At >= start && x.At < end)
                .OrderBy(x => x.At)
                .Select(x => x.Item)
                .ToList();
        }
    }

    // ---------- 完成历史热力图 ----------

    /// <summary>完成历史按日聚合(含已隐藏:隐藏只影响列表可见性,不抹历史);
    /// 值为当日完成文本列表(供热力格悬停明细)。老数据 Done 但无 DoneAt 时回退 Created 日期。</summary>
    public Dictionary<DateTime, List<string>> DoneHistoryByDay()
    {
        lock (_lock)
        {
            var map = new Dictionary<DateTime, List<string>>();
            foreach (var t in _items.Where(t => t.Done))
            {
                if (!DateTime.TryParse(t.DoneAt ?? t.Created, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var dt)) continue;
                if (!map.TryGetValue(dt.Date, out var list)) map[dt.Date] = list = new List<string>();
                list.Add(t.Text);
            }
            return map;
        }
    }

    /// <summary>热力图统计:累计完成 / 峰值单日 / 活跃天数 / 当前连续 / 最长连续(天)。
    /// 当前连续允许"今天还没完成":今天为 0 时从昨天往回数,断档即止。</summary>
    public static (int Total, int Peak, int ActiveDays, int CurrentStreak, int LongestStreak) HeatStats(
        IReadOnlyDictionary<DateTime, List<string>> byDay, DateTime today)
    {
        var total = byDay.Values.Sum(v => v.Count);
        var peak = byDay.Count == 0 ? 0 : byDay.Values.Max(v => v.Count);
        var cur = 0;
        var d = byDay.ContainsKey(today) ? today : today.AddDays(-1);
        while (byDay.ContainsKey(d)) { cur++; d = d.AddDays(-1); }
        var longest = 0; var run = 0; var prev = DateTime.MinValue;
        foreach (var day in byDay.Keys.OrderBy(x => x))
        {
            run = day == prev.AddDays(1) ? run + 1 : 1;
            if (run > longest) longest = run;
            prev = day;
        }
        return (total, peak, byDay.Count, cur, longest);
    }

    /// <summary>宽松解析用户输入的截止时间:支持 18:00(今天)/今天|明天|后天 18:00/
    /// 12-05 18:00/2026-12-05 18:00/仅日期(默认当天 23:59)。非法返回 false。</summary>
    public static bool TryParseDue(string? input, DateTime now, out DateTime due)
    {
        due = default;
        var s = (input ?? "").Trim().Replace('/', '-').Replace('：', ':');
        if (s.Length == 0) return false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var styles = System.Globalization.DateTimeStyles.None;
        // 相对日词头:今天/明天/后天 + 时刻
        var dayOffset = 0;
        var hasDayWord = false;
        foreach (var (word, off) in new[] { ("今天", 0), ("明天", 1), ("后天", 2) })
            if (s.StartsWith(word)) { dayOffset = off; hasDayWord = true; s = s[word.Length..].Trim(); break; }
        if (hasDayWord)
        {
            if (!DateTime.TryParseExact(s, new[] { "H:mm", "H:mm:ss", "HH:mm" }, inv, styles, out var tm)) return false;
            due = now.Date.AddDays(dayOffset).AddHours(tm.Hour).AddMinutes(tm.Minute).AddSeconds(tm.Second);
            return true;
        }
        // 纯时刻=今天
        if (DateTime.TryParseExact(s, new[] { "H:mm", "H:mm:ss" }, inv, styles, out var t0))
        { due = now.Date.AddHours(t0.Hour).AddMinutes(t0.Minute).AddSeconds(t0.Second); return true; }
        // 完整日期时间 / 月日时间(当年)
        if (DateTime.TryParseExact(s, new[] { "yyyy-M-d H:mm", "yyyy-M-dTH:mm", "yyyy-M-d H:mm:ss", "M-d H:mm", "M-d H:mm:ss" },
                inv, styles, out var t1))
        { due = t1; return true; }
        // 仅日期:默认当天收尾 23:59
        if (DateTime.TryParseExact(s, new[] { "yyyy-M-d", "M-d" }, inv, styles, out var t2))
        { due = t2.Date.AddHours(23).AddMinutes(59); return true; }
        return false;
    }

    /// <summary>截止时间色阶:0=无截止(不着色),1=宽裕(&gt;24h),2=临近(≤24h),3=已逾期。
    /// 已完成条目一律 0(完成即解除紧迫感,UI 置灰)。</summary>
    public static int DueLevel(TodoItem t, DateTime now)
    {
        if (t.Done || !DateTime.TryParse(t.Due, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var due)) return 0;
        if (now > due) return 3;
        return (due - now).TotalHours <= 24 ? 2 : 1;
    }

    /// <summary>人类友好截止格式:今天/明天/昨天 + 时刻,同年月日,往年缩略。</summary>
    public static string FormatDue(string? iso, DateTime now)
    {
        if (!DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var dt)) return "";
        var day = dt.Date == now.Date ? "今天"
                : dt.Date == now.Date.AddDays(1) ? "明天"
                : dt.Date == now.Date.AddDays(-1) ? "昨天"
                : dt.Year == now.Year ? dt.ToString("MM-dd") : dt.ToString("yy-MM-dd");
        return $"{day} {dt:HH:mm}";
    }

    /// <summary>到点应提醒的条目:设了截止、未完成、没弹过、且已进入"截止前 lead 分钟"窗口
    /// (错过窗口的逾期项也补弹一次)。lead≤0 视为关闭提醒;没设截止的永不提醒。</summary>
    public IReadOnlyList<TodoItem> DueReminders(DateTime now, int leadMinutes)
    {
        if (leadMinutes <= 0) return Array.Empty<TodoItem>();
        lock (_lock)
        {
            return _items.Where(t => !t.Done && t.RemindedAt == null
                && DateTime.TryParse(t.Due, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var due)
                && now >= due.AddMinutes(-leadMinutes)).ToList();
        }
    }

    /// <summary>记下"已提醒"(持久化,重启不重弹)。不存在返回 false。</summary>
    public bool MarkReminded(string id)
    {
        lock (_lock)
        {
            var t = _items.FirstOrDefault(x => x.Id == id);
            if (t == null) return false;
            t.RemindedAt = DateTime.Now.ToString("o");
            Save();
            return true;
        }
    }

    /// <summary>提醒提前量上限:2 周(分钟);自定义最小粒度 1 分钟。</summary>
    public const int RemindLeadMax = 2 * 7 * 24 * 60;
    /// <summary>提醒预设三档(分钟):1 小时 / 1 天 / 1 周;其余时长走自定义。</summary>
    public static readonly int[] RemindPresets = { 60, 1440, 10080 };

    /// <summary>解析自定义提前量:数字 × 单位(每单位分钟数,1/60/1440/10080)。
    /// 接受小数(折算后四舍五入到分钟);非数字/≤0/折算不足 1 分钟/超 2 周拒绝,error 给 UI 提示文案。</summary>
    public static bool TryParseRemindLead(string? numText, int unitMinutes, out int minutes, out string error)
    {
        minutes = 0; error = "";
        if (unitMinutes is not (1 or 60 or 1440 or 10080)) { error = "未知时间单位"; return false; }
        var s = (numText ?? "").Trim();
        if (s.Length == 0) { error = "先填数字"; return false; }
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v)
            || double.IsNaN(v) || double.IsInfinity(v)) { error = "数字无法识别"; return false; }
        if (v <= 0) { error = "提前量需大于 0"; return false; }
        var m = (int)Math.Round(v * unitMinutes, MidpointRounding.AwayFromZero);
        if (m < 1) { error = "最小粒度 1 分钟"; return false; }
        if (m > RemindLeadMax) { error = "最大 2 周（20160 分钟）"; return false; }
        minutes = m;
        return true;
    }

    /// <summary>提前量标签:按最大整除单位(周/天/时/分)呈现;0=提醒关。</summary>
    public static string FormatLead(int m)
    {
        if (m <= 0) return "提醒关";
        if (m % 10080 == 0) return $"提前{m / 10080}周";
        if (m % 1440 == 0) return $"提前{m / 1440}天";
        if (m % 60 == 0) return $"提前{m / 60}时";
        return $"提前{m}分";
    }

    /// <summary>按 Id 删除;不存在返回 false。</summary>
    public bool Remove(string id) => RemoveWithUndo(id, out _) != null;

    /// <summary>删除并返回撤销快照:删除条目的克隆 + 被它挡过的项 Id 列表
    /// (NextTodo 规则:删除事项时连着它的依赖一起拆——引用双向都要能恢复)。</summary>
    public TodoRemovalSnapshot? RemoveWithUndo(string id, out List<string> wasBlockedBy)
    {
        wasBlockedBy = new List<string>();
        lock (_lock)
        {
            var t = _items.FirstOrDefault(x => x.Id == id);
            if (t == null) return null;
            var snapshot = new TodoRemovalSnapshot(
                new TodoItem
                {
                    Id = t.Id, Text = t.Text, Done = t.Done, Created = t.Created, DoneAt = t.DoneAt,
                    BlockedBy = new List<string>(t.BlockedBy),
                    Due = t.Due, People = new List<string>(t.People), CloseTag = t.CloseTag,
                    Hidden = t.Hidden, RemindedAt = t.RemindedAt,
                },
                wasBlockedBy);

            // 连带拆线:所有被本条挡着的项,把本条从它们的前置里移除并记下 Id
            foreach (var other in _items.Where(x => x.Id != id && x.BlockedBy.Contains(id)))
            {
                other.BlockedBy.Remove(id);
                wasBlockedBy.Add(other.Id);
            }
            _items.Remove(t);
            Save();
            return snapshot;
        }
    }

    /// <summary>恢复一次删除:本体按原 Id 回库(保持他人对它的引用语义),
    /// 前置引用只留仍存在的项,同时把"被它挡过的项"的引用接回来。重复恢复幂等返回 null。</summary>
    public TodoItem? Restore(TodoRemovalSnapshot s)
    {
        lock (_lock)
        {
            if (s == null || _items.Any(x => x.Id == s.Item.Id)) return null;
            var t = new TodoItem
            {
                Id = s.Item.Id,
                Text = s.Item.Text,
                Done = s.Item.Done,
                Created = s.Item.Created,
                DoneAt = s.Item.DoneAt,
                BlockedBy = s.Item.BlockedBy.Where(b => _items.Any(x => x.Id == b)).Distinct().ToList(),
                Due = s.Item.Due,
                People = new List<string>(s.Item.People),
                CloseTag = s.Item.CloseTag,
                Hidden = s.Item.Hidden,
                RemindedAt = s.Item.RemindedAt,
            };
            _items.Add(t);
            foreach (var dep in s.WasBlockedBy)
                if (_items.FirstOrDefault(x => x.Id == dep) is { } d && !d.BlockedBy.Contains(t.Id))
                    d.BlockedBy.Add(t.Id);
            Save();
            return t;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var list = JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(_path), JsonOpts);
            if (list == null) return;
            _items.AddRange(list.Where(x => !string.IsNullOrWhiteSpace(x.Text)));
            // 防御:自引用/重复引用剔除(历史数据容错);旧数据 People 可能为 null
            foreach (var t in _items)
            {
                t.BlockedBy = t.BlockedBy.Where(b => b != t.Id).Distinct().ToList();
                t.People ??= new List<string>();
            }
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
            // tmp→Replace 原子替换:直接覆盖写在进程崩溃/断电时会留截断的 json,
            // 下次启动整文件解析失败(静默清空)。与 RecordStore 同纪律。
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOpts));
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }
        catch
        {
            // 只读目录等场景写不进不影响内存态
        }
    }
}

