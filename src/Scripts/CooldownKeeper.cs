// ============================================================
// CooldownKeeper.cs — 重连后技能冷却接着算, 不从头计时
//
// ▸ 问题
//   掉线时本机的 NoS 对局整个被拆掉, 重连后职业 / 附加职业是重新装上的,
//   所有带冷却的技能按钮都是新建的 —— 冷却从满值重新开始。
//
// ▸ 做法
//   · 对局中每秒记一次本机所有技能按钮的冷却剩余(含 NoS 的击杀按钮)和原版击杀冷却。
//   · 离开对局时把最后一份冻结下来。
//   · 重连恢复成功后, 如果掉线后【没有开过会】, 按"剩余 - 掉线时长"把冷却写回去
//     (就像掉线期间冷却照常在走)。只会缩短, 不会把冷却变长。
//   · 掉线后开过会: 不处理 —— 散会后 NoS 本来就会重新计算冷却。
//
// ▸ 按钮怎么对上
//   按钮按"所属对象类型 + 按钮文字 + 同名序号"对应; 文字对不上(例如带剩余次数)时
//   退回"所属对象类型 + 序号"。职业和附加职业每次安装创建按钮的顺序是固定的。
//
// ▸ 限制
//   记录只存在本机内存里: 游戏进程被关掉再重开就没有了, 那时照旧从头计时。
// ============================================================

using System.Reflection;

namespace NebulaResume;

internal static class CooldownKeeper
{
    private sealed class ButtonRecord
    {
        public string Key = "";
        public string LooseKey = "";
        public float Left;
    }

    private sealed class Snapshot
    {
        public int GameId;
        public float At;
        public float KillTimer;
        public readonly List<ButtonRecord> Buttons = new();
    }

    /// <summary>对局中每秒更新的最新记录。</summary>
    private static Snapshot? _live;

    /// <summary>离开对局时冻结的记录(等重连恢复时用)。</summary>
    private static Snapshot? _saved;

    private static float _nextCaptureAt;

    /// <summary>重连恢复后什么时候写回冷却(-1 = 不需要)。</summary>
    private static float _restoreAt = -1f;
    private static int _restoreTries;

    /// <summary>记录最多保留多久(秒), 超过就不用了(对应服务端的保槽时长)。</summary>
    private const float MaxOfflineSeconds = 330f;

    /// <summary>由 Entry.Tick 每帧调用。</summary>
    internal static void Tick()
    {
        var now = UnityEngine.Time.unscaledTime;

        if (_restoreAt >= 0f)
        {
            if (now >= _restoreAt)
            {
                TryRestore(now);
            }

            return;   // 写回之前不记录: 这时的按钮是刚装上的满冷却
        }

        if (!InStableGame())
        {
            if (_live != null && ShipStatus.Instance == null)
            {
                _saved = _live;
                _live = null;
                NebulaResumeEntry.Log("冷却保存: 已离开对局, 冻结掉线前的冷却(" + _saved.Buttons.Count + " 个按钮, 击杀冷却 "
                    + _saved.KillTimer.ToString("F1") + " 秒)。");
            }

            return;
        }

        if (now < _nextCaptureAt)
        {
            return;
        }

        _nextCaptureAt = now + 1f;
        _live = Capture(now);
    }

    /// <summary>重连状态包应用成功后调用。</summary>
    internal static void ScheduleRestore()
    {
        _restoreAt = UnityEngine.Time.unscaledTime + 1.5f;   // 等职业 / 附加职业把按钮建好
        _restoreTries = 0;
        _live = null;
    }

