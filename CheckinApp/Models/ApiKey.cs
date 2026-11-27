namespace CheckinApp.Models;

/// <summary>
/// 外部集成 API Key —— 给 MCP 客户端 / 脚本等「非 App」的第三方接入用（2026-11-27）。
///
/// 与 <see cref="ApiToken"/>（App 登录令牌）的区别：
///   · ApiToken = 设备登录态，等价于本人，权限 = 用户角色全集；
///   · ApiKey  = 集成凭证，自带最小授权范围（读写级别 + 数据模块），可单独吊销、可审计。
///
/// 有效权限 = Key 范围 ∩ 用户角色权限 ∩ 读写级别（三者交集，Key 永远不能提权）。
/// 库里只存 SHA-256 哈希（跟密码同理）；明文仅在生成那一刻显示一次。
///
/// 扩展性：Modules 存权限码 JSON 数组，新模块的权限码（PermissionCatalog 登记后）
/// 自动进入可勾选范围，无需为此表做迁移。
/// </summary>
public class ApiKey
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User? User { get; set; }

    /// <summary>用途命名，如「小爱同学」「WorkBuddy」</summary>
    public required string Name { get; set; }

    /// <summary>SHA-256(明文key) 的十六进制小写</summary>
    public required string TokenHash { get; set; }

    /// <summary>读写级别：read = 只读；readwrite = 读写</summary>
    public string Access { get; set; } = "read";

    /// <summary>数据范围：权限码 JSON 数组，如 ["schedule.use","memo.use"]</summary>
    public string Modules { get; set; } = "[]";

    /// <summary>
    /// 管理员全数据通道：true 时可带 X-User-Id 模拟任意用户读写其全部数据（需持有 admin.data 权限）。
    /// 慎开：仅管理员角色可用，创建即 readwrite + 全模块。
    /// </summary>
    public bool IsAdmin { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>最近使用时间（校验时顺带刷新）</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>主动吊销（改名不影响；吊销即刻失效）</summary>
    public bool Revoked { get; set; }

    /// <summary>过期时间；null = 永不过期（个人自用默认，靠手动吊销收口）</summary>
    public DateTime? ExpiresAt { get; set; }
}
