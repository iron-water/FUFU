using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Amadeus.Telegram;

public enum TelegramDirectReason
{
    None,
    Mention,
    Reply,
    Name,
}

public sealed record TelegramCommandInvocation(
    long ChatId,
    long MessageId,
    long SenderId,
    bool IsBot,
    bool HasSenderChat,
    string Command,
    string Arguments,
    string? MentionedBot);

public enum TelegramSamplingState
{
    Idle,
    Busy,
    Cooldown,
    Stopping,
}

/// <summary>
/// 路由与防骚扰引擎（融合 01/02/03/04/05/06/07 全部规则）：
/// - 白名单快筛 + 首次见到未知群只记一次日志（jingmei）；
/// - 噪声顺手做 O(1) 活跃度记账（quote-bot）；
/// - 点名判定：mention / bot_command(@bot) / text_mention / CJK 邻接 @bot（Diana）/ reply(按数字 ID)/ name（ASCII 词界）；
/// - 可重放 HMAC-SHA256 概率抽样 + 30s 冷却 + 10 分钟 25% 发言占比门控（jingmei）；
/// - 默认封死 bot→bot 互聊循环（02/04）；
/// - 严谨的 bot_command 解析（安全处理多个 @ 与大小写，修复 AstrBot bug）；
/// - 4 范围 setMyCommands + SHA-256 哈希去重（kmua/AstrBot）。
/// </summary>
public sealed class TelegramRouter
{
    private readonly TelegramOptions _options;
    private readonly TelegramArchiveStore _archive;
    private readonly TelegramLog _log;
    private readonly Lock _gate = new();
    private readonly HashSet<long> _loggedUnlistedChats = [];
    private readonly Dictionary<long, Queue<(long UserId, long AtSec)>> _recentActivity = [];
    private readonly byte[] _samplingKey;

    public TelegramRouter(TelegramOptions options, TelegramArchiveStore archive, TelegramLog? log = null, byte[]? samplingSecret = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(archive);
        _options = options;
        _archive = archive;
        _log = log ?? new TelegramLog();
        _samplingKey = samplingSecret is { Length: > 0 } ? [.. samplingSecret] : RandomNumberGenerator.GetBytes(32);
    }

    public bool IsChatAllowed(TelegramNormalizedEvent ev)
    {
        if (ev.Kind is TelegramUpdateKind.ChannelPost or TelegramUpdateKind.EditedChannelPost)
            return _options.AllowChannelPosts && _options.AllowedGroupIds.Contains(ev.ChatId);

        if (ev.IsPrivate)
        {
            if (_options.AllowAllPrivateUsers) return true;
            if (_options.OwnerUserId > 0 && ev.SenderId == _options.OwnerUserId) return true;
            return ev.SenderId is { } uid && _options.AllowedPrivateUserIds.Contains(uid);
        }

        if (ev.ChatType == "group" && !_options.AllowBasicGroups) return false;
        if (ev.IsGroupLike)
        {
            if (_options.AllowedGroupIds.Contains(ev.ChatId)) return true;
            bool firstSight;
            lock (_gate) firstSight = _loggedUnlistedChats.Add(ev.ChatId);
            if (firstSight)
                _log.Info("telegram_router", "unlisted_chat", new Dictionary<string, object?> { ["category"] = "unlisted", ["chat_id"] = ev.ChatId });
            return false;
        }

        return false;
    }

    public void RecordActivity(long chatId, long userId, long atUnixSeconds)
    {
        lock (_gate)
        {
            if (_recentActivity.Count > 256 && !_recentActivity.ContainsKey(chatId))
                _recentActivity.Remove(_recentActivity.Keys.First());
            if (!_recentActivity.TryGetValue(chatId, out var q))
                _recentActivity[chatId] = q = new Queue<(long, long)>();
            var cutoff = atUnixSeconds - 300;
            while (q.TryPeek(out var head) && head.AtSec < cutoff) q.Dequeue();
            if (q.Count >= 256) q.Dequeue();
            q.Enqueue((userId, atUnixSeconds));
        }
    }

    public int GetRecentUniqueSpeakers(long chatId, long nowUnixSeconds)
    {
        lock (_gate)
        {
            if (!_recentActivity.TryGetValue(chatId, out var q)) return 0;
            var cutoff = nowUnixSeconds - 300;
            while (q.TryPeek(out var head) && head.AtSec < cutoff) q.Dequeue();
            return q.Select(x => x.UserId).Distinct().Count();
        }
    }

    public bool IsAdmin(TelegramNormalizedEvent ev) =>
        !ev.IsBot && !ev.HasSenderChat && ev.SenderId is { } uid &&
        ((_options.OwnerUserId > 0 && uid == _options.OwnerUserId) || _options.AdminUserIds.Contains(uid));

