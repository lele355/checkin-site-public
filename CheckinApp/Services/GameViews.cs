using CheckinApp.Api;
using CheckinApp.Models;

namespace CheckinApp.Services;

/// <summary>
/// 快照唯一出口 —— 公共信封 + per-game state 组装。
/// 军旗视角过滤在这层（新红线 #24：禁止全量下发再前端遮盖）。
/// </summary>
public static class GameViews
{
    /// <summary>组装一局的全量快照（公共信封 + per-game state）</summary>
    public static object Snap(GameRoom r, int uid)
    {
        var engine = GameEngines.Get(r.GameKey);
        var evs = GameEvents.Parse(r.MovesJson);
        var mySide = MySide(r, uid);
        var iAmHost = r.HostUserId == uid;
        var oppSeen = iAmHost ? r.GuestSeenAt : r.HostSeenAt;
        var oppName = iAmHost ? r.Guest?.DisplayName ?? "" : r.Host?.DisplayName ?? "";
        var myName = iAmHost ? r.Host?.DisplayName ?? "" : r.Guest?.DisplayName ?? "";
        var isAi = r.AiLevel > 0 && r.GuestUserId is null;

        var now = DateTime.UtcNow;
        var finished = r.Status == "finished";

        // per-game state
        var state = engine.BuildState(evs, r, mySide, finished);

        // 兼容投影：move 事件的旧格式 [{x,y,s}]（五子棋客户端零改动，下版删）
        var legacyMoves = GameEvents.ToLegacyMoves(evs);
        var lastMove = legacyMoves.Count == 0 ? null : legacyMoves[^1];

        // 重建换房握手（设置重建层改动 → 一键重建）：随快照下发，客户端无需额外轮询通道
        object? rebuild = null;
        {
            var ask = evs.LastOrDefault(e => e.t == "rebuildAsk");
            var vote = evs.LastOrDefault(e => e.t == "rebuildVote");
            var done = evs.LastOrDefault(e => e.t == "rebuildDone");
            var cancel = evs.LastOrDefault(e => e.t == "rebuildCancel");
            if (ask is not null && done is null && cancel is null)
            {
                rebuild = new
                {
                    askSide = ask.s,
                    vote = vote?.v,          // null=未表态 / 1=同意 / 0=拒绝
                };
            }
            else if (done is not null)
            {
                rebuild = new { askSide = ask?.s ?? 0, vote = (int?)1, doneId = done.v };
            }
        }

        // 【2026-12-04 中期整理修】旁观者口径统一：网页 Play 页明确支持旁观（状态文案里有
        //   「你在旁观这一局」），所以旁观是**功能**不是漏洞；但旁观者不该拿到两样东西：
        //   · code —— 房间码拿到就能 POST /join 闯进对局；
        //   · opponentOnline —— 对方是否在线属于隐私。
        //   棋盘与棋局（state / moves）仍然可见 —— 旁观本来就是看人下棋，
        //   而暗子已由 ArmyChessRules/FanqiRules 的 BuildState 做了视角过滤。
        //   这样网页与 API 口径一致，不必在两处各写一套围栏。
        var canJoinNow = r.Status == "waiting" && mySide == 0 && r.GuestUserId is null && r.AiLevel == 0;
        var isBystander = mySide == 0 && !canJoinNow;

        return new
        {
            id = r.Id,
            code = isBystander ? "" : r.Code,
            gameKey = r.GameKey,
            status = r.Status,
            hostSide = r.HostSide,
            hostId = r.HostUserId,
            hostName = r.Host?.DisplayName ?? "",
            guestId = r.GuestUserId ?? 0,
            guestName = isAi ? "AI" : r.Guest?.DisplayName ?? "",
            isAi,
            aiLevel = r.AiLevel,
            turn = r.Turn,
            winner = r.Winner,
            resultReason = r.ResultReason,
            revision = r.Revision,
            size = r.Size,                 // 快照顶层透出（App GameRoomDto.size 消费；缺字段会恒渲染 15 路）
            forbidden = r.Forbidden,
            moveTimeoutSec = r.MoveTimeoutSec,
            totalTimeoutSec = r.TotalTimeoutSec,
            moveRemainMs = GameClock.MoveRemainMs(r, now),
            myRemainMs = GameClock.RemainMs(r, mySide, now),
            oppRemainMs = GameClock.RemainMs(r, mySide == 0 ? 0 : engine.Other(mySide), now),
            hostUsedMs = r.HostUsedMs,
            guestUsedMs = r.GuestUsedMs,
            // 兼容投影（旧客户端读这几个字段）
            moves = legacyMoves.Select(m => new { x = m.x, y = m.y, s = m.s }).ToList(),
            moveCount = legacyMoves.Count,
            lastMove = lastMove is null ? null : new { x = lastMove.x, y = lastMove.y, s = lastMove.s },
            mySide,
            myName,
            opponentName = isAi ? "AI" : oppName,
            opponentOnline = !isBystander && (isAi || (oppSeen is not null && (now - oppSeen.Value).TotalSeconds < 20)),
            myTurn = r.Status == "playing" && mySide != 0 && r.Turn == mySide,
            canJoin = canJoinNow,
            rebuild,
            state,
            createdAt = ApiKit.StampUtc(r.CreatedAt),
            updatedAt = ApiKit.StampUtc(r.UpdatedAt),
        };
    }

    /// <summary>我在这一局执哪一方（房主执 hostSide，客人执另一方）</summary>
    public static int MySide(GameRoom r, int uid)
    {
        return r.HostUserId == uid ? r.HostSide
            : r.GuestUserId == uid ? GameEngines.Get(r.GameKey).Other(r.HostSide)
            : 0;
    }
}
