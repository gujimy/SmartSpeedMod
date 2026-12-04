using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GameLogic;
using Tools;
using UI;

namespace SmartSpeedMod
{
    /// <summary>
    /// 内置回合时钟补偿：原生变速时，把游戏里各类倒计时的"起点"按倍率往后推，
    /// 让它们仍按真实时间流逝（动画/战斗/别人回合仍满倍速）。
    ///
    /// 核心公式（Timer 没有 elapsed 字段，已用时长是算出来的 clock - start）：
    ///   delta = 这帧时钟推进(游戏秒) = clock - 上一帧的 clock
    ///   push  = delta - delta / 倍率
    ///   _startTime += push   →  已用时长每帧只涨 delta/倍率（真实速度）
    ///
    /// 只改 Timer 实例内部字段，绝不碰全局时间；try/catch + 引用去重，失败安全降级。
    /// 参考 CesiumLoader 官方 TurnClockMod 的实现（反编译确认 Timer 为 IL2CPP 内嵌类型，
    /// 成员名 _startTime / _lastUpdateTime 靠运行时探针）。
    /// </summary>
    internal sealed class TurnClockCompensator
    {
        // Timer 内部成员候选名（实测 UnityTimer.Timer）
        private static readonly string[] StartNames = { "_startTime", "startTime", "m_StartTime", "<startTime>k__BackingField" };
        private static readonly string[] ClockNames = { "_lastUpdateTime", "lastUpdateTime", "_lastTickTime", "m_LastUpdateTime" };
        private static readonly string[] DurationNames = { "duration", "_duration", "m_Duration" };
        private static readonly string[] DoneNames = { "isDone", "isCompleted", "isCancelled" };

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const float MinElapsed = 0.05f;

        private readonly TimerMember _start = new TimerMember(StartNames);
        private readonly TimerMember _clock = new TimerMember(ClockNames);
        private readonly TimerMember _duration = new TimerMember(DurationNames);
        private readonly TimerMember[] _done = { new TimerMember(DoneNames) };

        // 每个 Timer 上一帧的 clock 值（引用比较，防止同实例被多入口重复补偿）
        private readonly Dictionary<object, float> _prevClock = new Dictionary<object, float>(RefComparer.Instance);
        private readonly HashSet<object> _ticked = new HashSet<object>(RefComparer.Instance);
        private readonly List<object> _own = new List<object>();
        private readonly List<object> _alive = new List<object>();

        private bool _membersResolved;
        private bool _membersBroken;
        private FieldInfo _timerDictField;
        private FieldInfo _panelDictField;
        private FieldInfo _storyWindowField;
        private bool _hostFieldsResolved;

        internal bool Enabled { get; set; }
        internal bool HeroSelect { get; set; }
        internal bool Settlement { get; set; }
        internal bool RoomWait { get; set; }
        internal bool StoryAuto { get; set; }

        /// <summary>每帧补偿；speed 必须是已确认的原生倍率（未知时不要调用）。</summary>
        internal void Tick(double speed)
        {
            if (!Enabled || _membersBroken || !(speed > 1.0001)) return;
            try
            {
                _ticked.Clear();
                _own.Clear();
                _alive.Clear();

                CollectOwnTimers(_own);
                CollectUiTimers(_alive);

                int total = _own.Count + _alive.Count;
                if (total == 0) { _prevClock.Clear(); return; }

                if (!_membersResolved)
                {
                    object probe = _own.Count > 0 ? _own[0] : (_alive.Count > 0 ? _alive[0] : null);
                    if (probe == null) return;
                    if (!_start.Resolve(probe) || !_clock.Resolve(probe))
                    {
                        _membersBroken = true;
                        return;
                    }
                    _duration.Resolve(probe);
                    for (int i = 0; i < _done.Length; i++) _done[i].Resolve(probe);
                    _membersResolved = true;
                }

                for (int i = 0; i < _own.Count; i++) TickTimer(_own[i], speed);
                for (int i = 0; i < _alive.Count; i++) TickTimer(_alive[i], speed);
                Prune();
            }
            catch
            {
                // 反射遇到意外类型时安全降级：本帧不补偿，下帧重试；绝不崩游戏。
            }
        }

        private void TickTimer(object timer, double speed)
        {
            if (timer == null || IsFinished(timer)) return;
            if (!_ticked.Add(timer)) return; // 同一实例本帧只处理一次，避免过度补偿

            float clock, start;
            if (!_clock.TryRead(timer, out clock)) return;
            if (!_start.TryRead(timer, out start)) return;

            float prev;
            if (!_prevClock.TryGetValue(timer, out prev))
            {
                _prevClock[timer] = clock; // 首帧只记基准，不写
                return;
            }

            float delta = clock - prev;
            _prevClock[timer] = clock;
            if (delta <= 0f || delta > 2f) return; // 暂停/切场景的大跳变不补偿

            float push = delta - (float)(delta / speed);
            float newStart = start + push;
            float maxStart = clock - MinElapsed;
            if (newStart > maxStart) newStart = maxStart;
            _start.TryWrite(timer, newStart);
        }