    public TelegramDirectReason DetectDirectReason(TelegramNormalizedEvent ev, TelegramBotIdentity bot)
    {
        ArgumentNullException.ThrowIfNull(ev);
        ArgumentNullException.ThrowIfNull(bot);
        if (ev.SenderId == bot.Id && !ev.HasSenderChat) return TelegramDirectReason.None;
        if (ev.IsBot && !_options.AllowOtherBots) return TelegramDirectReason.None;

        var text = ev.EffectiveText;
        var lowerTag = string.IsNullOrEmpty(bot.Username) ? string.Empty : "@" + bot.Username.ToLowerInvariant();

        // 1. 实体 @mention / /cmd@bot / text_mention（同时覆盖 text 与 caption_entities）
        if (text is not null)
        {
            foreach (var e in ev.Entities)
            {
                if (e.Offset < 0 || e.Length <= 0 || e.Offset + e.Length > text.Length) continue;
                var slice = text.Substring(e.Offset, e.Length);
                if (e.Type == "text_mention" && e.UserId == bot.Id)
                    return TelegramDirectReason.Mention;
                if (lowerTag.Length > 0 && e.Type == "mention" && slice.Equals(lowerTag, StringComparison.OrdinalIgnoreCase))
                    return TelegramDirectReason.Mention;
                if (lowerTag.Length > 0 && e.Type == "bot_command")
                {
                    var at = slice.IndexOf('@');
                    if (at >= 0 && slice[at..].Equals(lowerTag, StringComparison.OrdinalIgnoreCase))
                        return TelegramDirectReason.Mention;
                }
            }

            // CJK 邻接纯文本 @botname 兜底（如“扔过来@bot”，Telegram 不会生成 mention 实体，Diana 经验）
            if (lowerTag.Length > 0 && ContainsAdjacentMention(text, bot.Username))
                return TelegramDirectReason.Mention;
        }

        // 2. 回复机器人（严格按数字 SenderId，排除 Forum 话题根伪回复，修复 kmua username 脆弱匹配）
        if (ev.Reply is { IsForumTopicRootSuppressed: false, ExternalKey: null } reply)
        {
            if (reply.SenderId == bot.Id)
                return TelegramDirectReason.Reply;
            if (reply.MessageId is { } rid && _archive.GetMessage(ev.ChatId, rid)?.SenderId == bot.Id)
                return TelegramDirectReason.Reply;
        }

        // 3. 名字或别名（ASCII 字符加词界防误伤）
        if (MatchesName(text, _options.BotDisplayName) || _options.BotAliases.Any(a => MatchesName(text, a)))
            return TelegramDirectReason.Name;

        return TelegramDirectReason.None;
    }

    public double DeterministicSample(long chatId, long messageId)
    {
        var input = Encoding.UTF8.GetBytes($"{chatId}:{messageId}");
        var digest = HMACSHA256.HashData(_samplingKey, input);
        ulong value = 0;
        for (var i = 0; i < 6; i++)
            value = (value << 8) | digest[i];
        return value / (double)(1UL << 48);
    }

    public bool IsGatedByCooldownOrShare(long chatId, long botUserId, long nowUnixSeconds, TimeSpan cooldown, double maxShare = 0.25)
    {
        var recent = _archive.QueryMessages(new ArchiveMessageQuery(
            ChatId: chatId,
            SinceUnix: nowUnixSeconds - 600,
            Limit: 30)).Rows;
        if (recent.Count == 0) return false;

        var lastBot = recent.FirstOrDefault(r => r.SenderId == botUserId);
        if (lastBot is not null && nowUnixSeconds - lastBot.DateUnix < (long)cooldown.TotalSeconds)
            return true;

        var ownCount = recent.Count(r => r.SenderId == botUserId);
        var otherSpeakers = recent.Where(r => r.SenderId != botUserId && r.SenderId.HasValue).Select(r => r.SenderId!.Value).Distinct().Count();
        return ownCount >= 3 && otherSpeakers > 1 && ownCount / (double)recent.Count >= maxShare;
    }

