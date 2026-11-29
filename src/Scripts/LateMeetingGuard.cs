// ============================================================
// LateMeetingGuard.cs — 会议快结束才进来的重连者: 赶不上散会就主动离开
//
// ▸ 问题
//   会议中进来的人要先等身体和装扮, 再在本机补搭会议界面, 这要好几秒。
//   如果这期间房主那边的投票已经结束, 本机的会议就收不到结束信号,
//   一直停在投票界面。其他人散会后要等所有人完成同步才能继续,
//   这个人永远不会来 —— 全房卡在散会结算上, 带自动踢人的模组会在十几秒后把他踢掉。
//   被踢出在服务端算"踢出", 会议中进来的保槽就不会归还。
//
// ▸ 做法
//   服务端在投票快结束时已经不再放人进来(见服务端 MeetingGate); 这里是兜底:
//   本机是会议中进来的人、本机会议还没到结果展示, 而房主广播说他那边已经
//   过了投票(结果展示 / 放逐动画), 持续 2 秒以上 → 主动离开房间。
//   主动离开 = 普通退出, 服务端把保槽原样还回去, 散会后再进就是普通续局。
// ============================================================

namespace NebulaResume;

internal static class LateMeetingGuard
{
    /// <summary>"房主已散会、本机还在投票"要持续多久才算数(秒)。正常的结果帧到达只差几百毫秒。</summary>
    private const float ConfirmSeconds = 2f;

    private static float _since = -1f;

    /// <summary>由 Entry.Tick 每秒调用。</summary>
    internal static void Tick()
    {
        if (!LocalBehindHost())
        {
            _since = -1f;
            return;
        }

        var now = UnityEngine.Time.unscaledTime;
        if (_since < 0f)
        {
            _since = now;
            NebulaResumeEntry.Log("会议过晚检查: 房主那边已经过了投票, 本机会议还停在投票 → " + (int)ConfirmSeconds + " 秒后仍如此就主动离开。");
            return;
        }

        if (now - _since < ConfirmSeconds)
        {
            return;
        }

        _since = -1f;
        ResumeTransition.RefuseByLateMeeting("会议过晚");
    }

    /// <summary>本机是会议中进来的人, 且本机的会议落后于房主(房主已过投票, 本机还没有)。</summary>
    private static bool LocalBehindHost()
    {
        if (ResumeTransition.RefusedByMeeting || !MeetingDefer.Engaged)
        {
            return false;
        }

        AmongUsClient? client = null;
        try { client = AmongUsClient.Instance; } catch { }
        if (client == null)
        {
            return false;
        }

        var amHost = true;
        try { amHost = client.AmHost; } catch { }
        if (amHost || !MeetingFlag.HostPastVoting)
        {
            return false;
        }

        // 本机已经在放逐动画里 = 跟上了。
        if (ExileController.Instance != null)
        {
            return false;
        }

        var meeting = MeetingHud.Instance;
        if (meeting == null)
        {
            // 会议界面还在等身体 / 装扮, 没搭起来。
            return MeetingDefer.Deferring;
        }

        int state;
        try { state = (int)meeting.state; } catch { return false; }

        // 4 = 结果展示, 5 = 散会中: 本机已经收到结果, 只是稍慢。
        return state < 4;
    }
}
