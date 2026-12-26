// ============================================================
// ReconnectPrompt.cs — 掉线提示  v31 (方案 B: 仅 Fmpostor 真实网络掉线)
//
// ── 六道严格闸门(全部满足才追加重连提示) ─────────────────────
//   1. Fmpostor 服务端确认: 本局收到过服务端下发的 kind=17 且开启重连
//      (其他服务端永远不会发 kind=17 → 100% 静默)
//   2. 房主身份核对: 房主本人掉线时还要求服务端开启了 HostReconnect
//   3. 仅对局进行中: 大厅 / 结算界面离开一律不提示
//   4. 观战者不提示: 观战席无保槽
//   5. 非手动退出: 同时挂载 AmongUsClient.ExitGame 与 InnerNetClient.DisconnectInternal
//   6. 断开原因白名单: 仅真实网络/连接中断(Error / ClientTimeout / FocusLost /
//      FocusLostBackground)才提示; 房主踢出 / 服务器踢出 / 封禁 / 解散 / 反作弊一律不提示
//
// ── 弹窗防叠字与防凭空弹窗 ─────────────────────────────────
//   · 普通网络掉线绝不主动调用 ShowCustom, 只在游戏原生断线报错弹窗下方追加
//   · 追加前先剥离历史【断线重连】段落, 弹窗内永远最多 1 条当前房间提示
//   · 弹窗关闭后清理已消费提示与残留文本, 杜绝跨局叠加
//   · 仅本插件主动退出的"会议拒绝 / 会议过晚"路径允许单独 ShowCustom
// ============================================================

using HarmonyLib;

namespace NebulaResume;

internal static class ReconnectPrompt
{
    /// <summary>上一帧是否处在房间/对局内 —— 用来识别"刚刚离开房间"。</summary>
    private static bool _wasInRoom;

    /// <summary>本次离开前是否处于【正在进行中的对局】(排除大厅与结算)。</summary>
    private static bool _wasInActiveRound;

    /// <summary>本次对局中本机是否为房主。</summary>
    private static bool _wasHostInRound;

    /// <summary>本次对局中本机是否为观战者。</summary>
    private static bool _wasSpectatorInRound;

    /// <summary>本次断开是否已经提示过。</summary>
    private static bool _notified;

    /// <summary>当前所在房间 ID(切换房间时自动重置服务端确认状态)。</summary>
    private static int _lastRoomId;

    // ── Fmpostor 服务端权威确认 (kind=17) ──
    private static bool _serverAckReceived;
    private static bool _serverAckReconnect;
    private static bool _serverAckHostReconnect;
    private static int _serverGraceSeconds;

    internal static void Install(Harmony harmony)
    {
        InstallPopupHooks(harmony);
        NebulaResumeEntry.Log("掉线提示: 仅在 Fmpostor 服务端对局中真实网络掉线时追加重连说明。");
    }

    /// <summary>收到服务端下发的 kind=17 确认帧: [17, protocolVersion, serverFlags, graceSeconds]。</summary>
    internal static void OnServerAck(int[] frame)
    {
        try
        {
            if (frame == null || frame.Length < 4)
            {
                return;
            }

            if (frame[1] != RoomCapability.ProtocolVersion)
            {
                return;
            }

            var flags = frame[2];
            var grace = frame[3] > 0 ? frame[3] : 0;
            var reconnectOn = (flags & NebulaStateWire.ServerAckFlagReconnect) != 0;
            var hostOn = (flags & NebulaStateWire.ServerAckFlagHostReconnect) != 0;

            var changed = !_serverAckReceived
                          || _serverAckReconnect != reconnectOn
                          || _serverAckHostReconnect != hostOn
                          || _serverGraceSeconds != grace;

            _serverAckReceived = true;
            _serverAckReconnect = reconnectOn;
            _serverAckHostReconnect = hostOn;
            _serverGraceSeconds = grace;

            if (changed)
            {
                NebulaResumeEntry.Log("服务端确认(kind=17): Fmpostor 已响应, 断线重连="
                    + (reconnectOn ? "开" : "关")
                    + ", 房主重连=" + (hostOn ? "开" : "关")
                    + ", 保槽=" + grace + "秒。");
            }
        }
        catch { }
    }

