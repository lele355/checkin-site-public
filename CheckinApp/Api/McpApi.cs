using CheckinApp.Data;
using CheckinApp.Services.Mcp;
using System.Security.Claims;
using System.Text.Json;

namespace CheckinApp.Api;

/// <summary>
/// MCP 服务端点（Streamable HTTP，手写最小实现，零新依赖）—— 2026-11-27。
///
/// POST /api/mcp  承载 JSON-RPC 2.0：initialize / tools/list / tools/call / ping / notifications/*。
/// GET  /api/mcp  给一句话自述（方便人肉探测）。
///
/// 鉴权：Authorization: Bearer cka1_…（API Key）。Cookie / App 登录令牌不放行 ——
/// MCP 是外部集成面，必须走带范围声明的 Key。工具级授权在 tools/call 内按
/// 「Key 数据范围 ∩ 读写级别」交集裁决（与 PermissionAuth 同源规则）；
/// 管理员 Key 可在工具参数里带 user_id 跨用户读写（也可用 X-User-Id 请求头，作用于整条连接）。
///
/// 协议版本：跟随客户端请求（支持 2025-06-18 / 2025-03-26 / 2024-11-05），不认识则回 2025-06-18。
/// </summary>
public static class McpApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/mcp", () => Results.Text(
            "Checkin MCP endpoint. Send JSON-RPC via POST (Authorization: Bearer cka1_…).",
            "text/plain"));
        app.MapPost("/api/mcp", HandleAsync);
    }

    private static async Task<IResult> HandleAsync(HttpContext ctx, AppDbContext db)
    {
        if (ctx.User.Identity?.AuthenticationType != "ApiKey")
            return ApiKit.Unauthorized("MCP 只接受 API Key（cka1_ 开头），请在设置页生成");

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        }
        catch (JsonException)
        {
            return ApiKit.Err("无效的 JSON-RPC 报文");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var hasId = root.TryGetProperty("id", out var idEl);
            var id = hasId ? idEl.Clone() : (JsonElement?)null;
            var method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
            var p = root.TryGetProperty("params", out var pEl) ? pEl : default;

            // 通知（无 id）：受理但不回包
            var isNotification = !hasId || method.StartsWith("notifications/", StringComparison.Ordinal);

            object? result = null;
            (int Code, string Message)? error = null;

            switch (method)
            {
                case "initialize":
                    result = Initialize(p);
                    break;
                case "ping":
                    result = new { };
                    break;
                case "tools/list":
                    result = new { tools = VisibleTools(ctx) };
                    break;
                case "tools/call":
                    result = CallTool(ctx, db, p);
                    break;
                case "notifications/initialized":
                case "notifications/cancelled":
                case "notifications/progress":
                    break;
                default:
                    if (!isNotification) error = (-32601, $"未知方法：{method}");
                    break;
            }

            if (isNotification) return Results.StatusCode(202);
            return error is { } e
                ? Results.Json(new { jsonrpc = "2.0", id, error = new { code = e.Code, message = e.Message } }, options: Json)
                : Results.Json(new { jsonrpc = "2.0", id, result }, options: Json);
        }
    }

    private static object Initialize(JsonElement p)
    {
        var requested = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("protocolVersion", out var v)
            ? v.GetString() : null;
        var version = requested is not null && Array.IndexOf(SupportedVersions, requested) >= 0
            ? requested : SupportedVersions[0];

        return new
        {
            protocolVersion = version,
            capabilities = new { tools = new { listChanged = false } },
            serverInfo = new { name = "checkin-mcp", title = "生活管理站", version = "1.0.0" },
            instructions = "乐酱的生活管理站数据接口。工具按 Key 数据范围授权；写操作需要 readwrite Key；"
                         + "管理员 Key 可在工具参数里带 user_id 读写任意用户数据。",
        };
    }

    // ---------- 工具可见性：按 Key 范围过滤（只让 AI 看见用得了的工具） ----------
    private static object VisibleTools(HttpContext ctx)
    {
        var (isAdmin, modules, rw) = ScopeOf(ctx);
        return McpToolCatalog.All
            .Where(t => Allowed(t, isAdmin, modules, rw))
            .Select(t => new { name = t.Name, description = t.Description, inputSchema = t.InputSchema });
    }

    private static bool Allowed(McpToolDef t, bool isAdmin, string[] modules, bool rw)
    {
        if (t.AdminOnly) return isAdmin;
        if (isAdmin) return true;
        return Array.IndexOf(modules, t.Perm) >= 0 && (!t.Write || rw);
    }

    private static (bool IsAdmin, string[] Modules, bool ReadWrite) ScopeOf(HttpContext ctx)
    {
        var isAdmin = ctx.User.FindFirstValue("key_admin") == "1";
        var modules = (ctx.User.FindFirstValue("key_modules") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rw = ctx.User.FindFirstValue("key_access") == "readwrite";
        return (isAdmin, modules, rw);
    }

    // ---------- 工具调用 ----------
    private static object CallTool(HttpContext ctx, AppDbContext db, JsonElement p)
    {
        var name = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var args = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
            ? a : default;

        var tool = McpToolCatalog.Find(name);
        if (tool is null) return ErrorResult($"未知工具：{name}");

        var (isAdmin, modules, rw) = ScopeOf(ctx);
        if (!Allowed(tool, isAdmin, modules, rw))
            return ErrorResult(tool.Write && !rw && Array.IndexOf(modules, tool.Perm) >= 0
                ? "这枚 Key 是只读的，不能执行写操作"
                : "超出这枚 Key 的数据范围");

        // 数据面归属：管理员 Key 可用 user_id 参数指定目标用户（覆盖 X-User-Id 头）
        var uid = ApiKit.MeId(ctx);
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("user_id", out var uEl))
        {
            if (!isAdmin) return ErrorResult("只有管理员 Key 可以指定 user_id");
            if (!uEl.TryGetInt32(out var target) || target <= 0
                || !db.Users.Any(u => u.Id == target && u.IsActive))
                return ErrorResult("user_id 指定的用户不存在或已停用");
            uid = target;
        }

        try
        {
            var output = tool.Handler(db, new McpCall(uid, args));
            return new
            {
                content = new[] { new { type = "text", text = JsonSerializer.Serialize(output, Json) } },
                isError = false,
            };
        }
        catch (McpToolException ex)
        {
            return ErrorResult(ex.Message);
        }
        catch (Exception)
        {
            return ErrorResult("工具执行出错，请稍后重试");
        }
    }

    private static object ErrorResult(string message) => new
    {
        content = new[] { new { type = "text", text = message } },
        isError = true,
    };
}
