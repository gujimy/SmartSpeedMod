using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using CesiumLoader.SDK.Configuration;
using CesiumLoader.SDK.Engine;
using CesiumLoader.SDK.Gameplay;
using CesiumLoader.SDK.Inputs;
using CesiumLoader.SDK.Logging;
using CesiumLoader.SDK.Mods;
using CesiumLoader.SDK.Speed;
using CesiumLoader.SDK.UserInterface;
using Core.Scene;
using GameLogic;
using Tools;
using UI;
using UnityEngine;

namespace SmartSpeedMod
{
    /// <summary>
    /// 局内平时按设定倍率加速，只有本人操作倒计时在运行时才恢复 1x。
    /// RawAction 只登记本人操作序号，不代表倒计时已开始或操作已完成。
    /// </summary>
    public sealed class SmartSpeedController : ModBase
    {
        private const double DefaultSpeed = 2.0;
        private const double MinSpeed = 1.0;
        private const double MaxSpeed = 10.0;   // 放宽到 10x
        private const double SpeedStep = 0.5;

        private ModConfig _config;
        private SpeedHud _hud;

        private bool _showHud = true;
        private float _hudX = 0f;                      // HUD 距右边缘距离（右下角）
        private float _hudY = 0f;                      // HUD 距底部距离（右下角）
        private int _hudFontSize = 30;

        private bool _inGame;                          // 当前是否在游戏局内
        private bool _settlementPanelActive;           // 结算点赞面板不受局内或倒计时设置影响
        private bool _accelerateInGameOnly = true;     // 仅局内加速（大厅等不加速）

        private double _targetSpeed = DefaultSpeed;
        private bool _timerDetectEnabled = true;
        private bool _notifyEnabled = true;
        private bool _smartEnabled = true;
        private bool _allowCoexist;                // 是否与 SpeedHackMod 共存（默认 false）
        private bool _turnClockEnabled = true;     // 内置回合时钟补偿总开关

        // 内置回合时钟补偿（原生变速时让倒计时按真实时间走）
        private TurnClockCompensator _turnClock;
        private bool _turnClockActive;             // 是否实际启用（外部 TurnClockMod 存在时让渡）
        private bool _turnClockChecked;            // 是否已做过让渡检测
        private double _lastConfirmedSpeed = 1.0;  // 最近一次确认的原生倍率（未确认则本帧不补偿）
        private double _lastSpeedConfirmAt;        // 倍率读取节流（真实时间秒）

        private KeyCode _speedUpKey = KeyCode.Equals;
        private KeyCode _speedDownKey = KeyCode.Minus;

        private RoomInfo _actionRoom;
        private readonly List<long> _ownActionSns = new List<long>();
        private bool _ownCountdownActive;

        private double _appliedSpeed = 1.0;
        private double _lastRequestedSpeed;
        private bool _awaitingSpeedAck;
        private bool _speedSetFailed;
        private DateTime _lastSpeedRequestAt;
        private bool _ready;
        private bool _eventsHooked;
        private bool _disabledByConflict;          // 检测到 SpeedHackMod 冲突而停用

        private float _nextPollAt;
        private float _nextKeyRepeatAt;
        private const float PollInterval = 0.15f;
        private const double SpeedAckTimeout = 2.5;
        private const double SpeedDriftRetryDelay = 0.5;
        private const float SaveDelaySec = 1.0f;
        private float _saveAt;

        public override string Version => "1.0.1";
        public override string Name => "SmartSpeedMod";

