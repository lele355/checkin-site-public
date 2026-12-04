using CheckinApp.Data;
using CheckinApp.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using System.Net.Sockets;

namespace CheckinApp.Services;

public record SyncOutcome(bool Ok, int NewCount, string Error);
public record BodyOutcome(bool Ok, string Text, string Error);

/// <summary>
/// 邮件同步服务 —— IMAP 拉信（MailKit）。核心设计：拉取与展示解耦，
/// 页面只读 SQLite 缓存，IMAP 是独立通道（同步失败页面照常能读已缓存的信）。
/// 第一期只收信（INBOX）；发信/文件夹/已读双向同步放第二期。
/// </summary>
public class EmailSyncService(AppDbContext db, EmailCrypto crypto)
{
    // 全局串行：2核2G 小机别同时开一堆 IMAP 连接；同步本身很快（只拉信头）
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>同步一个账号：拉 INBOX 新信头入库。错误记账号 LastSyncError，绝不抛给页面。</summary>
    public async Task<SyncOutcome> SyncAsync(int accountId, int userId, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        EmailAccount? ac = null;
        try
        {
            ac = await db.EmailAccounts.FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId, ct);
            if (ac is null) return new(false, 0, "账号不存在");
            if (string.IsNullOrEmpty(ac.AuthCodeEnc)) return await FailAsync(ac, "还没填授权码，请先在账号管理里编辑补上");
            string authCode;
            try { authCode = crypto.Decrypt(ac.AuthCodeEnc); }
            catch { return await FailAsync(ac, "授权码解密失败（加密密钥变更过），请重新填写授权码"); }

            using var client = new ImapClient();
            client.Timeout = 15000;
            await client.ConnectAsync(ac.ImapHost, ac.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            // ⚠️ 网易（163 / 126 / yeah）强制要求 IMAP ID 命令：登录前先自报客户端，
            // 否则直接拒绝：「Unsafe Login. Please contact kefu@188.com」。
            // QQ / Gmail 不强制，但发了也无害，所以全平台统一发。
            try
            {
                await client.IdentifyAsync(new ImapImplementation
                {
                    Name = "CheckinApp",
                    Version = "1.0",
                    Vendor = "anlele",
                    SupportUrl = "https://example.com",
                }, ct);
            }
            catch
            {
                // 不支持 ID 扩展的服务器会抛 NotSupported —— 忽略，继续登录
            }
            await client.AuthenticateAsync(ac.Address, authCode, ct);
            var inbox = client.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

            // UIDVALIDITY = 服务器邮箱指纹：变了说明服务器重建过邮箱，本地缓存作废重拉
            var uidv = (long)inbox.UidValidity;
            if (ac.UidValidity != 0 && uidv != 0 && ac.UidValidity != uidv)
            {
                db.EmailMessages.RemoveRange(db.EmailMessages.Where(m => m.AccountId == ac.Id));
                await db.SaveChangesAsync(ct);
            }
            ac.UidValidity = uidv;

            var maxUid = await db.EmailMessages.Where(m => m.AccountId == ac.Id)
                .Select(m => (long?)m.Uid).MaxAsync(ct) ?? 0;
            var next = (long)(inbox.UidNext?.Id ?? 0u);

            // 同步范围：每账号可覆盖（SyncDays / SyncCount），没填就用全局默认
            var (syncDays, syncCount) = ResolveScope(db, ac);
            // ⚠️ 直接从「最新的 syncCount 个 UID」开始，不要先把几千个 UID 全建出来再截断
            var uids = new List<UniqueId>();
            var firstUid = Math.Max(Math.Max(maxUid + 1, 1), (long)next - syncCount);
            for (var u = firstUid; u < next; u++) uids.Add(new UniqueId((uint)u));
            var cutoff = DateTime.UtcNow.AddDays(-syncDays);

            var added = 0;
            // ⚠️ 分批 Fetch（每批 10 封）：一次拉 40 封会在内存里同时堆 40 个 summary，
            // 遇上超大邮件就是 OutOfMemoryException（2G 小机器）。分批后峰值降 3/4，边拉边入库。
            const int batchSize = 10;
            for (var bi = 0; bi < uids.Count; bi += batchSize)
            {
                var batch = uids.Skip(bi).Take(batchSize).ToList();
                // ⚠️ 不拉 BodyStructure：复杂邮件（多层 MIME、内嵌图片）的结构本身就能吃几十 MB。
                // 附件判断改用 Size 粗略估计（下面 HasAttachment）。
                // ⚠️ 绝不要 MessageSummaryItems.PreviewText：有的服务器（网易企业邮箱）
                // 会返回很长的预览甚至整封正文，MimeKit 解析响应时就整段进内存，
                // 事后截断来不及 —— 这正是 edu 邮箱 OOM 而 QQ 没事的原因。
                // 摘要改用 Subject（Envelope 自带，很轻）。
                // ⚠️ 传的是 batch 不是 uids —— 2026-12-04 中期整理修：
                //    原来这行传的是全量 uids，于是「分批」只是空转：每批都把全部 UID 拉一遍、
                //    再把全部摘要 Add 进 db.EmailMessages，第 2 批起就撞 (AccountId,Folder,Uid) 唯一索引
                //    → DbUpdateException → 整次同步失败并写 LastSyncError。也就是说只要一次有 >10 封新信，
                //    手动同步、网页同步、后台定时同步三条路径全部废掉；added 计数还被放大 n/10 倍。
                //    传 batch 后各批 UID 互不重叠，分批才真的成立（内存峰值也随之降下来）。
                var summaries = await inbox.FetchAsync(batch,
                    MessageSummaryItems.Flags | MessageSummaryItems.Envelope |
                    MessageSummaryItems.InternalDate | MessageSummaryItems.Size, ct);
                foreach (var s in summaries)
                {
                    // 超出时间范围的旧信不落库（取到才过滤：UID 范围本身不知道日期）
                    if (s.Date.DateTime < cutoff) continue;
                    var env = s.Envelope;
                    var from = env?.From?.FirstOrDefault() as MailboxAddress;
                    var to = env?.To?.FirstOrDefault() as MailboxAddress;
                    db.EmailMessages.Add(new EmailMessage
                    {
                        AccountId = ac.Id,
                        UserId = ac.UserId,
                        Folder = "INBOX",
                        Uid = s.UniqueId.Id,
                        MessageId = env?.MessageId ?? "",
                        FromName = from?.Name ?? "",
                        FromAddress = from?.Address ?? "",
                        ToAddress = to?.Address ?? "",
                        Subject = string.IsNullOrWhiteSpace(env?.Subject) ? "(无主题)" : env!.Subject!,
                        // 摘要就用主题（省一次网络往返 + 省内存）；正文点开信时再拉
                        Snippet = "",
                        SentAt = env?.Date?.UtcDateTime ?? s.InternalDate?.UtcDateTime ?? DateTime.UtcNow,
                        IsRead = s.Flags?.HasFlag(MessageFlags.Seen) ?? false,
                        HasAttachment = HasAttachment(s.Size ?? 0),
                        SizeBytes = s.Size ?? 0,
                        FetchedAt = DateTime.UtcNow,
                    });
                    added++;
                }
                await db.SaveChangesAsync(ct);
            }

            ac.LastSyncAt = DateTime.UtcNow;
            ac.LastSyncError = "";
            await db.SaveChangesAsync(ct);

            // 【2026-12-04 站主要求】每个邮箱本地最多留最新 100 封，超出直接删。
            // 邮件正文按需拉取（点开才拉），但摘要行本身也占库：10 人站 × 每账号几百封会
            // 把 SQLite 撑大、列表查询变慢，而旧信在服务端本来就能重新拉。
            // 只删本账号 INBOX 的最旧若干封，保留最新 MaxStoredMessages 封。
            await TrimOldMessagesAsync(db, ac, ct);
            await client.DisconnectAsync(true, ct);
            return new(true, added, "");
        }
        catch (AuthenticationException)
        {
            return ac is null ? new(false, 0, "账号不存在") : await FailAsync(ac, "授权码不正确，或邮箱没开 IMAP 服务（去邮箱设置里开启并生成授权码）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(false, 0, "同步已取消");
        }
        catch (Exception ex)
        {
            return ac is null ? new(false, 0, "账号不存在") : await FailAsync(ac, "连接失败：" + Friendly(ex));
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>拉正文（首次阅读时调用）：整封信下来取纯文本，缓存进 BodyText。</summary>
    public async Task<BodyOutcome> FetchBodyAsync(int messageId, int userId, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        EmailAccount? ac = null;
        try
        {
            var msg = await db.EmailMessages.Include(m => m.Account)
                .FirstOrDefaultAsync(m => m.Id == messageId && m.UserId == userId, ct);
            if (msg?.Account is null) return new(false, "", "邮件不存在");
            if (!string.IsNullOrEmpty(msg.BodyText)) return new(true, msg.BodyText, "");
            ac = msg.Account;
            if (string.IsNullOrEmpty(ac.AuthCodeEnc)) return new(false, "", "还没填授权码，无法拉取正文");

            string authCode;
            try { authCode = crypto.Decrypt(ac.AuthCodeEnc); }
            catch { return new(false, "", "授权码解密失败，请重新填写授权码"); }

            using var client = new ImapClient();
            client.Timeout = 15000;
            await client.ConnectAsync(ac.ImapHost, ac.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(ac.Address, authCode, ct);
            await client.Inbox.OpenAsync(FolderAccess.ReadOnly, ct);

            var mime = await client.Inbox.GetMessageAsync(new UniqueId((uint)msg.Uid), ct);
            var body = mime.TextBody ?? "";
            if (string.IsNullOrWhiteSpace(body) && !string.IsNullOrEmpty(mime.HtmlBody))
            {
                // 【2026-12-04 中期整理修】顺序反了：原来先 ToPlainText 跑完 5 条正则、才做 100KB 截断 ——
                // 一封几十 MB 的 HTML 邮件会先被完整转换一遍（中间态字符串是原文的数倍），2G 小机器直接 OOM。
                // 截断必须**在转换之前**，把喂给正则的输入量先卡死。
                // 200KB 是给「标签膨胀」留的余量：HTML 标签比纯文本多得多，
                // 200KB 的 HTML 转成纯文本通常远小于 100KB，最后那道 100KB 截断仍然生效。
                var html = mime.HtmlBody;
                if (html.Length > 200_000) html = html[..200_000];
                body = ToPlainText(html);
            }
            body = body.Trim();
            if (body.Length > 100_000) body = body[..100_000] + "\n\n…（正文过长，已截断）";

            msg.BodyText = body;
            if (string.IsNullOrEmpty(msg.Snippet))
            {
                var snip = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
                msg.Snippet = snip.Length > 120 ? snip[..120] : snip;
            }
            await db.SaveChangesAsync(ct);
            await client.DisconnectAsync(true, ct);
            return new(true, body, "");
        }
        catch (AuthenticationException)
        {
            return new(false, "", "授权码不正确，或邮箱没开 IMAP 服务");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(false, "", "拉取已取消");
        }
        catch (Exception ex)
        {
            return new(false, "", "连接失败：" + Friendly(ex));
        }
        finally
        {
            Gate.Release();
        }
    }

    // ---------------- 内部小工具 ----------------

    private async Task<SyncOutcome> FailAsync(EmailAccount ac, string error)
    {
        ac.LastSyncError = error;
        await db.SaveChangesAsync();
        return new(false, 0, error);
    }

    /// <summary>正文摘要拉取的大小上限：超过这个就不拉了（预览留空）。</summary>
    private const long SnippetBodyLimit = 32 * 1024L;

    private static async Task<string> TrySnippetAsync(IMailFolder inbox, IMessageSummary s, CancellationToken ct)
    {
        try
        {
            // ① 服务器给的 PREVIEW 扩展是免费的，优先用
            var text = s.PreviewText ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                // ② 没有 PREVIEW 才拉正文 —— 这一步是同步里最贵的：
                //    每封邮件要多 1~2 次 IMAP 往返，几 MB 的 HTML 邮件还会让 GC 短时暴涨。
                //    所以超过 SnippetBodyLimit 的正文**不拉**，摘要留空即可（用户点开信还有全文）。
                if (s.TextBody is { } tpart && BodySize(tpart) <= SnippetBodyLimit
                    && await inbox.GetBodyPartAsync(s.UniqueId, tpart, ct) is TextPart tp)
                    text = tp.Text ?? "";
                if (string.IsNullOrWhiteSpace(text) && s.HtmlBody is { } hpart && BodySize(hpart) <= SnippetBodyLimit
                    && await inbox.GetBodyPartAsync(s.UniqueId, hpart, ct) is TextPart hp)
                    text = hp.Text ?? "";
            }
            text = ToPlainText(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
            return text.Length > 120 ? text[..120] : text;
        }
        catch { return ""; }
    }

    /// <summary>正文块声明的大小（服务器给的估计值）。拿不到就返回 0（当小处理）。</summary>
    private static long BodySize(BodyPart part) =>
        part is BodyPartBasic b ? b.Octets : 0L;

    /// <summary>
    /// 有没有附件：为了省内存不拉 BodyStructure，只能按邮件大小粗估
    /// （> 100KB 的通常带附件或大图）。精确判断要在读信时才做。
    /// </summary>
    private static bool HasAttachment(long sizeBytes) => sizeBytes > 100 * 1024;

    /// <summary>HTML → 纯文本：去标签解实体。正文只以纯文本呈现，天然免疫邮件里的 XSS。</summary>
    /// <summary>
    /// 正则全部预编译 + NonBacktracking（2026-12-04 中期整理修）。
    ///
    /// 【为什么要改】原来 5 条正则是每次调用现编的（Regex 内部有缓存但不保证命中），且都没开
    /// NonBacktracking。第一条 `&lt;(script|style)[\s\S]*?&lt;/\1&gt;` 同时用了**反向引用 + 懒惰量词**：
    /// 攻击者构造 `&lt;script&gt;` + 大量 `&lt;/script`（故意不闭合 `&gt;`）就能触发灾难性回溯，
    /// 一封几十 MB 的邮件能让 2G 小机器的 CPU 跑满几十分钟。
    /// NonBacktracking 保证线性时间复杂度，代价是不支持反向引用 —— 所以第一条改成两条
    /// 「各自匹配」的等价写法（script 与 style 分开），语义一样但没有反向引用。
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex RxScript = new(
        @"<script[\s\S]*?</script\s*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex RxStyle = new(
        @"<style[\s\S]*?</style\s*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex RxBreaks = new(
        @"<br\s*/?>|</p>|</div>|</tr>|</h[1-6]>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex RxTags = new(
        @"<[^>]+>", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex RxSpaces = new(
        @"[ \t　]+", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    private static readonly System.Text.RegularExpressions.Regex RxBlankLines = new(
        @"\n{3,}", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    public static string ToPlainText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var t = RxScript.Replace(html, " ");
        t = RxStyle.Replace(t, " ");
        t = RxBreaks.Replace(t, "\n");
        t = RxTags.Replace(t, " ");
        t = System.Net.WebUtility.HtmlDecode(t);
        t = RxSpaces.Replace(t, " ");
        t = RxBlankLines.Replace(t, "\n\n");
        return t.Trim();
    }


    /// <summary>
    /// 同步范围解析：账号自己的设置优先（SyncDays / SyncCount &gt; 0），没设就用全局默认；
    /// 全局默认也没改过就用内置值（7 天 / 40 封）。
    /// </summary>
    public static (int Days, int Count) ResolveScope(AppDbContext db, EmailAccount ac)
    {
        // 默认 20 封：2G 小机器上宁可少拉、勤同步，也不要一次拉太多导致 OOM
        const int fallbackDays = 7, fallbackCount = 20;
        var days = ac.SyncDays > 0 ? ac.SyncDays : ReadInt(db, "email.sync-days", fallbackDays);
        var count = ac.SyncCount > 0 ? ac.SyncCount : ReadInt(db, "email.sync-count", fallbackCount);
        return (days, count);
    }

    private static int ReadInt(AppDbContext db, string key, int d)
    {
        var row = db.AppSettings.FirstOrDefault(x => x.Key == key);
        return row is not null && int.TryParse(row.Value, out var v) && v > 0 ? v : d;
    }

    private static string Friendly(Exception ex) => ex switch
    {
        SocketException or TimeoutException or IOException =>
            "网络不通或服务器无响应（Gmail 等海外邮箱从国内服务器常常连不上）",
        ServiceNotConnectedException => "IMAP 连接中断",
        _ => ex.Message,
    };

    /// <summary>
    /// 每个邮箱本地最多保留的邮件数（2026-12-04 站主要求：上限 100 封，多的直接删）。
    /// 同时也是全局同步范围 sync-count 的上限 —— 同步得再多，库里也只留这么多。
    /// </summary>
    public const int MaxStoredMessages = 100;

    /// <summary>
    /// 删掉本账号 INBOX 里超出上限的最旧邮件。
    ///
    /// 为什么敢直接删：邮件正文本来就是「点开才拉」（不在库里），库里只有信头摘要；
    /// 旧信在服务端始终能重新拉回来。所以删旧行不丢数据，只是不占库。
    /// 按 SentAt 倒序保留最新 N 封 —— 用 Id 兜底排序，防止同秒多封时顺序不稳。
    /// </summary>
    private static async Task TrimOldMessagesAsync(AppDbContext db, EmailAccount ac, CancellationToken ct)
    {
        var keepIds = await db.EmailMessages
            .Where(m => m.AccountId == ac.Id && m.Folder == "INBOX")
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id)
            .Select(m => m.Id)
            .Take(MaxStoredMessages)
            .ToListAsync(ct);

        var keepSet = keepIds.ToHashSet();
        var old = await db.EmailMessages
            .Where(m => m.AccountId == ac.Id && m.Folder == "INBOX" && !keepSet.Contains(m.Id))
            .ToListAsync(ct);

        if (old.Count == 0) return;
        db.EmailMessages.RemoveRange(old);
        await db.SaveChangesAsync(ct);
    }
}
