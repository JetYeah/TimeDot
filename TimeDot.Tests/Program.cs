using TimeDot.Core;

namespace TimeDot.Tests;

internal static class Program
{
    private static int _fail;

    private static void Check(bool cond, string name)
    {
        Console.WriteLine($"{(cond ? "PASS" : "FAIL")}  {name}");
        if (!cond) _fail++;
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "TimeDotTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Main()
    {
        // ---------- 新增与持久化 ----------
        var dir = TempDir();
        var store = new RecordStore(dir);
        var a = store.Add("P-1024", "张三");
        Thread.Sleep(600); // 防抖落盘
        Check(File.Exists(Path.Combine(dir, "records.jsonl")), "add 后防抖生成 jsonl 文件");
        store.Dispose(); // Dispose 即全量落盘
        var store2 = new RecordStore(dir);
        Check(store2.Records.Count == 1 && store2.Records[0].Project == "P-1024"
              && store2.Records[0].User == "张三", "重启后记录恢复(含中文)");

        // ---------- 计时:开始/停止/多段累加 ----------
        var s2 = store2;
        s2.ToggleStart(a.Id);
        Check(s2.RunningRecord?.Id == a.Id, "点击开始 → 有进行中会话");
        Thread.Sleep(1200);
        s2.ToggleStart(a.Id);
        Check(s2.RunningRecord == null && s2.Records[0].Sessions.Count == 1
              && s2.Records[0].Sessions[0].End != null, "再次点击 → 记录结束时间");
        Thread.Sleep(100);
        s2.ToggleStart(a.Id);
        Thread.Sleep(1200);
        s2.ToggleStart(a.Id);
        var rec = s2.Records[0];
        Check(rec.Sessions.Count == 2, "多次点击 → 多段会话");
        Check(rec.TotalSeconds(DateTime.Now) >= 2.2, "总时长为多段累加(≥2.2s)");

        // ---------- 误触保护 ----------
        var c = s2.Add("P-x", "u");
        s2.ToggleStart(c.Id);
        s2.ToggleStart(c.Id); // 1 秒内立刻再点 → 丢弃空段
        var cr = s2.Records.First(r => r.Id == c.Id);
        Check(cr.Sessions.Count == 0 && s2.RunningRecord?.Id != c.Id, "极短段视为误触被丢弃");

        // ---------- 全库单一计时 ----------
        var b = s2.Add("P-2048", "李四");
        s2.ToggleStart(b.Id);
        Thread.Sleep(1100);
        s2.ToggleStart(a.Id);
        Check(s2.Records.First(r => r.Id == b.Id).RunningSession == null
           && s2.RunningRecord?.Id == a.Id, "在别条开始会自动停止上一条");
        Thread.Sleep(1100); // 让 a 持续一段时间后保持运行,模拟中途重启

        // ---------- 重启后继续计时(绝对时间) ----------
        s2.Dispose();
        var s3 = new RecordStore(dir);
        Check(s3.RunningRecord?.Id == a.Id, "重启后进行中的计时仍在");
        Thread.Sleep(300);
        Check(s3.RunningRecord!.TotalSeconds(DateTime.Now) >= 1.4, "重启后时长基于绝对时间继续累计");
        s3.ToggleStart(a.Id);
        s3.Dispose();

        // ---------- 标签 / 删除 ----------
        var s4 = new RecordStore(dir);
        s4.AddTag(a.Id, "调试");
        s4.AddTag(a.Id, "OLED 驱动");
        s4.AddTag(a.Id, "调试"); // 重复添加应被拒绝
        s4.AddTag(a.Id, "   "); // 纯空白应被拒绝
        s4.Dispose();
        var s5 = new RecordStore(dir);
        var ar5 = s5.Records.First(r => r.Id == a.Id);
        Check(ar5.Tags.Count == 2 && ar5.Tags.Contains("调试") && ar5.Tags.Contains("OLED 驱动"),
              "标签写入并恢复(重复/空白被拒)");
        var cnt = s5.Records.Count;
        s5.Delete(c.Id);
        s5.Dispose();
        var s6 = new RecordStore(dir);
        Check(s6.Records.Count == cnt - 1, "删除生效");

        // ---------- 搜索 ----------
        var s7 = new RecordStore(dir);
        Check(s7.Search("P-1024").Any(r => r.Id == a.Id), "按项目号搜索");
        Check(s7.Search("李四").Any(r => r.Id == b.Id), "按用户搜索");
        Check(s7.Search("OLED").Any(r => r.Id == a.Id), "按标签搜索");
        Check(s7.Search("2048").Any(r => r.Id == b.Id), "子串命中项目号");
        // (原断言 .Count()==1 对运行时刻敏感:当天时间戳紧凑形态恰含 "2048"(如 20:48 分)
        //  时另一条记录也会命中,偶发 FAIL——改为存在性断言,保留子串匹配意图)
        Check(s7.Search("今天").Any(r => r.Id == a.Id), "关键词「今天」命中今日会话");
        var old = new WorkRecord { Project = "OLD-1", User = "old", Created = "2020-01-01T09:00:00",
            Sessions = new() { new() { Start = "2020-01-01T09:00:00", End = "2020-01-01T10:00:00" } } };
        File.AppendAllText(Path.Combine(dir, "records.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(old) + "\n");
        var s8 = new RecordStore(dir);
        Check(s8.Search("20200101").Any(r => r.Project == "OLD-1"), "紧凑日期 20200101 命中");
        Check(s8.Search("2020-01-01").Any(r => r.Project == "OLD-1"), "ISO 日期命中");
        Check(!s8.Search("今天").Any(r => r.Project == "OLD-1"), "「今天」不命中 2020 年记录");
        Check(!s8.Search("不存在的关键字").Any(), "无结果搜索返回空");

        // ---------- 标签删除 / 自由备注 / 截图 ----------
        s8.RemoveTag(a.Id, "调试");
        s8.Dispose();
        var s8b = new RecordStore(dir);
        Check(!s8b.Records.First(r => r.Id == a.Id).Tags.Contains("调试"), "标签删除跨重启生效");

        var dirM = TempDir();
        File.WriteAllLines(Path.Combine(dirM, "records.jsonl"), new[] {
            """{"Id":"m1","Project":"P-m","User":"u","Note":"调试 OLED 驱动","Created":"2026-08-01T09:00:00.000","Sessions":[]}""",
        });
        var sm = new RecordStore(dirM);
        var mr = sm.Records.First(r => r.Id == "m1");
        Check(mr.Note == "调试 OLED 驱动" && mr.Tags.Count == 0, "旧版单行备注原样保留为文字段落");
        sm.UpdateNote("m1", "第一行\n第二行");
        sm.Dispose();
        var sm2 = new RecordStore(dirM);
        Check(sm2.Records.First(r => r.Id == "m1").Note == "第一行\n第二行", "多行备注写入并恢复");
        Check(sm2.Search("第二行").Any(r => r.Id == "m1"), "按备注文字搜索");

        // 1x1 PNG:验证截图文件写入、引用恢复与删除清理
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var shot = sm2.AddScreenshot("m1", png);
        Check(shot != null && File.Exists(Path.Combine(dirM, "screenshots", "m1", shot.File)),
              "截图文件写入记录专属目录");
        sm2.Dispose();
        var sm3 = new RecordStore(dirM);
        Check(sm3.Records.First(r => r.Id == "m1").Screenshots.Count == 1, "截图引用跨重启恢复");
        sm3.DeleteScreenshot("m1", sm3.Records.First(r => r.Id == "m1").Screenshots[0].Id);
        sm3.Dispose();
        var sm4 = new RecordStore(dirM);
        Check(sm4.Records.First(r => r.Id == "m1").Screenshots.Count == 0
              && !Directory.Exists(Path.Combine(dirM, "screenshots", "m1")), "删除截图连同空目录清理");
        sm4.Dispose();

        // ---------- 标签历史建议(最近在前,排除已有) ----------
        var dirH = TempDir();
        var sh = new RecordStore(dirH);
        var rh1 = sh.Add("P-h1", "u");
        var rh2 = sh.Add("P-h2", "u");
        sh.AddTag(rh1.Id, "调试");
        sh.AddTag(rh2.Id, "联调");
        sh.AddTag(rh1.Id, "调试"); // 重复添加不应在历史里出现两次
        sh.Dispose();
        var sh2 = new RecordStore(dirH);
        sh2.LoadConfig();
        var sug = sh2.SuggestTags(sh2.Records.First(r => r.Id == rh1.Id).Tags);
        Check(sug.Count == 1 && sug[0] == "联调", "标签建议:最近在前且排除该行已有标签");
        Check(sh2.Config.TagHistory.SequenceEqual(new[] { "联调", "调试" }), "标签历史跨重启持久且最近在前");
        sh2.Dispose();

        // ---------- 损坏行容错 / 备份 ----------
        File.AppendAllText(Path.Combine(dir, "records.jsonl"), "{ 这一行是坏数据\n");
        var s9 = new RecordStore(dir);
        Check(s9.Records.All(r => r.Project.Length > 0), "坏行被跳过不致崩溃");
        s9.SaveNow();
        Check(File.Exists(Path.Combine(dir, "records.jsonl.bak")), "原子写保留 .bak 备份");

        // ---------- 跨天切分(纯模型计算) ----------
        var m = new WorkRecord
        {
            Sessions = new() { new() { Start = "2026-08-18T23:00:00", End = "2026-08-19T01:00:00" } }
        };
        var today = m.SecondsInDay(new DateTime(2026, 8, 19), new DateTime(2026, 8, 20));
        Check(Math.Abs(today - 3600) < 0.01, "23:00→01:00 的会话只给今天记 1h");
        Check(Math.Abs(m.TotalSeconds(DateTime.Now) - 7200) < 0.01 || m.TotalSeconds(DateTime.Now) > 7200,
              "总时长为完整 2h(或因当前时间更晚而更大)");

        // ---------- 评审修复回归 ----------
        var dir2 = TempDir();
        // a) 日期形态项目号不被日期语义劫持(union 修复)
        File.WriteAllLines(Path.Combine(dir2, "records.jsonl"), new[] {
            """{"Id":"d1","Project":"20240115","User":"u1","Note":"","Created":"2026-08-01T09:00:00.000","Sessions":[]}""",
        });
        var sa = new RecordStore(dir2);
        Check(sa.Search("20240115").Any(r => r.Id == "d1"), "项目号恰为日期形态仍可按项目号搜到");
        sa.Dispose();

        // b) Sessions:null 的合法 JSON 行不炸启动,归一化为空表
        var dir3 = TempDir();
        File.WriteAllLines(Path.Combine(dir3, "records.jsonl"), new[] {
            """{"Id":"n1","Project":"P-n","User":"u","Note":null,"Created":"2026-08-01T09:00:00.000","Sessions":null}""",
        });
        var sb2 = new RecordStore(dir3);
        Check(sb2.Records.Count == 1 && sb2.Records[0].Sessions.Count == 0, "Sessions:null 行容错加载");
        sb2.Dispose();

        // c) 主文件损坏(有效行少于 meta 记录的落盘基准)→ 采用备份;未变更前 SaveNow 不覆盖备份
        var dir4 = TempDir();
        File.WriteAllLines(Path.Combine(dir4, "records.jsonl.bak"), new[] {
            """{"Id":"b1","Project":"P-b1","User":"u","Note":"","Created":"2026-08-01T09:00:00.000","Sessions":[]}""",
            """{"Id":"b2","Project":"P-b2","User":"u","Note":"","Created":"2026-08-01T10:00:00.000","Sessions":[]}""",
        });
        File.WriteAllText(Path.Combine(dir4, "records.meta.json"), """{"count":2}""");
        File.WriteAllText(Path.Combine(dir4, "records.jsonl"), "{ 只剩坏数据\n");
        var sc = new RecordStore(dir4);
        Check(sc.Records.Count == 2 && sc.Records.All(r => r.Id.StartsWith('b')), "主文件被截断时回退备份");
        sc.Dispose(); // 无变更,不应回写
        var mainAfter = File.ReadAllText(Path.Combine(dir4, "records.jsonl"));
        Check(mainAfter.Contains("坏数据") || mainAfter.Trim().Length == 0, "无变更时 SaveNow 不用残缺主文件覆盖");
        var sd = new RecordStore(dir4);
        sd.Add("P-new", "u");
        sd.Dispose();
        Check(File.ReadAllText(Path.Combine(dir4, "records.jsonl")).Contains("P-new")
           && File.ReadAllText(Path.Combine(dir4, "records.jsonl")).Contains("P-b1"), "真实变更后正常落盘(3 条)");

        // d) 正常删除不会被备份回滚误伤(删除后主文件行数 < bak 行数是合法状态)
        var se = new RecordStore(dir4);
        var cntBefore = se.Records.Count;
        se.Delete(se.Records.First(r => r.Project == "P-b1").Id);
        se.Dispose();
        var sf = new RecordStore(dir4);
        Check(sf.Records.Count == cntBefore - 1 && sf.Records.All(r => r.Project != "P-b1"), "删除跨重启持久生效");
        sf.Dispose();

        // ---------- 配置 ----------
        var s10 = new RecordStore(dir);
        s10.Config.BallX = 123; s10.Config.DockSide = "left";
        s10.SaveConfig();
        var s11 = new RecordStore(dir);
        s11.LoadConfig();
        Check(s11.Config.BallX == 123 && s11.Config.DockSide == "left", "配置往返");

        // ---------- 快捷回复 ----------
        var qdir = TempDir();
        var qs = new QuickReplyStore(qdir);
        Check(qs.Items.Count == 0, "快捷回复初始为空");
        var q1 = qs.Add("  稍后回复您  ");
        Check(q1 != null && qs.Items[0].Text == "稍后回复您", "添加时去首尾空白");
        Check(qs.Add("稍后回复您") == null && qs.Items.Count == 1, "同文重复添加被拒绝");
        qs.Add("会议中,请留言");
        qs.Remove(q1!.Id);
        Check(qs.Items.Count == 1 && qs.Items[0].Text == "会议中,请留言", "按 Id 删除");
        Check(qs.Remove("不存在") == false, "删除不存在的 Id 返回 false");
        var qs2 = new QuickReplyStore(qdir);
        Check(qs2.Items.Count == 1 && qs2.Items[0].Text == "会议中,请留言", "重启后快捷回复恢复(含中文)");
        File.WriteAllText(Path.Combine(qdir, "quickreplies.json"), "{ 坏数据");
        var qs3 = new QuickReplyStore(qdir);
        Check(qs3.Items.Count == 0, "文件损坏时静默从空开始");

        // ---------- 快捷回复·重新编辑 ----------
        var qudir = TempDir();
        var qu = new QuickReplyStore(qudir);
        var qu1 = qu.Add("原句")!;
        qu.Add("另一条");
        Check(qu.UpdateText(qu1.Id, "  改句  ") && qu.Items.First(x => x.Id == qu1.Id).Text == "改句",
              "改文本去首尾空白并生效");
        Check(!qu.UpdateText(qu1.Id, "   "), "改空文本被拒");
        Check(!qu.UpdateText(qu1.Id, "另一条"), "改成与另一条同文被拒");
        Check(!qu.UpdateText("不存在", "x"), "改不存在的 Id 返回 false");
        Check(new QuickReplyStore(qudir).Items.First(x => x.Id == qu1.Id).Text == "改句", "改文本跨重启持久");
        var quBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 7, 7, 7 };
        var quImg = qu.AddImage("图标题", quBytes)!;
        var oldImgPath = qu.ImagePath(quImg)!;
        var newBytes = quBytes.Concat(new byte[] { 42 }).ToArray();
        Check(qu.ReplaceImage(quImg.Id, newBytes) && qu.Items.First(x => x.Id == quImg.Id).Text == "图标题",
              "换图内容标题不变");
        Check(File.Exists(qu.ImagePath(qu.Items.First(x => x.Id == quImg.Id))!) && !File.Exists(oldImgPath),
              "换图新文件落盘旧文件删除");
        Check(qu.ReplaceImage(quImg.Id, newBytes), "换成与自身当前同图幂等成功(仅拒与另一条同图)");
        var quImg2 = qu.AddImage("第二张", newBytes.Concat(new byte[] { 43 }).ToArray())!;
        Check(!qu.ReplaceImage(quImg2.Id, newBytes), "换成与另一条同图被拒");
        Check(!qu.ReplaceImage(qu1.Id, newBytes), "文本条目不可换图");
        Check(!qu.ReplaceImage(quImg.Id, Array.Empty<byte>()), "空字节换图被拒");

        // ---------- 快捷回复·图片条目 ----------
        var qidir = TempDir();
        var qi = new QuickReplyStore(qidir);
        var imgBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5 }; // 伪 PNG 字节,验存储/去重足够
        var qimg1 = qi.AddImage("  笑脸.png  ", imgBytes);
        Check(qimg1 != null && qimg1.IsImage && qimg1.Text == "笑脸.png", "图片入库:标题去首尾空白");
        Check(File.Exists(qi.ImagePath(qimg1!)), "图片字节落盘 quickreply-images/");
        Check(qi.AddImage("副本", imgBytes) == null, "同图内容去重被拒");
        var qimg2 = qi.AddImage("", imgBytes.Concat(new byte[] { 9 }).ToArray(), ".webp");
        Check(qimg2 != null && qimg2.Text.StartsWith("图片 ") && qimg2.Image.EndsWith(".webp"),
              "无标题自动生成;合法扩展名保留");
        Check(qi.AddImage("x", Array.Empty<byte>(), ".exe") == null, "空字节被拒");
        var imgPath = qi.ImagePath(qimg1!);
        qi.Remove(qimg1!.Id);
        Check(!File.Exists(imgPath), "删图片条目连带删文件");
        var qi2 = new QuickReplyStore(qidir);
        Check(qi2.Items.Count == 1 && qi2.Items[0].Hash == qimg2!.Hash && qi2.Items[0].IsImage,
              "图片条目跨重启持久");
        qi2.Remove(qimg2.Id);
        Check(new QuickReplyStore(qidir).Items.Count == 0, "图片条目可全部清空");

        // ---------- 待办 ----------
        var tdir = TempDir();
        var ts = new TodoStore(tdir);
        Check(ts.Items.Count == 0, "待办初始为空");
        var t1 = ts.Add("  写周报  ");
        Check(t1 != null && ts.Items[0].Text == "写周报", "待办添加去空白");
        ts.Add("修复登录 bug");
        ts.Add("准备评审材料");
        Check(ts.Items.Count(t => !t.Done) == 3, "三项未完成");
        ts.Toggle(t1!.Id);
        Check(ts.Items[0].Text == "准备评审材料" && ts.Items[^1].Text == "写周报"
              && ts.Items[^1].Done, "完成后置尾且记 DoneAt");
        ts.Toggle(t1.Id);
        Check(ts.Items.Any(t => t.Text == "写周报" && !t.Done), "重新打开后归位未完成区");
        ts.Remove(t1.Id);
        Check(ts.Items.Count == 2 && ts.Items.All(t => t.Id != t1.Id), "按 Id 删除待办");
        var t2 = ts.Add("记录创建时间");
        Check(t2 != null && DateTime.TryParse(t2.Created, System.Globalization.CultureInfo.InvariantCulture,
              System.Globalization.DateTimeStyles.None, out var created)
              && Math.Abs((created - DateTime.Now).TotalMinutes) < 1, "添加即自动记录创建时间");
        var ts2 = new TodoStore(tdir);
        Check(ts2.Items.Count == 3 && ts2.Items[0].Done == false, "重启后待办恢复(含排序)");
        File.WriteAllText(Path.Combine(tdir, "todos.json"), "{ 坏数据");
        var ts3 = new TodoStore(tdir);
        Check(ts3.Items.Count == 0, "待办文件损坏时静默从空开始");

        // ---------- 待办标签(Tags 往返 / 常驻历史 LRU / forget / prompt 带标签) ----------
        var gdir = TempDir();
        var gs = new TodoStore(gdir);
        var g1 = gs.Add("带标签待办")!;
        gs.Update(g1.Id, g1.Text, null, null, new[] { " bug ", "bug", "会议", "" });
        Check(gs.RawItems.First(t => t.Id == g1.Id).Tags.SequenceEqual(new[] { "bug", "会议" }),
              "标签去空白去重往返");
        gs.Update(g1.Id, g1.Text, null, null);
        Check(gs.RawItems.First(t => t.Id == g1.Id).Tags.Count == 2, "Update tags=null 不动标签(老调用点兼容)");
        gs.Update(g1.Id, g1.Text, null, null, Array.Empty<string>());
        Check(gs.RawItems.First(t => t.Id == g1.Id).Tags.Count == 0, "传空列表整体清空标签");
        File.WriteAllText(Path.Combine(gdir, "todos.json"),
            """[{"Id":"g0","Text":"老待办","Done":false,"Created":"2026-11-30T09:00:00.000"}]""");
        Check(new TodoStore(gdir).RawItems.First(t => t.Id == "g0").Tags.Count == 0,
              "老数据无 Tags 字段加载为空列表");
        var gcfg = TempDir();
        var gr = new RecordStore(gcfg);
        gr.RememberTodoTags(new[] { "a", "b" });
        gr.RememberTodoTags(new[] { "c", "a" });
        Check(gr.Config.TodoTagHistory.SequenceEqual(new[] { "c", "a", "b" }),
              "常驻历史插队去重且保持传入顺序");
        for (var i = 0; i < 15; i++) gr.RememberTodoTags(new[] { $"t{i}" });
        Check(gr.Config.TodoTagHistory.Count == 12 && !gr.Config.TodoTagHistory.Contains("b"),
              "常驻历史上限 12 淘汰最旧");
        Check(gr.ForgetTodoTag("t14") && !gr.Config.TodoTagHistory.Contains("t14"), "forget 移出常驻");
        gr.RememberTodoTags(new[] { "t14" });
        Check(gr.Config.TodoTagHistory[0] == "t14", "删除后再用重新收集");
        var gr2 = new RecordStore(gcfg); gr2.LoadConfig();
        Check(gr2.Config.TodoTagHistory[0] == "t14", "常驻历史跨重启持久化");
        var g2 = gs.Add("prompt 标签")!;
        gs.Update(g2.Id, g2.Text, null, null, new[] { "bug" });
        gs.Close(g2.Id, "开发");
        Check(AiReport.BuildPrompt(gs.CompletedInRange(TodoStore.WeekStart(DateTime.Today), DateTime.Today.AddDays(1)),
              TodoStore.WeekStart(DateTime.Today), DateTime.Now).Contains("标签：bug"), "周报 prompt 行带标签");

        // ---------- 周报汇总(CompletedInRange / WeekStart / AI prompt) ----------
        var wdir = TempDir();
        var ws = new TodoStore(wdir);
        var w1 = ws.Add("本周开发任务")!;
        ws.Close(w1.Id, "开发");
        var w2 = ws.Add("本周运维任务")!;
        ws.Close(w2.Id, "运维");
        ws.SetHidden(new[] { w2.Id }, true);
        var w3 = ws.Add("本周未完成")!;
        var monday = TodoStore.WeekStart(DateTime.Today);
        var wk = ws.CompletedInRange(monday, monday.AddDays(7));
        Check(wk.Count == 2 && wk.Any(t => t.Id == w1.Id) && wk.Any(t => t.Id == w2.Id),
              "周报汇总本周完成(含已隐藏)");
        Check(wk.All(t => t.Id != w3.Id), "未完成不入周报");
        Check(TodoStore.WeekStart(new DateTime(2026, 12, 6)) == new DateTime(2026, 11, 30),
              "周日归入前一周(周一为周始)");
        Check(TodoStore.WeekStart(new DateTime(2026, 11, 30)) == new DateTime(2026, 11, 30),
              "周一本身即周始");
        // 边界与回退:手写 json 构造精确数据(恰在周起点/周起点前一刻/老数据无 DoneAt)
        var wdir2 = TempDir();
        var witems = new[]
        {
            new TodoItem { Text = "恰在周起点", Done = true, Created = monday.AddDays(-3).ToString("o"), DoneAt = monday.ToString("o") },
            new TodoItem { Text = "周起点前一刻", Done = true, Created = monday.AddDays(-3).ToString("o"), DoneAt = monday.AddSeconds(-1).ToString("o") },
            new TodoItem { Text = "老数据无DoneAt", Done = true, Created = monday.AddDays(1).ToString("o") },
        };
        File.WriteAllText(Path.Combine(wdir2, "todos.json"), System.Text.Json.JsonSerializer.Serialize(witems));
        var wk2 = new TodoStore(wdir2).CompletedInRange(monday, monday.AddDays(7));
        Check(wk2.Count == 2 && wk2[0].Text == "恰在周起点" && wk2[1].Text == "老数据无DoneAt",
              "周界左闭右开 + 老数据回退 Created");
        var wprompt = AiReport.BuildPrompt(wk, monday, DateTime.Now);
        Check(wprompt.Contains("【开发】") && wprompt.Contains("本周开发任务") && wprompt.Contains("【运维】"),
              "AI prompt 按分类分组含清单");
        var wcfg = new AppConfig();
        Check(wcfg.AiApiKey.Length == 0 && wcfg.AiEndpoint.StartsWith("https://") && wcfg.AiModel.Length > 0,
              "AI 配置默认不内置密钥");

        // ---------- 待办先后依赖(NextTodo 思想) ----------
        var ddir = TempDir();
        var ds = new TodoStore(ddir);
        var tA = ds.Add("设计稿")!;
        var tB = ds.Add("前端开发")!;
        var tC = ds.Add("联调")!;
        Check(ds.SetDependency(tA.Id, tB.Id), "加依赖:A 是 B 的前置");
        Check(ds.SetDependency(tA.Id, tB.Id), "重复加依赖幂等成功");
        Check(!ds.SetDependency(tA.Id, tA.Id), "指向自身的依赖被拒");
        Check(ds.RawItems.First(x => x.Id == tB.Id).BlockedBy.Contains(tA.Id), "依赖已持久化在 BlockedBy");

        // 环检测:A→B 后再 B→A 必须拒绝;更长链 C→A…也拒绝
        Check(!ds.SetDependency(tB.Id, tA.Id), "成环依赖被拒(2 节点)");
        ds.SetDependency(tB.Id, tC.Id); // B 是 C 的前置:A→B→C
        Check(!ds.SetDependency(tC.Id, tB.Id), "成环依赖被拒(3 节点)");
        Check(!ds.SetDependency(tC.Id, tA.Id), "成环依赖被拒(长链)");

        // 派生状态:可做/等待中;解锁计数
        var all = ds.RawItems;
        Check(TodoStore.IsReady(tA, all) && !TodoStore.IsReady(tB, all) && !TodoStore.IsReady(tC, all),
              "可做=A,等待=B/C");
        Check(TodoStore.OpenBlockers(tB, all) == 1 && TodoStore.OpenBlockers(tC, all) == 1, "等待中各压 1 项前置");
        var btexts = TodoStore.OpenBlockerTexts(tB, all);
        Check(btexts.Count == 1 && btexts[0] == "设计稿", "等待项可显示在等谁(前置文本)");
        Check(TodoStore.UnlockCount(tA.Id, all) == 1, "完成 A 只解锁 B(C 仍等 B)");
        Check(ds.Items[0].Id == tA.Id && ds.Items[^1].Done == false, "排序:可做在前,等待在后");

        // 完成 A → B 变可做,C 仍等待(完成一件,下一件出现)
        ds.Toggle(tA.Id);
        all = ds.RawItems;
        Check(TodoStore.IsReady(tB, all) && !TodoStore.IsReady(tC, all), "A 完成后 B 解锁,C 仍等待");
        Check(TodoStore.UnlockCount(tA.Id, all) == 0, "完成后不再解锁任何项");
        // 跳步:等待中的 C 也可直接完成(现实常有)
        ds.Toggle(tC.Id);
        Check(ds.Items.First(t => t.Id == tC.Id).Done, "等待中允许跳步直接完成");
        // 重开已完成项:其后续可能因此变回等待中(NextTodo 规则)
        ds.Toggle(tA.Id); // A 重新打开
        all = ds.RawItems;
        Check(!TodoStore.IsReady(tB, all) && TodoStore.OpenBlockers(tB, all) == 1,
              "A 重开后其后续 B 变回等待中");
        // 还原:A 完成(跳过重新等待 C 的过程,C 已是完成态)
        ds.Toggle(tA.Id);
        all = ds.RawItems;
        Check(TodoStore.IsReady(tB, all), "A 再次完成后 B 又解锁");

        // 拆除依赖
        Check(ds.ClearDependency(tB.Id, tC.Id), "拆除 B→C 依赖");
        Check(!ds.RawItems.First(x => x.Id == tC.Id).BlockedBy.Contains(tB.Id), "拆除后 C 不再被挡");
        Check(!ds.ClearDependency(tB.Id, tC.Id), "重复拆除返回 false");

        // 删除连带拆线 + 撤销恢复(含双向依赖)
        ds = new TodoStore(TempDir());
        var tP = ds.Add("P")!;
        var tQ = ds.Add("Q")!;
        ds.SetDependency(tP.Id, tQ.Id);
        var snap = ds.RemoveWithUndo(tP.Id, out var blocked);
        Check(snap != null && blocked.Count == 1 && blocked[0] == tQ.Id, "删除返回快照与被挡名单");
        var raw = ds.RawItems;
        Check(TodoStore.IsReady(raw.First(x => x.Id == tQ.Id), raw), "前置被删后 Q 视为可做");
        Check(!ds.RawItems.First(x => x.Id == tQ.Id).BlockedBy.Contains(tP.Id), "删除连带清理引用");
        var restored = ds.Restore(snap!);
        raw = ds.RawItems;
        Check(restored != null && restored.Id == tP.Id
              && raw.First(x => x.Id == tQ.Id).BlockedBy.Contains(tP.Id)
              && !TodoStore.IsReady(raw.First(x => x.Id == tQ.Id), raw), "撤销恢复:原 Id 回库且双向依赖接回");
        Check(ds.Restore(snap!) == null, "重复恢复幂等返回 null");

        // 重启往返:BlockedBy 序列化不丢
        var dts = new TodoStore(ddir);
        Check(dts.RawItems.First(x => x.Id == tA.Id).Done
              && dts.RawItems.First(x => x.Id == tB.Id).BlockedBy.Contains(tA.Id)
              && dts.RawItems.First(x => x.Id == tC.Id).BlockedBy.Count == 0,
              "重启后依赖与状态往返不丢");

        // 多行批量入库:拆分/空行跳过
        var many = new TodoStore(TempDir());
        Check(many.AddMany(new[] { "  ", "任务一", "", "任务二", "  任务三  " }) == 3, "多行拆分入库(空行跳过)");
        Check(many.Items.Count == 3 && many.Items.Any(t => t.Text == "任务三"), "批量入库去空白");

        // ---------- 待办:截止时间 / 相关人员 / 关闭分类 / 批量隐藏 / 到期提醒 ----------
        var xdir = TempDir();
        var xs = new TodoStore(xdir);
        var xnow = DateTime.Now;
        Check(TodoStore.TryParseDue("18:30", xnow, out var xd1) && xd1 == xnow.Date.AddHours(18).AddMinutes(30),
              "截止解析:裸时刻=今天");
        Check(TodoStore.TryParseDue("明天 9:00", xnow, out var xd2) && xd2 == xnow.Date.AddDays(1).AddHours(9),
              "截止解析:明天 9:00");
        Check(TodoStore.TryParseDue("今天 8:05", xnow, out var xd2b) && xd2b == xnow.Date.AddHours(8).AddMinutes(5),
              "截止解析:今天 8:05");
        Check(TodoStore.TryParseDue("12-05 18:00", xnow, out var xd3)
              && xd3.Month == 12 && xd3.Day == 5 && xd3.Hour == 18 && xd3.Year == xnow.Year,
              "截止解析:月日时刻(当年)");
        Check(TodoStore.TryParseDue("2027-01-02 08:00", xnow, out var xd4)
              && xd4.Year == 2027 && xd4.Month == 1 && xd4.Day == 2 && xd4.Hour == 8,
              "截止解析:完整日期时间");
        Check(TodoStore.TryParseDue("12-05", xnow, out var xd5) && xd5.Hour == 23 && xd5.Minute == 59,
              "截止解析:仅日期默认当天 23:59");
        Check(!TodoStore.TryParseDue("abc", xnow, out _) && !TodoStore.TryParseDue("13-40 99:00", xnow, out _)
              && !TodoStore.TryParseDue("", xnow, out _) && !TodoStore.TryParseDue(null, xnow, out _),
              "非法截止输入被拒");

        var x1 = xs.Add("发布评审")!;
        Check(xs.Update(x1.Id, "发布评审 v2", xd3.ToString("o"), new[] { "张三", "李四", "张三" }),
              "编辑待办内容/截止/人员");
        var x1r = xs.RawItems.First(t => t.Id == x1.Id);
        Check(x1r.Text == "发布评审 v2" && x1r.People.Count == 2 && x1r.Due != null,
              "编辑生效且人员去重");
        Check(!xs.Update(x1.Id, "   ", null, null), "空内容编辑被拒");
        Check(!xs.Close(x1.Id, "无效分类"), "关闭分类必须三选一");
        Check(xs.Close(x1.Id, "开发") && xs.RawItems.First(t => t.Id == x1.Id).Done
              && xs.RawItems.First(t => t.Id == x1.Id).CloseTag == "开发", "带开发分类关闭");
        Check(xs.SetHidden(new[] { x1.Id }, true) == 1 && xs.Items.Count == 0 && xs.HiddenItems.Count == 1,
              "已完成可隐藏且退出常规视图");
        var x2 = xs.Add("未完成不可藏")!;
        Check(xs.SetHidden(new[] { x2.Id }, true) == 0 && xs.Items.Count == 1, "未完成条目不可隐藏");
        Check(xs.SetHidden(new[] { x1.Id }, true) == 0, "重复隐藏幂等不计");
        Check(xs.SetHidden(new[] { x1.Id }, false) == 1 && xs.Items.Count == 2 && xs.HiddenItems.Count == 0,
              "恢复隐藏回到常规视图");

        // 提醒:提前量窗口 / 无截止不提醒 / 已完成不提醒 / 弹过不重弹 / 改时间重置
        var xr = xs.Add("即将到期")!;
        xs.Update(xr.Id, xr.Text, xnow.AddMinutes(20).ToString("o"), null);
        Check(xs.DueReminders(xnow, 30).Any(t => t.Id == xr.Id), "截止前 30 分钟窗口内进入提醒队列");
        Check(xs.DueReminders(xnow, 10).Count == 0, "窗口外/无截止/已完成均不提醒");
        Check(xs.DueReminders(xnow, 0).Count == 0, "提前量 0 = 关闭提醒");
        Check(xs.MarkReminded(xr.Id) && xs.DueReminders(xnow, 30).Count == 0, "提醒后不重复弹窗");
        xs.Update(xr.Id, xr.Text, xnow.AddMinutes(40).ToString("o"), null);
        Check(xs.RawItems.First(t => t.Id == xr.Id).RemindedAt == null, "修改截止重置提醒状态");

        // 提醒提前量:预设三档之外的自定义(分钟粒度,上限 2 周)
        Check(TodoStore.TryParseRemindLead("15", 1, out var lm, out _) && lm == 15, "自定义 15 分钟");
        Check(TodoStore.TryParseRemindLead("5", 60, out lm, out _) && lm == 300, "自定义 5 小时");
        Check(TodoStore.TryParseRemindLead("3", 1440, out lm, out _) && lm == 4320, "自定义 3 天");
        Check(TodoStore.TryParseRemindLead("2", 10080, out lm, out _) && lm == 20160, "边界 2 周允许");
        Check(TodoStore.TryParseRemindLead("1.5", 60, out lm, out _) && lm == 90, "1.5 小时折算 90 分钟");
        Check(!TodoStore.TryParseRemindLead("3", 10080, out _, out var lerr) && lerr.Length > 0, "3 周超上限拒绝");
        Check(!TodoStore.TryParseRemindLead("20161", 1, out _, out _), "20161 分钟超上限拒绝");
        Check(!TodoStore.TryParseRemindLead("0", 60, out _, out _), "0 拒绝");
        Check(!TodoStore.TryParseRemindLead("-2", 1440, out _, out _), "负数拒绝");
        Check(!TodoStore.TryParseRemindLead("abc", 60, out _, out _), "非数字拒绝");
        Check(!TodoStore.TryParseRemindLead("0.4", 1, out _, out _), "折算不足 1 分钟拒绝");
        Check(!TodoStore.TryParseRemindLead("5", 7, out _, out _), "非法单位拒绝");
        Check(TodoStore.FormatLead(0) == "提醒关" && TodoStore.FormatLead(15) == "提前15分"
              && TodoStore.FormatLead(60) == "提前1时" && TodoStore.FormatLead(1440) == "提前1天"
              && TodoStore.FormatLead(10080) == "提前1周" && TodoStore.FormatLead(20160) == "提前2周"
              && TodoStore.FormatLead(90) == "提前90分", "提前量标签按最大整除单位");

        // 色阶:宽裕/临近/逾期/无截止
        var xl = xs.Add("色阶")!;
        xs.Update(xl.Id, xl.Text, xnow.AddHours(48).ToString("o"), null);
        Check(TodoStore.DueLevel(xs.RawItems.First(t => t.Id == xl.Id), xnow) == 1, ">24h = 宽裕色阶");
        xs.Update(xl.Id, xl.Text, xnow.AddHours(3).ToString("o"), null);
        Check(TodoStore.DueLevel(xs.RawItems.First(t => t.Id == xl.Id), xnow) == 2, "≤24h = 临近色阶");
        xs.Update(xl.Id, xl.Text, xnow.AddHours(-1).ToString("o"), null);
        Check(TodoStore.DueLevel(xs.RawItems.First(t => t.Id == xl.Id), xnow) == 3, "已过截止 = 逾期色阶");
        Check(TodoStore.DueLevel(x2, xnow) == 0, "无截止不着色");
        Check(TodoStore.DueLevel(xs.RawItems.First(t => t.Id == x1.Id), xnow) == 0, "已完成解除色阶");
        Check(xs.DueReminders(xnow, 30).Any(t => t.Id == xl.Id), "错过窗口的逾期项补弹一次");

        // 完成热力图:按日聚合含已隐藏 / 老数据回退 Created / 连续与峰值统计
        // (用远过去日期窗口,避免与前面测试留下的"今天"完成历史互相干扰)
        var hd0 = DateTime.Today.AddDays(-400);
        var baseHeat = xs.DoneHistoryByDay();
        var baseStat = TodoStore.HeatStats(baseHeat, hd0);
        var ha = xs.Add("heat-a")!; xs.Close(ha.Id, "运维");
        var hb = xs.Add("heat-b")!; xs.Close(hb.Id, "运营");
        var hc = xs.Add("heat-c")!; xs.Close(hc.Id, "开发");
        xs.SetHidden(new[] { hc.Id }, true);
        // RawItems 返回活引用:改 DoneAt 播种历史日期后借 Update 落盘
        xs.RawItems.First(t => t.Id == ha.Id).DoneAt = hd0.ToString("o");
        xs.RawItems.First(t => t.Id == hb.Id).DoneAt = hd0.ToString("o");
        xs.RawItems.First(t => t.Id == hc.Id).DoneAt = hd0.AddDays(-1).ToString("o");
        xs.Update(ha.Id, ha.Text, null, null);
        var heat = xs.DoneHistoryByDay();
        Check(heat[hd0].Count == 2 && heat[hd0.AddDays(-1)].Count == 1, "热力按日聚合且含已隐藏条目");
        var hstat = TodoStore.HeatStats(heat, hd0);
        Check(hstat.Total == baseStat.Total + 3 && hstat.Peak >= 2 && hstat.ActiveDays == baseStat.ActiveDays + 2
              && hstat.CurrentStreak == 2 && hstat.LongestStreak >= 2, "热力统计:累计/峰值/活跃/连续");
        var hd = xs.Add("heat-legacy")!;
        var hlive = xs.RawItems.First(t => t.Id == hd.Id);
        hlive.Done = true; hlive.DoneAt = null; hlive.Created = hd0.AddDays(-5).ToString("o");
        xs.Update(hd.Id, hd.Text, null, null);
        Check(xs.DoneHistoryByDay().ContainsKey(hd0.AddDays(-5)), "老数据无 DoneAt 回退 Created 日期");
        foreach (var hid in new[] { ha.Id, hb.Id, hc.Id, hd.Id }) xs.Remove(hid);

        // 重启往返:新字段不丢
        var xs2 = new TodoStore(xdir);
        var x1b = xs2.RawItems.First(t => t.Id == x1.Id);
        Check(x1b.CloseTag == "开发" && x1b.People.Count == 2 && x1b.Due != null
              && xs2.RawItems.First(t => t.Id == xr.Id).RemindedAt == null, "新字段跨重启往返不丢");

        // ---------- 手动修改总时长 ----------
        Check(RecordStore.TryParseDuration("1:30", out var du1) && Math.Abs(du1 - 90) < 0.01, "解析 1:30 = 90s");
        Check(RecordStore.TryParseDuration("1:30:00", out var du2) && Math.Abs(du2 - 5400) < 0.01, "解析 1:30:00 = 5400s");
        Check(RecordStore.TryParseDuration("90m", out var du3) && Math.Abs(du3 - 5400) < 0.01, "解析 90m");
        Check(RecordStore.TryParseDuration("1.5h", out var du4) && Math.Abs(du4 - 5400) < 0.01, "解析 1.5h");
        Check(RecordStore.TryParseDuration("45s", out var du5) && Math.Abs(du5 - 45) < 0.01, "解析 45s");
        Check(RecordStore.TryParseDuration("90", out var du6) && Math.Abs(du6 - 5400) < 0.01, "纯数字按分钟");
        Check(!RecordStore.TryParseDuration("abc", out _), "非法输入被拒");
        Check(!RecordStore.TryParseDuration("-5", out _), "负数被拒");
        Check(!RecordStore.TryParseDuration("1:99", out _), "秒位越界被拒");
        Check(!RecordStore.TryParseDuration("", out _), "空串被拒");

        var dirAd = TempDir();
        var sad = new RecordStore(dirAd);
        var rad = sad.Add("P-ad", "u");
        sad.ToggleStart(rad.Id); Thread.Sleep(1100); sad.ToggleStart(rad.Id); // 1 段 ~1s
        Check(sad.AdjustTotal(rad.Id, 3600)
           && Math.Abs(sad.Records[0].TotalSeconds(DateTime.Now) - 3600) < 1, "手动改为整 1h");
        sad.ToggleStart(rad.Id);
        Check(!sad.AdjustTotal(rad.Id, 7200), "进行中不允许修改");
        sad.ToggleStart(rad.Id);
        sad.ToggleStart(rad.Id); Thread.Sleep(1100); sad.ToggleStart(rad.Id); // 再来一段 ~1s
        sad.AdjustTotal(rad.Id, 1); // 目标低于其他段(1h):最后一段压到 0
        var radj = sad.Records.First(r => r.Id == rad.Id);
        Check(Math.Abs(radj.Sessions[^1].ElapsedSeconds(DateTime.Now)) < 0.01
           && Math.Abs(radj.TotalSeconds(DateTime.Now) - 3600) < 1, "目标过小时最后一段压到 0,总量保住其他段");
        var rempty = sad.Add("P-empty", "u");
        Check(sad.AdjustTotal(rempty.Id, 1800)
           && Math.Abs(sad.Records.First(r => r.Id == rempty.Id).TotalSeconds(DateTime.Now) - 1800) < 1,
           "无段记录补录 30m");
        Check(!sad.AdjustTotal("不存在", 60) && !sad.AdjustTotal(rad.Id, 0), "非法 id / 零时长被拒");
        sad.Dispose();
        var sad2 = new RecordStore(dirAd);
        Check(Math.Abs(sad2.Records.First(r => r.Id == rad.Id).TotalSeconds(DateTime.Now) - 3600) < 1
           && Math.Abs(sad2.Records.First(r => r.Id == rempty.Id).TotalSeconds(DateTime.Now) - 1800) < 1,
           "手动修改的时长跨重启持久");
        sad2.Dispose();

        Console.WriteLine(_fail == 0 ? "\n全部通过" : $"\n{_fail} 项失败");
        Environment.ExitCode = _fail == 0 ? 0 : 1;
    }
}