        public override void OnInitialize()
        {
            _config = Config;
            LoadConfig();

            // 与内置 SpeedHackMod 互斥：它会把原生倍率>1x 主动压回 1x，导致本模组加速失效/反复拉锯。
            // 默认检测到即报错并停用本模组；确需共存可在 config.json 设 allowCoexist=true（不推荐）。
            if (!_allowCoexist && IsSpeedHackModPresent())
            {
                _disabledByConflict = true;
                Log.Error("检测到内置 SpeedHackMod，二者会争夺原生时钟倍率导致加速失效。");
                Log.Error("请在模组管理器停用 SpeedHackMod（或本模组）；确需共存请在 config.json 设 allowCoexist=true。");
                try { UiService.Notify("智能倍速已停用：请先关闭 SpeedHackMod", UiNotificationLevel.Error, 6f, Context); }
                catch { }
                return; // 不挂钩事件、不初始化 HUD、不进入 ready
            }

            if (_showHud)
            {
                try { _hud = new SpeedHud("SmartSpeedHud", 900); }
                catch (Exception ex) { Log.Warn("HUD 初始化失败: " + ex.Message); }
            }

            // IsAvailable 只是"读回执"状态，启动初期常显示过期；SetSpeed 直接发 UDP 指令不需要等回执。
            // 这里不作为失败判定，只在日志里提示，真正的成功/失败以 ApplySpeed 结果为准。
            if (!SpeedHack.IsAvailable)
                Log.Info("倍率后端回执尚未就绪（不影响下发，将自动重试）: " + SpeedHack.UnavailableReason);

            HookEvents();
            _ready = true;
            ApplySpeed(true);

            Log.Info("智能倍速 v1.0 已启动: 目标 " + F(_targetSpeed) + "x, 范围 1~10x");
            Log.Info("仅在本人操作倒计时运行时恢复 1x");
            Log.Info("热键: [=]加速 [-]减速（加速开关请在 config.json 里设置 smartEnabled）");
            if (_notifyEnabled)
                UiService.Notify("智能倍速 v1.0: " + F(_targetSpeed) + "x（仅本人操作倒计时恢复 1x）");
        }

        public override void OnUpdate()
        {
            if (!_ready || _disabledByConflict) return;
            try
            {
                if (_config.ReloadIfChanged())
                    LoadConfig();

                HandleKeys();

                float now = UnityTime.RealtimeSinceStartup;

                if (now >= _nextPollAt)
                {
                    _nextPollAt = now + PollInterval;
                    // 局内判定（大厅/房间/结算等不算局内）
                    bool wasInGame = _inGame;
                    // 结算点赞面板单独排除：多人(BattleSettlementPanel) 与 吉星小镇(SinglePlayerSettlementPanel) 都要算。
                    // 用类型名判断，避免硬引用两个不同程序集类型；与 IsInGame 无关，始终优先排除。
                    var panel = SimpleSingletonProvider<UIManager>.inst?.currentPanel;
                    string panelName = panel != null ? panel.GetType().Name : null;
                    _settlementPanelActive = panelName == "BattleSettlementPanel" ||
                                             panelName == "SinglePlayerSettlementPanel";
                    _inGame = !_settlementPanelActive && IsInGame();
                    if (wasInGame && !_inGame)
                        ResetCountdownState();
                    PollCountdown();
                    if (_inGame != wasInGame)
                        Log.Info("局内状态变化: " + (wasInGame ? "退出" : "进入") + "局内 → 目标 " + F(WantedSpeed()) + "x");
                    ApplySpeed(false, verify: true);
                }

                RenderHud();

                if (_saveAt > 0f && now >= _saveAt)
                {
                    _saveAt = 0f;
                    SaveConfig();
                }
            }
            catch (Exception ex)
            {
                Log.ReportCrash("OnUpdate", ex);
            }
        }

        public override void OnLateUpdate()
        {
            if (!_ready || _disabledByConflict || !_turnClockEnabled || _turnClock == null) return;
            try
            {
                // 让渡检测：外部 TurnClockMod 已接管原生时钟补偿时，我们不再重复补偿（否则叠加 push 会让倒计时变慢）。
                if (!_turnClockChecked)
                {
                    _turnClockChecked = true;
                    _turnClockActive = !IsExternalTurnClockActive();
                    Log.Info(_turnClockActive
                        ? "内置回合时钟已启用（未检测到外部 TurnClockMod）"
                        : "检测到外部 TurnClockMod，内置回合时钟已让渡，避免重复补偿");
                }
                if (!_turnClockActive) return;

                // 倍率读取节流：0.2s 一次；TryGetSpeed 为 false = 未知，本帧只观察不补偿。
                double realNow = DateTime.UtcNow.Ticks / 10000000.0;
                if (realNow - _lastSpeedConfirmAt >= 0.2)
                {
                    _lastSpeedConfirmAt = realNow;
                    double confirmed;
                    if (SpeedHack.TryGetSpeed(out confirmed) && confirmed >= 1.0 && confirmed <= 100.0)
                        _lastConfirmedSpeed = confirmed;
                }
                _turnClock.Tick(_lastConfirmedSpeed);
            }
            catch (Exception ex)
            {
                Log.Warn("回合时钟补偿异常（已降级）: " + ex.Message);
            }
        }

