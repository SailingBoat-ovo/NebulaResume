// ============================================================
// ReplayMerge.cs — 对局记录(地图动态复盘)里, 重连的人前后对得上
//
// ▸ NoS 怎么记
//   · 轨迹: 每个回合开始时固定一份"本回合的玩家名单", 之后每 0.25 秒记录名单里每人的位置和状态;
//     散会 / 结算时把这一回合打包。复盘网页按玩家编号画图标、按编号对应轨迹。
//   · 事件(击杀、会议等)当时记录在场存活者的位置; 投票记录投票人和被投的人。
//   · 结算时把玩家表里每个身份各写一行玩家结果。
//
// ▸ 重连会出的问题
//   · 断线后旧身份在 NoS 里位置是 (0,0)、状态是死亡 → 本回合剩下的时间里, 复盘上这个人
//     变成停在地图原点的灵魂; 他重连回来的新身体不在本回合名单里, 移动完全没记。
//   · 下一回合起新身份单独一条轨迹, 玩家列表里同一个人出现两行(旧的那行标"掉线")。
//   · 房主结算前清理旧身份(移出 NoS 玩家表) → 房主这份记录里没有旧身份那一行,
//     他重连之前的轨迹整段对不上任何人, 网页上就不显示了。
//
// ▸ 怎么做(都只改记录, 不碰对局本身)
//   ① 采样时: 名单里的旧身份已断线、并且同名的人已经以新身份回到房间(且新身份不在本回合名单里)
//      → 这一格位置和状态改用新身体的。轨迹就从断线那一刻接着走下去。
//   ② 记录生成后: 把同一个人的几个身份合并成一个编号 —— 保留仍在房间里的那个(都不在就保留
//      编号最大的), 与结算总结的合并规则一致; 房主清理掉的旧身份按名字对到仍在房间里的人。
//      轨迹、事件、投票里的旧编号都改成保留的编号, 玩家结果只留一行。
//      同一回合里两条都有时, 以保留编号自己的那条为准。
//      另外把房主清理掉的身份补回记录的身份表, 游戏内历史回看按编号查人时不会查空。
//   · 游戏内的历史回看用的是原始事件和身份表, 这里不动它们。
//   · 其它读取 NoS 对局记录的插件拿到的也是合并后的记录。
// ============================================================

using System.Reflection;
using HarmonyLib;

namespace NebulaResume;

internal static class ReplayMerge
{
    // ── 房主结算清理掉的身份(本局) ──
    private static readonly Dictionary<byte, object> _purged = new();
    private static object? _purgedGame;

    /// <summary>StalePlayerSweep 把身份移出 NoS 玩家表时调用。</summary>
    internal static void NotePurged(object ngm, byte playerId, object player)
    {
        try
        {
            if (!ReferenceEquals(ngm, _purgedGame))
            {
                _purgedGame = ngm;
                _purged.Clear();
            }

            _purged[playerId] = player;
        }
        catch { }
    }