        private bool IsFinished(object timer)
        {
            for (int i = 0; i < _done.Length; i++)
            {
                object v;
                if (_done[i].TryRead(timer, out v) && v is bool && (bool)v) return true;
            }
            return false;
        }

        private void Prune()
        {
            if (_prevClock.Count < 32) return;
            var keys = new List<object>(_prevClock.Keys);
            int limit = keys.Count - 64;
            for (int i = 0; i < keys.Count && i < limit; i++) _prevClock.Remove(keys[i]);
        }

        internal void Clear()
        {
            _prevClock.Clear();
            _ticked.Clear();
            _own.Clear();
            _alive.Clear();
        }

        // ---------- 收集各类计时器 ----------

        private void CollectOwnTimers(List<object> outList)
        {
            try
            {
                if (_timerDictField == null)
                    _timerDictField = typeof(OperationTimer).GetField("timerDict", BindingFlags.Static | BindingFlags.NonPublic);
                var dict = _timerDictField == null ? null : _timerDictField.GetValue(null) as IDictionary;
                if (dict == null) return;
                foreach (DictionaryEntry e in dict)
                    if (e.Value != null) outList.Add(e.Value);
            }
            catch { }
        }

        private void CollectUiTimers(List<object> outList)
        {
            if (!HeroSelect && !Settlement && !RoomWait && !StoryAuto) return;
            try
            {
                if (!_hostFieldsResolved)
                {
                    Type uiType = typeof(UIManager);
                    _panelDictField = uiType.GetField("_cachedPanelDict", Flags);
                    _storyWindowField = uiType.GetField("_cachedStoryWindow", Flags);
                    _hostFieldsResolved = true;
                }
                if (!SimpleSingletonProvider<UIManager>.hasInstance) return;
                UIManager ui = SimpleSingletonProvider<UIManager>.inst;
                if (ui == null) return;

                var dict = _panelDictField == null ? null : _panelDictField.GetValue(ui) as IDictionary;
                if (dict != null)
                {
                    foreach (DictionaryEntry e in dict)
                    {
                        object panel = e.Value;
                        if (panel == null) continue;
                        string name = panel.GetType().Name;
                        if (HeroSelect && name == "RoomHeroPanel") AddFields(panel, "timeLimiter", outList);
                        else if (Settlement && name == "BattleSettlementPanel") AddFields(panel, "operateTimer", outList);
                        else if (RoomWait && name == "RoomWaitPanel") { AddFields(panel, "roomTimer", outList); AddFields(panel, "masterKickTimer", outList); }
                    }
                }

                if (StoryAuto && _storyWindowField != null)
                {
                    object story = _storyWindowField.GetValue(ui);
                    if (story != null) AddFields(story, "AutoTimer", outList);
                }
            }
            catch { }
        }

        private static void AddFields(object host, string fieldName, List<object> outList)
        {
            try
            {
                FieldInfo f = host.GetType().GetField(fieldName, Flags);
                if (f == null) return;
                object t = f.GetValue(host);
                if (t != null) outList.Add(t);
            }
            catch { }
        }

        // ---------- Timer 成员读写（支持字段与属性）----------

        private sealed class TimerMember
        {
            private readonly string[] _names;
            private MemberInfo _member;

            internal TimerMember(string[] names) { _names = names; }

            internal bool Resolve(object timer)
            {
                if (_member != null) return true;
                Type t = timer.GetType();
                for (int i = 0; i < _names.Length; i++)
                {
                    _member = t.GetField(_names[i], Flags);
                    if (_member == null) _member = t.GetProperty(_names[i], Flags);
                    if (_member != null) return true;
                }
                return false;
            }

            internal bool TryRead(object timer, out object value)
            {
                value = null;
                try
                {
                    if (_member is FieldInfo) value = ((FieldInfo)_member).GetValue(timer);
                    else if (_member is PropertyInfo) value = ((PropertyInfo)_member).GetValue(timer, null);
                    return value != null;
                }
                catch { return false; }
            }

            internal bool TryRead(object timer, out float value)
            {
                value = 0f;
                object o;
                if (!TryRead(timer, out o)) return false;
                if (o is float) { value = (float)o; return true; }
                if (o is double) { value = (float)(double)o; return true; }
                if (o is int) { value = (int)o; return true; }
                return false;
            }

            internal bool TryWrite(object timer, float value)
            {
                try
                {
                    if (_member is FieldInfo) { ((FieldInfo)_member).SetValue(timer, value); return true; }
                    if (_member is PropertyInfo) { ((PropertyInfo)_member).SetValue(timer, value, null); return true; }
                }
                catch { }
                return false;
            }
        }

        private sealed class RefComparer : IEqualityComparer<object>
        {
            internal static readonly RefComparer Instance = new RefComparer();
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }
    }
}