        /// <summary>外部 TurnClockMod 是否已启用并接管原生时钟补偿。</summary>
        private static bool IsExternalTurnClockActive()
        {
            try
            {
                ModContext ctx = ModRegistry.Get("TurnClockMod");
                if (ctx == null || ctx.Mod == null) return false;
                // enabled=false 或 dryRun=true 时视为未接管
                if (!ctx.Config.GetBool("enabled", true)) return false;
                if (ctx.Config.GetBool("dryRun", false)) return false;
                return true;
            }
            catch { return false; }
        }

        public override void OnUnload()
        {
            UnhookEvents();
            if (_turnClock != null) { _turnClock.Clear(); _turnClock = null; }
            // 因冲突停用时绝不触碰倍率（避免干扰 SpeedHackMod）。
            if (!_disabledByConflict)
            {
                try { SpeedHack.SetSpeed(1.0); }
                catch { }
            }
            if (_hud != null) { try { _hud.Clear(); } catch { } _hud = null; }
            Log.Info("智能倍速已卸载" + (_disabledByConflict ? "（此前因冲突停用）" : "，倍率已恢复 1x"));
        }

        public override void OnConfigChanged()
        {
            if (_disabledByConflict) return;
            LoadConfig();
        }

        // ---------- 配置 ----------

        private void LoadConfig()
        {
            _targetSpeed = Clamp(_config.GetDouble("speed", DefaultSpeed));
            _timerDetectEnabled = _config.GetBool("timerDetect", true);
            _notifyEnabled = _config.GetBool("notify", true);
            _smartEnabled = _config.GetBool("smartEnabled", true);
            _speedUpKey = (KeyCode)_config.GetInt("speedUpKey", (int)KeyCode.Equals);
            _speedDownKey = (KeyCode)_config.GetInt("speedDownKey", (int)KeyCode.Minus);

            _accelerateInGameOnly = _config.GetBool("accelerateInGameOnly", true);
            _allowCoexist = _config.GetBool("allowCoexist", false);
            _turnClockEnabled = _config.GetBool("turnClockEnabled", true);
            bool newShowHud = _config.GetBool("showHud", true);
            _hudX = _config.GetFloat("hudX", 0f);
            _hudY = _config.GetFloat("hudY", 0f);
            _hudFontSize = _config.GetInt("hudFontSize", 30);

            if (_turnClock == null) _turnClock = new TurnClockCompensator();
            _turnClock.Enabled = _turnClockEnabled;
            _turnClock.HeroSelect = _config.GetBool("turnClockHeroSelect", true);
            _turnClock.Settlement = _config.GetBool("turnClockSettlement", true);
            _turnClock.RoomWait = _config.GetBool("turnClockRoomWait", true);
            _turnClock.StoryAuto = _config.GetBool("turnClockStoryAuto", true);
            _turnClockChecked = false; // 配置变化后重新评估让渡

            if (newShowHud && _hud == null && _ready)
            {
                try { _hud = new SpeedHud("SmartSpeedHud", 900); } catch { }
            }
            else if (!newShowHud && _hud != null)
            {
                try { _hud.Clear(); } catch { }
                _hud = null;
            }
            _showHud = newShowHud;
        }

        private void SaveConfig()
        {
            _config.Set("speed", _targetSpeed);
            _config.Set("timerDetect", _timerDetectEnabled);
            _config.Set("notify", _notifyEnabled);
            _config.Set("smartEnabled", _smartEnabled);
            _config.Set("accelerateInGameOnly", _accelerateInGameOnly);
            _config.Set("allowCoexist", _allowCoexist);
            _config.Set("turnClockEnabled", _turnClockEnabled);
            _config.Set("showHud", _showHud);
            _config.Set("hudX", _hudX);
            _config.Set("hudY", _hudY);
            _config.Set("hudFontSize", _hudFontSize);
            _config.Save();
        }

        private void ScheduleSave() { _saveAt = UnityTime.RealtimeSinceStartup + SaveDelaySec; }

        // ---------- 倍率控制 ----------

        private double WantedSpeed()
        {
            if (!_smartEnabled || _settlementPanelActive) return 1.0;
            // 仅局内加速：大厅/房间/结算等界面恒 1x
            if (_accelerateInGameOnly && !_inGame) return 1.0;
            return _ownCountdownActive ? 1.0 : _targetSpeed;
        }