    internal static void Install(Harmony harmony)
    {
        try
        {
            var rec = ResumeTransition.Find("Nebula.Game.Statistics.MovementRecorder");
            var sample = rec?.GetMethod("Sample", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (sample != null)
            {
                _recordingField = rec!.GetField("recording", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                _stateOf = rec.GetMethod("StateOf", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                harmony.Patch(sample, postfix: new HarmonyMethod(typeof(ReplayMerge).GetMethod(nameof(SamplePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }

            var impl = ResumeTransition.Find("Nebula.Game.Statistics.ArchivedGameImpl");
            var ngmType = ResumeTransition.Find("Nebula.Game.NebulaGameManager");
            var ctor = impl != null && ngmType != null ? AccessTools.Constructor(impl, new[] { ngmType }) : null;
            if (ctor != null)
            {
                harmony.Patch(ctor,
                    postfix: new HarmonyMethod(typeof(ReplayMerge).GetMethod(nameof(ArchivePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }

            NebulaResumeEntry.Log("对局记录: " + (sample != null ? "已挂轨迹接续" : "未找到轨迹采样(跳过)")
                + " / " + (ctor != null ? "已挂身份合并" : "未找到记录生成(跳过)") + "。");
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("对局记录: 挂载失败: " + e.Message);
        }
    }

    // ============================================================
    // ① 采样: 断线的旧身份用新身体的位置接着记
    // ============================================================

    private static FieldInfo? _recordingField;
    private static MethodInfo? _stateOf;
    private static PropertyInfo? _playersProp, _pointsProp, _statesProp;
    private static bool _sampleLogged;

    private static void SamplePostfix(object __instance)
    {
        try
        {
            var recording = _recordingField?.GetValue(__instance);
            if (recording == null)
            {
                return;
            }

            if (_playersProp == null)
            {
                var rt = recording.GetType();
                _playersProp = rt.GetProperty("Players");
                _pointsProp = rt.GetProperty("Points");
                _statesProp = rt.GetProperty("States");
            }

            if (_playersProp?.GetValue(recording) is not Player[] players)
            {
                return;
            }

            // 常见情况: 名单里没人断线, 什么都不做。
            var any = false;
            for (var i = 0; i < players.Length; i++)
            {
                if (players[i] != null && Disconnected(players[i]))
                {
                    any = true;
                    break;
                }
            }

            if (!any || _pointsProp?.GetValue(recording) is not List<float>[] points
                || _statesProp?.GetValue(recording) is not List<int>[] states)
            {
                return;
            }

            // 仍在房间里的人(按名字), 以及本回合名单里已有的编号。
            var inList = new HashSet<byte>();
            foreach (var p in players)
            {
                if (p != null)
                {
                    inList.Add(p.PlayerId);
                }
            }

            Dictionary<string, Player>? present = null;
            HashSet<string>? ambiguous = null;

            for (var i = 0; i < players.Length; i++)
            {
                var old = players[i];
                if (old == null || !Disconnected(old))
                {
                    continue;
                }

                if (present == null)
                {
                    present = new Dictionary<string, Player>();
                    ambiguous = new HashSet<string>();
                    foreach (var p in Player.AllPlayers)
                    {
                        if (p == null || Disconnected(p))
                        {
                            continue;
                        }

                        var n = NameOf(p);
                        if (n.Length == 0)
                        {
                            continue;
                        }

                        if (present.ContainsKey(n))
                        {
                            ambiguous!.Add(n);
                        }
                        else
                        {
                            present[n] = p;
                        }
                    }
                }

                var name = NameOf(old);
                if (name.Length == 0 || ambiguous!.Contains(name) || !present.TryGetValue(name, out var now)
                    || ReferenceEquals(now, old) || inList.Contains(now.PlayerId))
                {
                    continue;
                }

                var pt = points[i];
                var st = states[i];
                if (pt.Count < 2 || st.Count < 1)
                {
                    continue;
                }

                var pos = ((IGameObject)now).Position;
                pt[pt.Count - 2] = (float)System.Math.Round(pos.x, 1);
                pt[pt.Count - 1] = (float)System.Math.Round(pos.y, 1);

                if (_stateOf != null)
                {
                    try { st[st.Count - 1] = System.Convert.ToInt32(_stateOf.Invoke(null, new object[] { now })); } catch { }
                }

                if (!_sampleLogged)
                {
                    _sampleLogged = true;
                    NebulaResumeEntry.Log("对局记录: 旧身份 " + old.PlayerId + " 的轨迹改用重连回来的身体 " + now.PlayerId + " 继续记录(本回合)。");
                }
            }
        }
        catch { }
    }

    // ============================================================
    // ② 生成对局记录: 放回清理掉的身份 → 合并同一个人
    // ============================================================

    private static void ArchivePostfix(object __instance, object __0)
    {
        _sampleLogged = false;

        // 游戏内的历史回看按编号查身份: 房主清理掉的身份补回身份表, 免得查不到人。
        try { AddPurgedToPlayerTable(__instance, __0); } catch { }

        try
        {
            Merge(__instance, ReferenceEquals(__0, _purgedGame) ? _purged : null);
        }
        catch (System.Exception e)
        {
            NebulaResumeEntry.Log("对局记录: 合并重连身份失败(记录按原样保存): " + e.Message);
        }
    }

    private static void AddPurgedToPlayerTable(object archive, object game)
    {
        if (!ReferenceEquals(game, _purgedGame) || _purged.Count == 0)
        {
            return;
        }

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        if (archive.GetType().GetField("players", F)?.GetValue(archive) is not System.Collections.IDictionary table)
        {
            return;
        }

        var implType = ResumeTransition.Find("Nebula.Game.Statistics.ArchivedPlayerImpl");
        if (implType == null)
        {
            return;
        }

        foreach (var kv in _purged)
        {
            try
            {
                if (!table.Contains(kv.Key))
                {
                    table.Add(kv.Key, System.Activator.CreateInstance(implType, kv.Value));
                }
            }
            catch { }
        }
    }

    private static void Merge(object archive, Dictionary<byte, object>? purged)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var t = archive.GetType();
        var resultsField = t.GetField("playerResults", F);
        var phasesField = t.GetField("movementPhases", F);
        var eventsField = t.GetField("eventRecords", F);
        var votesField = t.GetField("voteResults", F);

        if (resultsField?.GetValue(archive) is not ArchivedPlayerResult[] results)
        {
            return;
        }

        // ── 谁和谁是同一个人 ──
        var map = new Dictionary<byte, byte>();   // 旧编号 → 保留的编号
        foreach (var group in results.Where(r => r != null && r.Name.Length > 0).GroupBy(r => r.Name))
        {
            var list = group.ToList();
            if (list.Count < 2)
            {
                continue;
            }

            var present = list.Where(r => !r.IsDisconnected).ToList();
            if (present.Count >= 2)
            {
                continue;   // 同名的不同玩家
            }

            var keep = present.Count == 1 ? present[0] : list.OrderByDescending(r => r.PlayerId).First();
            foreach (var r in list)
            {
                if (r.PlayerId != keep.PlayerId)
                {
                    map[r.PlayerId] = keep.PlayerId;
                }
            }
        }

        // 房主结算前清理掉的旧身份: 记录里已经没有它的那一行, 按名字找仍在房间里的人。
        if (purged != null)
        {
            foreach (var kv in purged)
            {
                if (map.ContainsKey(kv.Key) || results.Any(r => r != null && r.PlayerId == kv.Key) || kv.Value is not Player gone)
                {
                    continue;
                }

                var name = NameOf(gone);
                var keep = results.Where(r => r != null && r.Name == name && !r.IsDisconnected).ToList();
                if (name.Length > 0 && keep.Count == 1)
                {
                    map[kv.Key] = keep[0].PlayerId;
                }
            }
        }

        if (map.Count == 0)
        {
            return;
        }

        byte To(byte id) => map.TryGetValue(id, out var k) ? k : id;

        // ── 玩家结果: 只留保留的那一行 ──
        resultsField.SetValue(archive, results.Where(r => r == null || !map.ContainsKey(r.PlayerId)).ToArray());

        // ── 轨迹 ──
        var movedTracks = 0;
        if (phasesField?.GetValue(archive) is ArchivedMovementPhase[] phases)
        {
            var outPhases = new ArchivedMovementPhase[phases.Length];
            for (var i = 0; i < phases.Length; i++)
            {
                var ph = phases[i];
                if (ph == null || ph.Tracks == null || !ph.Tracks.Any(tr => tr != null && map.ContainsKey(tr.PlayerId)))
                {
                    outPhases[i] = ph!;
                    continue;
                }

                var own = new HashSet<byte>(ph.Tracks.Where(tr => tr != null && !map.ContainsKey(tr.PlayerId)).Select(tr => tr.PlayerId));
                var tracks = new List<ArchivedMovementTrack>();
                var chosen = new Dictionary<byte, ArchivedMovementTrack>();

                foreach (var tr in ph.Tracks)
                {
                    if (tr == null)
                    {
                        continue;
                    }

                    if (!map.TryGetValue(tr.PlayerId, out var keep))
                    {
                        tracks.Add(tr);
                        continue;
                    }

                    if (own.Contains(keep))
                    {
                        continue;   // 这一回合保留编号自己有轨迹, 以它为准
                    }

                    // 同一回合同一个人有多条旧轨迹(多次重连): 取有效采样最多的一条。
                    if (!chosen.TryGetValue(keep, out var cur) || Useful(tr) > Useful(cur))
                    {
                        chosen[keep] = tr;
                    }
                }

                foreach (var kv in chosen)
                {
                    tracks.Add(new ArchivedMovementTrack(kv.Key, kv.Value.Points, kv.Value.States));
                    movedTracks++;
                }

                outPhases[i] = new ArchivedMovementPhase(ph.StartTime, ph.Interval, tracks, ph.FakeTracks, ph.InitialObjectIds);
            }

            phasesField.SetValue(archive, outPhases);
        }

        // ── 事件 ──
        if (eventsField?.GetValue(archive) is ArchivedGameEventRecord[] events)
        {
            var outEvents = new ArchivedGameEventRecord[events.Length];
            for (var i = 0; i < events.Length; i++)
            {
                var ev = events[i];
                if (ev == null || !Touches(ev, map))
                {
                    outEvents[i] = ev!;
                    continue;
                }

                var targets = (ev.TargetIds ?? System.Array.Empty<byte>()).Select(To).Distinct().ToArray();
                var positions = new List<ArchivedEventPosition>();
                var seen = new HashSet<byte>((ev.Positions ?? System.Array.Empty<ArchivedEventPosition>())
                    .Where(p => p != null && !map.ContainsKey(p.PlayerId)).Select(p => p.PlayerId));
                foreach (var p in ev.Positions ?? System.Array.Empty<ArchivedEventPosition>())
                {
                    if (p == null)
                    {
                        continue;
                    }

                    if (!map.ContainsKey(p.PlayerId))
                    {
                        positions.Add(p);
                    }
                    else if (seen.Add(To(p.PlayerId)))
                    {
                        positions.Add(new ArchivedEventPosition(To(p.PlayerId), p.X, p.Y));
                    }
                }

                outEvents[i] = new ArchivedGameEventRecord(ev.VariationId, ev.Time,
                    ev.SourceId.HasValue ? (byte?)To(ev.SourceId.Value) : null, targets, ev.DetailTranslationKey, positions);
            }

            eventsField.SetValue(archive, outEvents);
        }

        // ── 投票 ──
        if (votesField?.GetValue(archive) is ArchivedVoteResult[] votes)
        {
            var outVotes = new ArchivedVoteResult[votes.Length];
            for (var i = 0; i < votes.Length; i++)
            {
                var v = votes[i];
                if (v == null)
                {
                    outVotes[i] = v!;
                    continue;
                }

                var casts = (v.Votes ?? System.Array.Empty<ArchivedVoteCast>())
                    .Select(c => c == null ? c! : new ArchivedVoteCast(To(c.VoterId), To(c.VotedForId))).ToArray();
                var swaps = (v.Swaps ?? System.Array.Empty<ArchivedVoteSwap>())
                    .Select(s => s == null ? s! : new ArchivedVoteSwap(To(s.From), To(s.To))).ToArray();
                outVotes[i] = new ArchivedVoteResult(v.Time, casts, swaps);
            }

            votesField.SetValue(archive, outVotes);
        }

        NebulaResumeEntry.Log("对局记录: 合并重连身份 [" + string.Join(", ", map.Select(kv => kv.Key + "→" + kv.Value))
            + "], 接上轨迹 " + movedTracks + " 段。");
    }

    private static bool Touches(ArchivedGameEventRecord ev, Dictionary<byte, byte> map)
    {
        if (ev.SourceId.HasValue && map.ContainsKey(ev.SourceId.Value))
        {
            return true;
        }

        if (ev.TargetIds != null && ev.TargetIds.Any(map.ContainsKey))
        {
            return true;
        }

        return ev.Positions != null && ev.Positions.Any(p => p != null && map.ContainsKey(p.PlayerId));
    }

    /// <summary>有效采样数: 不算"死亡且在 (0,0)"(断线后的占位)。</summary>
    private static int Useful(ArchivedMovementTrack tr)
    {
        var n = 0;
        var pts = tr.Points;
        var sts = tr.States;
        for (var i = 0; i < sts.Count && i * 2 + 1 < pts.Count; i++)
        {
            if (!((sts[i] & 1) != 0 && pts[i * 2] == 0f && pts[i * 2 + 1] == 0f))
            {
                n++;
            }
        }

        return n;
    }

    private static bool Disconnected(Player p)
    {
        try { return p.IsDisconnected; } catch { return false; }
    }

    private static string NameOf(Player p)
    {
        try { return ((IPlayerlike)p).Name ?? ""; } catch { return ""; }
    }
}