    /// <summary>严谨的 bot_command 解析（offset==0，支持多 @ 容错、大小写无关、保留 /start deep-link 参数）。</summary>
    public static TelegramCommandInvocation? ParseCommand(TelegramNormalizedEvent ev, string botUsername)
    {
        if (ev.Text is not { Length: > 0 } text || ev.SenderId is not { } sid) return null;
        var ent = ev.Entities.FirstOrDefault(e => e.Type == "bot_command" && e.Offset == 0 && e.Length > 0);
        if (ent is null || ent.Length > text.Length) return null;

        var raw = text[..ent.Length];
        var at = raw.IndexOf('@');
        var cmd = (at < 0 ? raw : raw[..at]).ToLowerInvariant();
        string? mentioned = at < 0 ? null : raw[(at + 1)..];
        if (mentioned is not null && !string.IsNullOrEmpty(botUsername) &&
            !mentioned.Equals(botUsername, StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = text[ent.Length..];
        if (rest.Length > 0 && !char.IsWhiteSpace(rest[0])) return null;
        return new TelegramCommandInvocation(
            ev.ChatId, ev.MessageId, sid, ev.IsBot, ev.HasSenderChat, cmd, rest.Trim(), mentioned);
    }

    /// <summary>按 3/4 范围发布命令菜单，SHA-256 哈希未变时跳过调用（避免重启限流，kmua/AstrBot）；永不在关机时删菜单。</summary>
    public async Task<bool> PublishCommandMenuIfChangedAsync(
        TelegramBotClient client,
        IReadOnlyList<TelegramBotCommand> privateCommands,
        IReadOnlyList<TelegramBotCommand> groupMemberCommands,
        IReadOnlyList<TelegramBotCommand> groupAdminOnlyCommands,
        long? ownerChatId = null,
        CancellationToken ct = default)
    {
        // 管理员范围会覆盖普通群员范围，因此必须合并 member + admin
        var adminMerged = groupMemberCommands.Concat(groupAdminOnlyCommands)
            .GroupBy(c => c.Command, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(IsValidBotCommand)
            .ToArray();
        var priv = privateCommands.Where(IsValidBotCommand).ToArray();
        var grp = groupMemberCommands.Where(IsValidBotCommand).ToArray();

        var fingerprintSource = System.Text.Json.JsonSerializer.Serialize(new { priv, grp, adminMerged, ownerChatId });
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintSource)));
        if (_archive.GetState("commands_hash") == hash)
            return false;

        await client.SetMyCommandsAsync(priv, new TelegramCommandScope(TelegramCommandScopeKind.AllPrivateChats), isEphemeral: false, ct: ct).ConfigureAwait(false);
        await client.SetMyCommandsAsync(grp, new TelegramCommandScope(TelegramCommandScopeKind.AllGroupChats), isEphemeral: true, ct: ct).ConfigureAwait(false);
        await client.SetMyCommandsAsync(adminMerged, new TelegramCommandScope(TelegramCommandScopeKind.AllChatAdministrators), isEphemeral: true, ct: ct).ConfigureAwait(false);
        if (ownerChatId is > 0)
            await client.SetMyCommandsAsync(priv, new TelegramCommandScope(TelegramCommandScopeKind.Chat, ownerChatId), isEphemeral: false, ct: ct).ConfigureAwait(false);

        _archive.SetState("commands_hash", hash);
        return true;
    }

    public static bool IsValidBotCommand(TelegramBotCommand cmd) =>
        !string.IsNullOrEmpty(cmd.Command) &&
        cmd.Command.Length <= 32 &&
        cmd.Command.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') &&
        !string.IsNullOrWhiteSpace(cmd.Description);