        private void ApplySpeed(bool force, bool verify = false)
        {
            double wanted = WantedSpeed();
            bool changed = Math.Abs(wanted - _appliedSpeed) >= 0.01;
            DateTime now = DateTime.UtcNow;
            double sinceRequest = (now - _lastSpeedRequestAt).TotalSeconds;
            if (!force && !changed)
            {
                if (!verify) return;
                if (!_speedSetFailed && !_awaitingSpeedAck && !_ownCountdownActive && !_settlementPanelActive) return;
                if (SpeedHack.TryGetSpeed(out double confirmed))
                {
                    if (Math.Abs(confirmed - wanted) < 0.01)
                    {
                        _awaitingSpeedAck = false;
                        _speedSetFailed = false;
                        return;
                    }
                    // 已确认实际倍率偏离，不必等完整的无回执超时。
                    if (sinceRequest < SpeedDriftRetryDelay) return;
                }
                else if ((!_awaitingSpeedAck && !_speedSetFailed) || sinceRequest < SpeedAckTimeout)
                    return; // 已确认的倍率不因偶尔读不到状态而重发
            }
            else if (!force && _speedSetFailed && sinceRequest < SpeedAckTimeout && wanted == _lastRequestedSpeed)
                return;

            _lastRequestedSpeed = wanted;
            // 给 SDK 留出接收回执和内部重试的时间，不持续覆盖待确认请求。
            _lastSpeedRequestAt = now;

            if (SpeedHack.SetSpeed(wanted))
            {
                _speedSetFailed = false;
                _awaitingSpeedAck = true;
                _appliedSpeed = wanted;
            }
            else
            {
                _speedSetFailed = true;
            }
        }

