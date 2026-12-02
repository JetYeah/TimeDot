using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace TimeDot.Core;

/// <summary>
/// 周报 AI 汇总:OpenAI 兼容 chat/completions 调用(默认智谱 GLM)。
/// 纯数据层:组 prompt 与发请求分离,prompt 可单测;密钥由调用方传入,不落代码。
/// </summary>
public static class AiReport
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>把本周完成清单组成用户 prompt:按 运维→运营→开发 分组,
    /// 每条带完成时刻/相关人员/标签;周范围写在开头供模型落款。</summary>
    public static string BuildPrompt(IReadOnlyList<TodoItem> done, DateTime weekStart, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"本周范围：{weekStart:yyyy-MM-dd}（周一）至 {now:yyyy-MM-dd}。");
        sb.AppendLine($"本周共完成 {done.Count} 条待办，清单如下：");
        foreach (var tag in TodoStore.CloseTags.Concat(new[] { "" }))
        {
            var group = done.Where(t => (t.CloseTag ?? "") == tag).ToList();
            if (group.Count == 0) continue;
            sb.AppendLine($"【{(tag.Length > 0 ? tag : "未分类")}】");
            foreach (var t in group)
            {
                var when = DateTime.TryParse(t.DoneAt ?? t.Created, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var dt) ? dt.ToString("MM-dd HH:mm") : "";
                var people = t.People.Count > 0 ? "，相关：" + string.Join("、", t.People) : "";
                var tags = t.Tags.Count > 0 ? "，标签：" + string.Join("、", t.Tags) : "";
                sb.AppendLine($"- {t.Text}（完成于 {when}{people}{tags}）");
            }
        }
        return sb.ToString();
    }

    /// <summary>系统提示:约束模型只依据清单归纳,不编造、不输出 Markdown 标题。</summary>
    public const string SystemPrompt =
        "你是一名工作周报助手。根据用户提供的本周已完成事项清单，写一份简洁的中文周报：" +
        "按运维、运营、开发三类归纳（没有的类别省略），突出成果与价值，语言务实不浮夸；" +
        "结尾可用一句话总结。只依据清单内容，不得编造未出现的事项；" +
        "直接输出纯文本（可用「一、二、」或短横线分节），不要使用 Markdown 标题符号。";

    /// <summary>请求生成周报。成功返回 (true, 周报文本);失败返回 (false, 可展示的错误文案)。
    /// endpoint 为接口前缀(如 https://open.bigmodel.cn/api/coding/paas/v4),自动拼 /chat/completions。</summary>
    public static async Task<(bool Ok, string Text)> GenerateAsync(
        string endpoint, string model, string apiKey, string userPrompt)
    {
        var url = endpoint.Trim().TrimEnd('/') + "/chat/completions";
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = userPrompt },
            },
        }, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey.Trim());
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        try
        {
            using var resp = await Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return (false, $"请求失败（HTTP {(int)resp.StatusCode}）：{TrimError(body)}");
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString();
            return string.IsNullOrWhiteSpace(content)
                ? (false, "AI 返回了空内容，请重试")
                : (true, content.Trim());
        }
        catch (TaskCanceledException)
        {
            return (false, "请求超时（60 秒），请检查网络后重试");
        }
        catch (HttpRequestException ex)
        {
            return (false, "网络错误：" + ex.Message);
        }
        catch (Exception ex)
        {
            return (false, "响应解析失败：" + ex.Message);
        }
    }

    /// <summary>从错误响应体里尽量抽出 error.message(OpenAI 兼容格式);抽不出给截断原文。</summary>
    private static string TrimError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() : err.GetRawText();
                if (!string.IsNullOrWhiteSpace(msg)) return msg.Length <= 160 ? msg : msg[..160] + "…";
            }
        }
        catch { /* 非 JSON 错误体走截断原文 */ }
        var s = body.Trim();
        return s.Length <= 160 ? s : s[..160] + "…";
    }
}