    public static bool MatchesName(string? text, string? name)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        var escaped = Regex.Escape(trimmed);
        var left = IsAsciiWord(trimmed[0]) ? @"(?<![A-Za-z0-9_])" : string.Empty;
        var right = IsAsciiWord(trimmed[^1]) ? @"(?![A-Za-z0-9_])" : string.Empty;
        return Regex.IsMatch(text, left + escaped + right, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool ContainsAdjacentMention(string text, string username)
    {
        var needle = "@" + username;
        var pos = 0;
        while ((pos = text.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var leftOk = pos == 0 || !IsAsciiWordOrUrl(text[pos - 1]);
            var after = pos + needle.Length;
            var rightOk = after >= text.Length || !IsAsciiWord(text[after]);
            if (leftOk && rightOk) return true;
            pos = after;
        }
        return false;
    }

    private static bool IsAsciiWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    private static bool IsAsciiWordOrUrl(char c) => IsAsciiWord(c) || c is '.' or '/' or ':' or '=' or '-' or '@';
}

/// <summary>
/// 未点名群消息单槽候选状态机（原样复刻 pi-extension-telegram-agent ambient.ts 不变量）：
/// 同一时刻至多跑一次判断、只保留最新一条未点名候选、每次 await 后复查状态防竞态。
/// </summary>
public sealed class AmbientGate
{
    public sealed record Candidate(long UpdateId, long ChatId, long MessageId);

    private readonly Func<bool> _blocked;
    private readonly Func<Task<TelegramSamplingState>> _getState;
    private readonly Func<TimeSpan> _cooldownLeft;
    private readonly Func<Candidate, Task<bool>> _decide;
    private readonly Func<Task<bool>> _unanswered;
    private readonly Func<Candidate, Task> _resume;
    private readonly Lock _gate = new();
    private Candidate? _candidate;
    private Task? _deciding;
    private CancellationTokenSource? _timerCts;

    public TimeSpan BusyRetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    public AmbientGate(
        Func<bool> blocked,
        Func<Task<TelegramSamplingState>> getState,
        Func<TimeSpan> cooldownLeft,
        Func<Candidate, Task<bool>> decide,
        Func<Task<bool>> unanswered,
        Func<Candidate, Task> resume)
    {
        _blocked = blocked;
        _getState = getState;
        _cooldownLeft = cooldownLeft;
        _decide = decide;
        _unanswered = unanswered;
        _resume = resume;
    }

    public void Clear()
    {
        CancellationTokenSource? old;
        lock (_gate)
        {
            _candidate = null;
            old = _timerCts;
            _timerCts = null;
        }
        old?.Cancel();
        old?.Dispose();
    }

    public async Task<(bool Speak, TimeSpan? RetryAfter, bool Stopping)> AdmitAsync(Candidate candidate)
    {
        var state = await _getState().ConfigureAwait(false);
        if (state == TelegramSamplingState.Stopping) return (false, null, true);
        Clear();
        bool busy;
        lock (_gate) busy = _deciding is not null;
        if (state != TelegramSamplingState.Idle || busy)
            return (false, state == TelegramSamplingState.Cooldown ? TimeSpan.FromMilliseconds(1) : BusyRetryDelay, false);

        lock (_gate) _candidate = candidate;
        Task<bool> run;
        lock (_gate)
        {
            run = _decide(candidate);
            _deciding = run;
        }
        try
        {
            var yes = await run.ConfigureAwait(false);
            if (_blocked()) return (false, null, true);
            lock (_gate) if (!yes || _candidate != candidate) return (false, null, false);
            var after = await _getState().ConfigureAwait(false);
            if (after == TelegramSamplingState.Stopping) return (false, null, true);
            lock (_gate) if (_candidate != candidate) return (false, null, false);
            if (after != TelegramSamplingState.Idle)
                return (false, after == TelegramSamplingState.Cooldown ? TimeSpan.FromMilliseconds(1) : BusyRetryDelay, false);
            return (true, null, false);
        }
        finally
        {
            lock (_gate)
            {
                _deciding = null;
                if (_candidate == candidate) _candidate = null;
            }
            Kick();
        }
    }

    public void Defer(Candidate candidate, TimeSpan retry)
    {
        if (_blocked()) return;
        lock (_gate)
        {
            if (_candidate is not null && _candidate.UpdateId > candidate.UpdateId) return;
            _candidate = candidate;
        }
        Kick(retry);
    }

    public void Kick(TimeSpan? minDelay = null)
    {
        CancellationTokenSource? old;
        CancellationTokenSource next;
        TimeSpan delay;
        lock (_gate)
        {
            if (_blocked() || _deciding is not null || _candidate is null) return;
            old = _timerCts;
            next = new CancellationTokenSource();
            _timerCts = next;
            var cd = _cooldownLeft();
            var md = minDelay ?? TimeSpan.Zero;
            delay = cd > md ? cd : md;
        }
        old?.Cancel();
        old?.Dispose();
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, next.Token).ConfigureAwait(false);
                await ReconsiderAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task ReconsiderAsync()
    {
        Candidate? c;
        lock (_gate)
        {
            if (_blocked() || _deciding is not null || _candidate is null) return;
            c = _candidate;
            _deciding = Task.CompletedTask;
        }

        TimeSpan? retry = null;
        try
        {
            var st = await _getState().ConfigureAwait(false);
            if (st == TelegramSamplingState.Stopping) { Clear(); return; }
            if (st != TelegramSamplingState.Idle) { retry = st == TelegramSamplingState.Cooldown ? TimeSpan.FromMilliseconds(1) : BusyRetryDelay; return; }
            if (!await _unanswered().ConfigureAwait(false)) { Settle(c); return; }
            if (_blocked() || !IsCurrent(c)) return;
            var yes = await _decide(c).ConfigureAwait(false);
            if (!IsCurrent(c)) return;
            if (!yes) { Settle(c); return; }
            if (_blocked()) { retry = BusyRetryDelay; return; }
            st = await _getState().ConfigureAwait(false);
            if (st == TelegramSamplingState.Stopping) { Clear(); return; }
            if (st != TelegramSamplingState.Idle) { retry = st == TelegramSamplingState.Cooldown ? TimeSpan.FromMilliseconds(1) : BusyRetryDelay; return; }
            if (!IsCurrent(c) || !await _unanswered().ConfigureAwait(false)) { Settle(c); return; }
            Settle(c);
            await _resume(c).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _deciding = null;
            if (retry.HasValue) Kick(retry.Value);
        }
    }

    private bool IsCurrent(Candidate c) { lock (_gate) return _candidate == c; }
    private void Settle(Candidate c) { lock (_gate) if (_candidate == c) _candidate = null; }
}