    private static void ResetRoomSessionState()
    {
        _wasInActiveRound = false;
        _wasHostInRound = false;
        _wasSpectatorInRound = false;
        _serverAckReceived = false;
        _serverAckReconnect = false;
        _serverAckHostReconnect = false;
        _serverGraceSeconds = 0;
    }

    /// <summary>由 Entry.Tick 每帧调用。</summary>
    internal static void Tick()
    {
        try
        {
            var client = AmongUsClient.Instance;
            if (client == null)
            {
                return;
            }

            var inRoom = LobbyBehaviour.Instance != null
                         || ShipStatus.Instance != null
                         || client.GameState != InnerNetClient.GameStates.NotJoined;

            var now = UnityEngine.Time.unscaledTime;

            TickHint();

            if (inRoom)
            {
                RememberRoomCode(client);
                _pendingHint = null;

                if (!_wasInRoom)
                {
                    _roomEnteredAt = now;
                    _succeededThisVisit = false;
                }

                _wasInRoom = true;
                _notified = false;
                _failedShown = false;

                // 大厅或结算阶段: 立即清掉"正在对局中"标记, 确保大厅/结算退出永不提示。
                if (LobbyBehaviour.Instance != null
                    || client.GameState == InnerNetClient.GameStates.Joined
                    || client.GameState == InnerNetClient.GameStates.Ended)
                {
                    _wasInActiveRound = false;
                    _wasHostInRound = false;
                    _wasSpectatorInRound = false;
                }
                else if (ShipStatus.Instance != null && client.GameState == InnerNetClient.GameStates.Started)
                {
                    _wasInActiveRound = true;
                    _wasHostInRound = client.AmHost;
                    _wasSpectatorInRound = SpectatorSeat.AmSpectator;
                }

                // 记下"最近一次看到会议进行中"的时刻。
                try
                {
                    if (MeetingFlag.Active || ExileController.Instance != null)
                    {
                        _meetingSeenAt = now;
                    }
                }
                catch { }

                return;
            }

            // 已经回到主菜单: 如果本插件明确标记了"重连尝试失败"(会议拒绝 / 会议过晚), 优先提示。
            if (_failed && !_failedShown)
            {
                ResetRoomSessionState();
                ShowFailedOnce();
                return;
            }

            // 从"在房间里"变成"不在房间" → 刚刚离开房间。
            if (!_wasInRoom)
            {
                return;
            }

            _wasInRoom = false;

            // 快照本局状态后立即清零, 防止串到下一局或别的服务器。
            var wasInActiveRound = _wasInActiveRound;
            var wasHostInRound = _wasHostInRound;
            var wasSpectatorInRound = _wasSpectatorInRound;
            var serverAckReceived = _serverAckReceived;
            var serverAckReconnect = _serverAckReconnect;
            var serverAckHostReconnect = _serverAckHostReconnect;
            var serverGraceSeconds = _serverGraceSeconds;
            ResetRoomSessionState();

            var attemptOpen = _attemptOpen && now - _attemptAt < AttemptWindowSeconds;
            _attemptOpen = false;

            if (_notified)
            {
                return;
            }

            var effectiveReason = ResolveDisconnectReason(client, now);
            var reasonName = effectiveReason.ToString();
            var manualExit = IsManualExitReason(effectiveReason) || (now - _manualExitAt < ManualExitWindowSeconds);

            if (manualExit)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(手动退出, 不提示重连)。");
                return;
            }

            // ── 判"重连尝试失败"(仅在已确认为 Fmpostor 重连尝试时才生效) ──
            var meetingRecently = now - _meetingSeenAt < MeetingSeenWindowSeconds;
            var shortVisit = now - _roomEnteredAt < ShortVisitSeconds;
            var serverConfirmed = serverAckReceived && serverAckReconnect;

            if (attemptOpen || (serverConfirmed && shortVisit && meetingRecently && !_succeededThisVisit && !IsBannedReason(effectiveReason)))
            {
                _notified = true;
                _failed = true;
                _failedByMeeting = meetingRecently;
                NebulaResumeEntry.Log("重连失败: 本次进房的尝试未完成就被断开(原因=" + reasonName
                    + ", 会议中=" + meetingRecently + ")。");
                ShowFailedOnce();
                return;
            }

            // ── 闸门 1: 必须是 Fmpostor 服务端明确确认过支持断线重连 ──
            if (!serverAckReceived)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(未收到 Fmpostor 服务端确认, 非帆船服或未开启, 不提示重连)。");
                return;
            }