        /// <summary>检测内置 SpeedHackMod 是否已注册（按 ModId 大小写不敏感匹配）。</summary>
        private static bool IsSpeedHackModPresent()
        {
            try
            {
                foreach (var ctx in ModRegistry.All)
                {
                    string id = ctx != null ? ctx.ModId : null;
                    if (!string.IsNullOrEmpty(id) &&
                        (id.Equals("SpeedHackMod", StringComparison.OrdinalIgnoreCase) ||
                         id.Equals("SpeedHack", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            catch { }
            return false;
        }
        // ---------- 热键 ----------

        private void HandleKeys()
        {
            float now = UnityTime.RealtimeSinceStartup;

            bool up = IsKeyPressedRepeat(_speedUpKey, now);
            bool down = IsKeyPressedRepeat(_speedDownKey, now);
            if (up == down) return;

            double target = Clamp(_targetSpeed + (up ? SpeedStep : -SpeedStep));
            if (target == _targetSpeed) return;
            _targetSpeed = target;
            ScheduleSave();
            ApplySpeed(false);
            // 不弹通知：HUD 已显示倍率，避免调速时刷屏
        }

        private bool IsKeyPressedRepeat(KeyCode key, float now)
        {
            if (!InputService.IsKeyHeld(key)) return false;
            if (InputService.IsKeyPressed(key))
            {
                _nextKeyRepeatAt = now + 0.4f;
                return true;
            }
            if (now >= _nextKeyRepeatAt)
            {
                _nextKeyRepeatAt = now + 0.12f;
                return true;
            }
            return false;
        }

        // ---------- 本人操作倒计时 ----------

        private void ResetCountdownState()
        {
            _actionRoom = null;
            _ownActionSns.Clear();
            _ownCountdownActive = false;
        }

        private void TrackRoom(RoomInfo room)
        {
            if (object.ReferenceEquals(_actionRoom, room)) return;
            _actionRoom = room;
            _ownActionSns.Clear();
        }

        private void PollCountdown()
        {
            var room = SimpleSingletonProvider<GameLogicManager>.inst?.room?.curRoomInfo;
            TrackRoom(room);

            bool active = false;
            if (_inGame && _timerDetectEnabled && room != null)
            {
                for (int i = _ownActionSns.Count - 1; i >= 0; i--)
                {
                    long sn = _ownActionSns[i];
                    // 已提交的操作立即解除保护，即使界面或计时器对象还没清掉。
                    if (room._finishSn.Contains(sn))
                        _ownActionSns.RemoveAt(i);
                    else if (!active && TimerDetector.HasActiveOperation(sn))
                        active = true;
                }
            }

            if (active == _ownCountdownActive) return;
            _ownCountdownActive = active;
            if (_smartEnabled)
                Log.Info(active ? "本人操作倒计时开始 → 恢复 1x" : "本人操作倒计时结束 → 目标 " + F(WantedSpeed()) + "x");
        }

        /// <summary>
        /// 判断当前是否在游戏局内。
        /// 场景判定（最可靠）：SceneType.Battle(3) 或 SceneType.SinglePlayer(6，吉星小镇)。
        /// 场景信息不可用时回退到战斗房间判定（借鉴 TurnFocusMod.IsLiveBattle）。
        /// 大厅(Home=2)/登录/结算等非局内返回 false。
        /// </summary>
        private static bool IsInGame()
        {
            try
            {
                // 主判定：当前场景类型。Battle=多人对局，SinglePlayer=吉星小镇单人模式
                SceneManager scenes = SimpleSingletonProvider<SceneManager>.inst;
                if (scenes != null && scenes.currentType != null)
                {
                    SceneType type = scenes.currentType.Value;
                    if (type == SceneType.Battle || type == SceneType.SinglePlayer)
                        return true;
                    // 明确处于大厅/登录/选曲等非局内场景 → 直接 false，不回退
                    if (type == SceneType.Home || type == SceneType.Login ||
                        type == SceneType.SelectMusic || type == SceneType.Music || type == SceneType.None)
                        return false;
                }

                // 回退判定：有战斗实例且有玩家数据，且房间状态为 RUNNING
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.account == null || gm.battle == null)
                    return false;
                if (gm.battle.PlayerDatas == null || gm.battle.PlayerDatas.Count == 0)
                    return false;
                RoomLogic room = gm.room;
                if (room != null && room.roomController != null)
                    return room.roomController.IsBattle();
                return true;
            }
            catch { return false; }
        }

        private void HookEvents()
        {
            if (_eventsHooked) return;
            _eventsHooked = true;
            GameEvents.RawAction += OnRawAction;
            GameEvents.MatchSettled += OnMatchSettled;
            try { GameEvents.StartAutoHook(); }
            catch (Exception ex) { Log.Warn("启动事件钩子失败: " + ex.Message); }
        }

        private void UnhookEvents()
        {
            if (!_eventsHooked) return;
            _eventsHooked = false;
            GameEvents.RawAction -= OnRawAction;
            GameEvents.MatchSettled -= OnMatchSettled;
            ResetCountdownState();
        }

        private void OnRawAction(RawActionEvent action)
        {
            if (action == null || action.Sn <= 0 || !Players.IsSelf(action.PlayerId)) return;
            var room = SimpleSingletonProvider<GameLogicManager>.inst?.room?.curRoomInfo;
            if (room == null) return;
            TrackRoom(room);
            if (room._finishSn.Contains(action.Sn) || _ownActionSns.Contains(action.Sn)) return;

            if (_ownActionSns.Count == 64) _ownActionSns.RemoveAt(0);
            _ownActionSns.Add(action.Sn);
        }

        private void OnMatchSettled(IReadOnlyList<PlayerFinalStats> stats)
        {
            ResetCountdownState();
        }

        // ---------- 游戏内 HUD ----------

        private void RenderHud()
        {
            if (_hud == null) return;
            try
            {
                // 非局内（大厅/房间/结算）不显示 HUD
                if (_settlementPanelActive || (_accelerateInGameOnly && !_inGame))
                {
                    _hud.Hide();
                    return;
                }
                // 极简：只显示当前倍率。配色区分状态：灰=关闭，青=抉择恢复，金=加速中
                string text;
                int accent;
                if (!_smartEnabled)
                {
                    text = "1x"; accent = 0;
                }
                else if (_ownCountdownActive)
                {
                    text = "1x"; accent = 1;
                }
                else
                {
                    text = F(_appliedSpeed) + "x"; accent = 2;
                }
                _hud.Render(text, accent, _hudX, _hudY, _hudFontSize);
            }
            catch (Exception ex)
            {
                Log.ReportCrash("RenderHud", ex);
                if (_hud != null) { try { _hud.Hide(); } catch { } }
            }
        }

        // ---------- 工具 ----------

        private static double Clamp(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return DefaultSpeed;
            if (v < MinSpeed) return MinSpeed;
            if (v > MaxSpeed) return MaxSpeed;
            return Math.Round(v, 2);
        }

        private static string F(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); }
    }
}