    /// <summary>本机正在正常游玩: NoS 已开局、没有开会、不在一次未完成的重连里。</summary>
    private static bool InStableGame()
    {
        try
        {
            if (ShipStatus.Instance == null || PlayerControl.LocalPlayer == null || AmongUsClient.Instance == null)
            {
                return false;
            }

            if (MeetingHud.Instance != null || ExileController.Instance != null)
            {
                return false;
            }

            if (ReconnectPrompt.AttemptOpen || MeetingDefer.Engaged)
            {
                return false;
            }

            var ngmType = ResumeTransition.Find("Nebula.Game.NebulaGameManager");
            var ngm = ngmType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            var state = ngm == null ? null : ngmType!.GetProperty("GameState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ngm);
            return state != null && state.ToString() != "NotStarted";
        }
        catch
        {
            return false;
        }
    }

    private static Snapshot Capture(float now)
    {
        var snap = new Snapshot { At = now };
        try { snap.GameId = AmongUsClient.Instance.GameId; } catch { }
        try { snap.KillTimer = PlayerControl.LocalPlayer.killTimer; } catch { }

        foreach (var (key, loose, button) in Buttons())
        {
            try
            {
                var timer = button.CoolDownTimer;
                if (timer == null)
                {
                    continue;
                }

                snap.Buttons.Add(new ButtonRecord { Key = key, LooseKey = loose, Left = timer.CurrentTime });
            }
            catch { }
        }

        return snap;
    }

    private static void TryRestore(float now)
    {
        var saved = _saved;

        if (RejoinPlacement.MeetingSinceDisconnect)
        {
            Finish("掉线后开过会 → 散会时 NoS 已经重新计算冷却, 不处理。");
            return;
        }

        if (saved == null)
        {
            Finish("没有掉线前的冷却记录(可能是游戏重开过) → 照旧从头计时。");
            return;
        }

        var gameId = 0;
        try { gameId = AmongUsClient.Instance.GameId; } catch { }
        var offline = now - saved.At;
        if (saved.GameId != gameId || offline > MaxOfflineSeconds || offline < 0f)
        {
            Finish("掉线前的冷却记录不是这个房间的或太旧(" + offline.ToString("F0") + " 秒) → 不处理。");
            return;
        }

        var current = Buttons();
        if (current.Count == 0 && saved.Buttons.Count > 0 && _restoreTries < 4)
        {
            _restoreTries++;
            _restoreAt = now + 1f;   // 按钮还没建好, 稍后再试
            return;
        }

        var exact = new Dictionary<string, float>();
        var loose = new Dictionary<string, float>();
        foreach (var r in saved.Buttons)
        {
            exact[r.Key] = r.Left;
            loose[r.LooseKey] = r.Left;
        }

        var applied = 0;
        var parts = new List<string>();
        foreach (var (key, looseKey, button) in current)
        {
            try
            {
                if (!exact.TryGetValue(key, out var left) && !loose.TryGetValue(looseKey, out left))
                {
                    continue;
                }

                var timer = button.CoolDownTimer;
                if (timer == null)
                {
                    continue;
                }

                var target = System.Math.Max(0f, left - offline);
                var now2 = timer.CurrentTime;
                if (target >= now2 - 0.05f)
                {
                    continue;   // 只缩短, 不把冷却变长
                }

                timer.Start((float?)target);
                applied++;
                parts.Add(key + " " + now2.ToString("F0") + "→" + target.ToString("F0"));
            }
            catch (System.Exception e)
            {
                NebulaResumeEntry.Log("冷却恢复: 按钮 " + key + " 写回失败: " + e.Message);
            }
        }

        // 原版击杀冷却(用原版击杀按钮的职业)。
        try
        {
            var lp = PlayerControl.LocalPlayer;
            var target = System.Math.Max(0f, saved.KillTimer - offline);
            if (lp != null && saved.KillTimer > 0.5f && target < lp.killTimer - 0.05f)
            {
                var before = lp.killTimer;
                typeof(Nebula.Patches.PlayerUpdatePatch)
                    .GetMethod("EditLocalKillTimer", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.Invoke(null, new object[] { target });
                lp.killTimer = target;
                applied++;
                parts.Add("原版击杀 " + before.ToString("F0") + "→" + target.ToString("F0"));
            }
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("冷却恢复: 原版击杀冷却写回失败: " + e.Message);
        }

        Finish("掉线 " + offline.ToString("F0") + " 秒, 写回 " + applied + " 项"
            + (parts.Count > 0 ? " [" + string.Join("; ", parts) + "]" : "") + "。");
    }

    private static void Finish(string message)
    {
        NebulaResumeEntry.Log("冷却恢复: " + message);
        _restoreAt = -1f;
        _saved = null;
        _live = null;
        _nextCaptureAt = UnityEngine.Time.unscaledTime + 1f;
    }

    // ── 本机所有技能按钮 ──

    private static FieldInfo? _operatorsDic;

    private static List<(string key, string loose, ModAbilityButtonImpl button)> Buttons()
    {
        var list = new List<(string, string, ModAbilityButtonImpl)>();
        var gom = Nebula.Game.GameOperatorManager.Instance;
        if (gom == null)
        {
            return list;
        }

        System.Collections.IDictionary? owners = null;
        try
        {
            _operatorsDic ??= typeof(Nebula.Game.GameOperatorManager).GetField("operatorsDic", BindingFlags.Instance | BindingFlags.NonPublic);
            owners = _operatorsDic?.GetValue(gom) as System.Collections.IDictionary;
        }
        catch { }

        var exactCount = new Dictionary<string, int>();
        var looseCount = new Dictionary<string, int>();

        List<IGameOperator> ops;
        try { ops = gom.AllOperators.ToList(); } catch { return list; }

        foreach (var op in ops)
        {
            if (op is not ModAbilityButtonImpl button)
            {
                continue;
            }

            try
            {
                if (((ILifespan)button).IsDeadObject)
                {
                    continue;
                }
            }
            catch { continue; }

            var owner = "?";
            try
            {
                if (owners != null && owners.Contains(op) && owners[op] is object o)
                {
                    owner = o.GetType().FullName ?? "?";
                }
            }
            catch { }

            var label = "";
            try { label = button.VanillaButton?.buttonLabelText?.text ?? ""; } catch { }

            var ek = owner + "|" + label;
            exactCount.TryGetValue(ek, out var en);
            exactCount[ek] = en + 1;

            looseCount.TryGetValue(owner, out var ln);
            looseCount[owner] = ln + 1;

            list.Add((ek + "#" + en, owner + "#" + ln, button));
        }

        return list;
    }
}