            if (!serverAckReconnect)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(服务端或房主已关闭断线重连, 不提示重连)。");
                return;
            }

            // ── 闸门 2: 必须是对局进行中掉线(大厅 / 结算离开不提示) ──
            if (!wasInActiveRound)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(非对局进行中, 不提示重连)。");
                return;
            }

            // ── 闸门 3: 观战者没有保槽 ──
            if (wasSpectatorInRound)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(观战者无保槽, 不提示重连)。");
                return;
            }

            // ── 闸门 4: 房主本人掉线必须服务端开启了房主重连 ──
            if (wasHostInRound && !serverAckHostReconnect)
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(本机为房主且服务端未开启房主重连, 不提示重连)。");
                return;
            }

            // ── 闸门 5: 严格断开原因白名单(仅真实网络掉线; 踢出 / 封禁 / 解散 / 反作弊全部不提示) ──
            if (!IsNetworkDropReason(effectiveReason))
            {
                NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(非网络掉线, 例如踢出/封禁/房间解散, 不提示重连)。");
                return;
            }

            NebulaResumeEntry.Log("离开房间: 原因=" + reasonName + "(Fmpostor 对局中真实网络掉线, 准备追加重连说明)。");
            _notified = true;
            ShowNativeNotice(serverGraceSeconds);
        }
        catch { }
    }

    private static DisconnectReasons ResolveDisconnectReason(AmongUsClient client, float now)
    {
        if (now - _lastDisconnectCallAt < RecentDisconnectCallSeconds)
        {
            return _lastDisconnectCallReason;
        }

        return client.LastDisconnectReason;
    }

    private static bool IsManualExitReason(DisconnectReasons reason)
    {
        var code = (int)reason;
        if (code == 0 || code == 208 || code == 210)
        {
            return true;
        }

        var name = reason.ToString();
        return name == "ExitGame" || name == "IntentionalLeaving" || name == "NewConnection";
    }

    private static bool IsBannedReason(DisconnectReasons reason)
    {
        return (int)reason == 6 || reason.ToString() == "Banned";
    }

    /// <summary>
    ///     严格白名单: 只有真正的网络/连接中断才会由 Fmpostor 服务端保槽。
    ///     Kicked(7) / Banned(6) / Custom(8) / Hacking(10) / Destroy(16) / ServerRequest(19)
    ///     / LobbyInactivity(104) / Unknown(255) 等全部排除。
    /// </summary>
    private static bool IsNetworkDropReason(DisconnectReasons reason)
    {
        var code = (int)reason;
        if (code == 17 || code == 207 || code == 209 || code == 215)
        {
            return true;
        }

        var name = reason.ToString();
        return name == "Error"
               || name == "ClientTimeout"
               || name == "FocusLost"
               || name == "FocusLostBackground";
    }

    /// <summary>本次进房是否已经出现过"重连失败"的迹象(被房主踢出/被拒绝)。</summary>
    private static bool _failed;

    /// <summary>失败是否因为会议进行中(决定用哪条文案)。</summary>
    private static bool _failedByMeeting;

    /// <summary>这次失败是"会议快结束才进来, 本机赶不上散会"(见 LateMeetingGuard)。</summary>
    private static bool _failedByLateMeeting;

    /// <summary>失败提示是否已经弹过(避免回主菜单后反复弹)。</summary>
    private static bool _failedShown;

    // ── 本次进房的重连/入场尝试 ──
    private static bool _attemptOpen;

    /// <summary>当前是否处于一次还没完成的重连尝试中。</summary>
    internal static bool AttemptOpen => _attemptOpen;
    private static float _attemptAt;

    /// <summary>尝试的有效期(秒): 超过还没成功也没断开, 之后的掉线按普通掉线处理。</summary>
    private const float AttemptWindowSeconds = 90f;

    private static float _roomEnteredAt;
    private static float _meetingSeenAt = -1000f;

    /// <summary>"最近看到会议"的窗口(秒)。</summary>
    private const float MeetingSeenWindowSeconds = 6f;

    /// <summary>"刚进房不久"的窗口(秒)。</summary>
    private const float ShortVisitSeconds = 60f;

    /// <summary>
    ///     本次进房开始了一次重连/入场尝试(kind=3 / kind=2 / 观战判定)。
    ///     尝试完成前被断开 → 回主菜单按"重连失败"提示。
    /// </summary>
    internal static void NoteAttempt(string why)
    {
        if (!_attemptOpen)
        {
            NebulaResumeEntry.Log("重连尝试开始: " + why + "。");
        }

        _attemptOpen = true;
        _attemptAt = UnityEngine.Time.unscaledTime;
    }

    /// <summary>本次尝试已成功(状态已应用 / 观战席已就位)。</summary>
    internal static void NoteAttemptSucceeded()
    {
        if (_attemptOpen)
        {
            NebulaResumeEntry.Log("重连尝试完成: 之后的掉线按普通掉线提示。");
        }

        _attemptOpen = false;
        _succeededThisVisit = true;
    }

    /// <summary>本次进房是否已经成功恢复过(重连状态已应用 / 观战席已就位)。</summary>
    private static bool _succeededThisVisit;

    /// <summary>
    ///     标记"这一次重连失败了"。回到主菜单后提示。
    ///     调用点: 本机因会议进行中主动拒绝(byMeeting = true)。
    /// </summary>
    internal static void MarkReconnectFailed(string why, bool byMeeting = false, bool lateMeeting = false)
    {
        _attemptOpen = false;

        if (_failed)
        {
            _failedByMeeting |= byMeeting;
            _failedByLateMeeting |= lateMeeting;
            return;
        }

        _failed = true;
        _failedByMeeting = byMeeting;
        _failedByLateMeeting = lateMeeting;
        NebulaResumeEntry.Log("重连失败: " + why + " → 回到主菜单后提示玩家(不计入重连上限)。");
    }

    private static void ShowFailedOnce()
    {
        _failedShown = true;
        _failed = false;
        _wasInRoom = false;
        _notified = true;
        ShowFailedNotice(_failedByMeeting, _failedByLateMeeting);
        _failedByMeeting = false;
        _failedByLateMeeting = false;
    }

    /// <summary>回主菜单后的"重连失败"提示(插件主动退出时游戏不弹窗, 允许单独弹出)。</summary>
    private static void ShowFailedNotice(bool byMeeting, bool lateMeeting = false)
    {
        if (lateMeeting)
        {
            QueueHint(Text("prompt.lateMeeting",
                "【断线重连】会议重连时间过晚, 为避免造成当前房间的散会结算故障, 服务端暂时请您出来休息。"
                + "你的位置依然保留, 请稍后重新连接这台服务器并输入房间号 %CODE% 完成重连, 本次不计入重连次数。", 0),
                "会议过晚提示", allowStandalone: true);
            return;
        }

        var message = byMeeting
            ? Text("prompt.meetingRefused",
                "【断线重连】会议进行中, 本次重连已取消。请等会议结束后重新连接这台服务器并输入房间号 %CODE%。"
                + "你的位置依然保留, 本次不计入重连次数。", 0)
            : Text("prompt.reconnectFailed",
                "【断线重连】这次重连没有成功(可能是会议正在进行或网络问题)。你的位置依然保留, "
                + "稍后重新连接这台服务器并输入房间号 %CODE% 再试一次, 失败不计入重连次数。", 0);
        QueueHint(message, "重连失败提示", allowStandalone: true);
    }

    /// <summary>Fmpostor 对局中的真实网络掉线: 仅在游戏原本的掉线报错弹窗下方追加说明, 绝不凭空弹窗。</summary>
    private static void ShowNativeNotice(int graceSeconds)
    {
        QueueHint(Text("prompt.disconnected",
            "【断线重连】这局还能回去: 位置保留约 %GRACE%, 重新连接这台服务器并输入房间号 %CODE% 即可回到原来的对局, 职业和进度都会保留。",
            graceSeconds), "掉线提示", allowStandalone: false);
    }

    // ── 附加说明: 仅追加到游戏报错下方, 追加前先剥离历史重连段落防叠字 ──

    private const string MarkerZh = "【断线重连】";
    private const string MarkerEn = "[Reconnect]";

    /// <summary>最近一次在房间里看到的房间号。</summary>
    private static string _lastRoomCode = "";

    private static string? _pendingHint;
    private static string _pendingTag = "";
    private static float _pendingAt;
    private static bool _allowStandalone;
    private static bool _appending;
    private static bool _standaloneShown;
    private static bool _appendedOnce;

    /// <summary>等游戏弹窗出现的时间(秒); 仅 allowStandalone=true 时超过后单独弹出。</summary>
    private const float HintStandaloneAfter = 2f;

    /// <summary>挂起的说明最多保留多久(秒)。</summary>
    private const float HintKeepSeconds = 15f;

    private static string FormatGrace(int graceSeconds, bool english)
    {
        if (graceSeconds <= 0)
        {
            return english ? "a few minutes" : "数分钟";
        }

        if (graceSeconds >= 60 && graceSeconds % 60 == 0)
        {
            var mins = graceSeconds / 60;
            return english ? (mins + (mins == 1 ? " min" : " mins")) : (mins + " 分钟");
        }

        return english ? (graceSeconds + "s") : (graceSeconds + " 秒");
    }

    private static string Text(string key, string fallback, int graceSeconds)
    {
        string message;
        try { message = NebulaAPI.Language.Translate(key); } catch { message = ""; }
        if (string.IsNullOrEmpty(message) || message.StartsWith("prompt.") || message.StartsWith("*"))
        {
            message = fallback;
        }

        var code = string.IsNullOrEmpty(_lastRoomCode) ? "?" : _lastRoomCode;
        var isEn = message.Contains(MarkerEn);
        return message
            .Replace("%CODE%", code)
            .Replace("%GRACE%", FormatGrace(graceSeconds, isEn));
    }

    private static void RememberRoomCode(AmongUsClient client)
    {
        try
        {
            var id = client.GameId;
            if (id != 0 && id != 32)
            {
                if (_lastRoomId != 0 && _lastRoomId != id)
                {
                    // 换了新房间 → 立即清空上一个房间的服务端确认状态。
                    ResetRoomSessionState();
                }

                _lastRoomId = id;
                var code = InnerNet.GameCode.IntToGameName(id);
                if (!string.IsNullOrEmpty(code))
                {
                    _lastRoomCode = code;
                }
            }
        }
        catch { }
    }

    private static void QueueHint(string message, string tag, bool allowStandalone)
    {
        _pendingHint = message;
        _pendingTag = tag;
        _pendingAt = UnityEngine.Time.unscaledTime;
        _allowStandalone = allowStandalone;
        _standaloneShown = false;
        _appendedOnce = false;
        NebulaResumeEntry.Log(tag + ": 等待游戏掉线弹窗出现后追加重连说明(房间号 " + _lastRoomCode + ", 允许单独弹窗=" + allowStandalone + ")。");
        if (TryAppend())
        {
            _appendedOnce = true;
        }
    }

    /// <summary>剥离弹窗正文里之前残留的【断线重连】/[Reconnect] 段落, 彻底防止跨局叠字。</summary>
    private static string StripExistingHint(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var idxZh = text.IndexOf(MarkerZh, StringComparison.Ordinal);
        var idxEn = text.IndexOf(MarkerEn, StringComparison.Ordinal);
        var idx = -1;
        if (idxZh >= 0 && idxEn >= 0)
        {
            idx = idxZh < idxEn ? idxZh : idxEn;
        }
        else if (idxZh >= 0)
        {
            idx = idxZh;
        }
        else if (idxEn >= 0)
        {
            idx = idxEn;
        }

        if (idx < 0)
        {
            return text;
        }

        return text.Substring(0, idx).TrimEnd('\r', '\n', ' ', '\t');
    }

    /// <summary>每帧: 弹窗出现就追加; 仅在 allowStandalone=true 且迟迟没有弹窗时单独弹出。</summary>
    private static void TickHint()
    {
        if (_pendingHint == null)
        {
            return;
        }

        var age = UnityEngine.Time.unscaledTime - _pendingAt;
        if (age > HintKeepSeconds)
        {
            _pendingHint = null;
            return;
        }

        if (TryAppend())
        {
            _appendedOnce = true;
            return;
        }

        if (_appendedOnce || !_allowStandalone || _standaloneShown || age < HintStandaloneAfter)
        {
            return;
        }

        try
        {
            if (DestroyableSingleton<DisconnectPopup>.InstanceExists)
            {
                _standaloneShown = true;
                _appending = true;
                try { DestroyableSingleton<DisconnectPopup>.Instance.ShowCustom(_pendingHint); }
                finally { _appending = false; }

                NebulaResumeEntry.Log(_pendingTag + ": 游戏没有弹出掉线窗口, 单独显示重连说明。");
            }
        }
        catch { }
    }

    /// <summary>弹窗开着且还没带当前说明 → 剥离旧说明后再追加。返回 true 表示说明已在弹窗上。</summary>
    private static bool TryAppend()
    {
        var hint = _pendingHint;
        if (hint == null || _appending)
        {
            return false;
        }

        try
        {
            if (!DestroyableSingleton<DisconnectPopup>.InstanceExists)
            {
                return false;
            }

            var popup = DestroyableSingleton<DisconnectPopup>.Instance;
            if (popup == null || !popup.gameObject.activeInHierarchy)
            {
                return false;
            }

            var area = popup._textArea;
            if (area == null)
            {
                return false;
            }

            var current = area.text ?? "";
            var baseText = StripExistingHint(current);
            var merged = string.IsNullOrWhiteSpace(baseText) ? hint : baseText + "\n\n" + hint;
            if (current == merged)
            {
                return true;
            }

            _appending = true;
            try { area.text = merged; }
            finally { _appending = false; }

            NebulaResumeEntry.Log(_pendingTag + ": 已在游戏原本的报错下方追加重连说明。");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PopupPostfix(DisconnectPopup __instance)
    {
        try
        {
            if (_pendingHint == null)
            {
                // 当前没有待显示的重连提示(例如主动退出 / 被踢 / 非帆船服报错):
                // 清理单例文本框里可能残留的旧【断线重连】段落, 绝不串台。
                if (!_appending && __instance != null && __instance._textArea != null)
                {
                    var current = __instance._textArea.text ?? "";
                    var cleaned = StripExistingHint(current);
                    if (cleaned != current)
                    {
                        _appending = true;
                        try { __instance._textArea.text = cleaned; }
                        finally { _appending = false; }
                    }
                }

                return;
            }

            if (TryAppend())
            {
                _appendedOnce = true;
            }
        }
        catch { }
    }

    /// <summary>弹窗关闭时清理已消费的提示并清除单体文本框里的残留重连段落。</summary>
    private static void PopupClosePostfix(DisconnectPopup __instance)
    {
        try
        {
            if (_appendedOnce || _standaloneShown)
            {
                _pendingHint = null;
                _appendedOnce = false;
                _standaloneShown = false;
            }

            if (__instance != null && __instance._textArea != null)
            {
                var current = __instance._textArea.text ?? "";
                var cleaned = StripExistingHint(current);
                if (cleaned != current)
                {
                    _appending = true;
                    try { __instance._textArea.text = cleaned; }
                    finally { _appending = false; }
                }
            }
        }
        catch { }
    }

    // ── 手动退出与断开原因捕获 ──
    private static float _manualExitAt = -1000f;
    private const float ManualExitWindowSeconds = 15f;

    private static DisconnectReasons _lastDisconnectCallReason;
    private static float _lastDisconnectCallAt = -1000f;
    private const float RecentDisconnectCallSeconds = 5f;

    /// <summary>本插件自己调用退出时置位, 不当成玩家手动退出。</summary>
    internal static bool PluginExiting;

    private static void ExitGamePrefix(DisconnectReasons reason)
    {
        try
        {
            var now = UnityEngine.Time.unscaledTime;
            _lastDisconnectCallReason = reason;
            _lastDisconnectCallAt = now;

            if (PluginExiting)
            {
                return;
            }

            _manualExitAt = now;
            _pendingHint = null;
        }
        catch { }
    }

    private static void DisconnectInternalPrefix(DisconnectReasons reason)
    {
        try
        {
            var now = UnityEngine.Time.unscaledTime;
            _lastDisconnectCallReason = reason;
            _lastDisconnectCallAt = now;

            if (PluginExiting)
            {
                return;
            }

            if (IsManualExitReason(reason))
            {
                _manualExitAt = now;
                _pendingHint = null;
            }
        }
        catch { }
    }

    private static void InstallPopupHooks(Harmony harmony)
    {
        try
        {
            var exit = AccessTools.Method(typeof(AmongUsClient), nameof(AmongUsClient.ExitGame), new[] { typeof(DisconnectReasons) })
                       ?? AccessTools.Method(typeof(AmongUsClient), nameof(AmongUsClient.ExitGame));
            if (exit != null)
            {
                harmony.Patch(exit, prefix: new HarmonyMethod(typeof(ReconnectPrompt), nameof(ExitGamePrefix)));
            }
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("掉线提示: 挂载 AmongUsClient.ExitGame 失败: " + e.Message);
        }

        try
        {
            var disc = AccessTools.Method(typeof(InnerNetClient), nameof(InnerNetClient.DisconnectInternal), new[] { typeof(DisconnectReasons), typeof(string) })
                       ?? AccessTools.Method(typeof(InnerNetClient), nameof(InnerNetClient.DisconnectInternal));
            if (disc != null)
            {
                harmony.Patch(disc, prefix: new HarmonyMethod(typeof(ReconnectPrompt), nameof(DisconnectInternalPrefix)));
            }
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("掉线提示: 挂载 InnerNetClient.DisconnectInternal 失败: " + e.Message);
        }

        foreach (var name in new[] { "DoShow", "SetText", "ShowCustom" })
        {
            try
            {
                var m = AccessTools.Method(typeof(DisconnectPopup), name);
                if (m != null)
                {
                    harmony.Patch(m, postfix: new HarmonyMethod(typeof(ReconnectPrompt), nameof(PopupPostfix)));
                }
            }
            catch (System.Exception e)
            {
                NebulaResumeEntry.Log("掉线提示: 挂载 DisconnectPopup." + name + " 失败: " + e.Message);
            }
        }

        try
        {
            var close = AccessTools.Method(typeof(DisconnectPopup), nameof(DisconnectPopup.Close));
            if (close != null)
            {
                harmony.Patch(close, postfix: new HarmonyMethod(typeof(ReconnectPrompt), nameof(PopupClosePostfix)));
            }
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("掉线提示: 挂载 DisconnectPopup.Close 失败: " + e.Message);
        }
    }
}
