using CheckinApp.Data;
using CheckinApp.Services;

namespace CheckinApp.Services;

/// <summary>
/// 情侣域 —— 「情侣」大类的数据共享边界（2026-11-02 站主规划）。
/// 成员 = 持有 couples.view 权限的用户（内置「情侣」角色，≤2 人）。
/// 情侣大类（情侣空间/心情/排便/提问/总结/经期）内双方数据相互可见、可记。
/// </summary>
public class CoupleScope(AppDbContext db, CurrentUser me)
{
    private readonly AppDbContext _db = db;
    private readonly CurrentUser _me = me;

    /// <summary>情侣域成员 UserId 集合 —— 只认「情侣」角色（2026-11-02 站主定：就现有两人，管理员不混入）。</summary>
    public List<int> MemberUids()
    {
        return _db.Users
            .Where(u => u.IsActive && u.Role != null && u.Role.Name == "情侣")
            .Select(u => u.Id)
            .ToList();
    }

    /// <summary>对方 UserId（无则 null）。</summary>
    public int? PartnerUid()
    {
        if (_me.UserId is not int uid) return null;
        var other = MemberUids().Where(x => x != uid).ToList();
        return other.Count > 0 ? other[0] : null;
    }

    /// <summary>uid 是否情侣域成员（写操作校验用）。</summary>
    public bool IsMember(int uid) => MemberUids().Contains(uid);

    /// <summary>
    /// **当前登录者**自己是不是情侣域成员 —— 情侣域端点的入口围栏。
    ///
    /// 【2026-12-04 中期整理补】IsMember(uid) 回答的是「uid 是不是情侣」，
    /// 不回答「你是不是」—— 少了这一问，任何拿到 couples.view 的人（哪怕根本不是那两个人）
    /// 都能读/写情侣域全部数据：经期、心情、排便、提问、月度总结。
    /// 设计口径是「仅限指定两人，管理员不混入」，所以凡是不按 UserId 过滤的端点
    /// （如 CoupleMonthlySummary 本身没有 UserId 列，是双方共享的）都必须靠这个方法把关。
    /// </summary>
    public bool SelfIsMember() => _me.UserId is int uid && IsMember(uid);
}
