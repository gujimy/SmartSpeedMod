# 智能倍速（SmartSpeedMod）

> 吉星派对（Astral Party）的**智能倍速** Mod：局内按设定倍率加速，仅在本人的操作倒计时运行时恢复 `1x`；内置回合时钟补偿，让原生加速时倒计时仍按真实时间流逝。当前版本 `1.0.1`。

基于 [CesiumLoader](https://github.com/higashitaniyume/CesiumLoader) 开发，依赖 `CesiumLoader.SDK.dll` 与游戏程序集。**加速由加载器内置的 `SpeedHack.SetSpeed()` 提供，不依赖内置 SpeedHackMod。**

## ⚠️ 与内置 SpeedHackMod 互斥（重要）

本模组控制的是**原生时钟倍率**。内置 SpeedHackMod（3.0.0+）在 unity 模式下会主动把 >1x 的原生倍率压回 `1x`，二者同时启用会互相拉锯、加速失效。

- 默认 `allowCoexist=false`：**启动时检测到 SpeedHackMod 即报错并自动停用本模组**（不干扰任何倍率）。
- 请二选一：停用 SpeedHackMod（推荐，用本模组的智能倍速 + 内置回合时钟），或停用本模组。
- 极端场景可设 `allowCoexist=true`，但加速可能被压回 1x，**不推荐**。

## 功能

- **仅局内加速**：战斗房间与吉星小镇（单人模式）内加速；大厅 / 房间 / 结算等界面恒 `1x`，且不显示 HUD。
- **只在本人的操作倒计时运行时**恢复 `1x`；他人倒计时、无倒计时的界面和自动流程不降速。
- 操作提交或倒计时结束后恢复目标倍率，不额外等待。
- **内置回合时钟补偿**：原生变速会同步加快游戏内部计时；补偿让各类倒计时仍按真实时间流逝（详见下文）。
- 右下角极简 HUD 显示当前倍率，热键 `[=]` / `[-]` 调整倍率。

## 内置回合时钟补偿

`turnClockEnabled`（默认开启）在每帧 `LateUpdate` 把各类倒计时的"起点"按倍率往后推，让它们仍按真实时间流逝，而**不修改全局时间**（动画 / 战斗 / 别人回合仍满倍速）：

- 我方操作窗口、选人自动确认、结算自动翻页、房间等待 / 防挂机、剧情自动播放。
- 不补偿别人回合的倒计时显示：该 Timer 同时驱动底部进度条，补偿会让进度条卡在 0（故已移除该选项）。
- **自动让渡**：若检测到外部 TurnClockMod 已启用，内置补偿自动停用，避免重复补偿导致倒计时变慢；未启用则由本模组接管。
- 倍率读取走 `SpeedHack.TryGetSpeed`，回执未知时本帧只观察不写。

## 安装

把 `bin/SmartSpeedMod/` 整个文件夹复制到 `AstralParty_ModLoader/mods/` 下。版本需与 `SmartSpeedMod.json` 的 `version` 一致。

## 配置（config.json）

| 键 | 默认 | 说明 |
|---|---|---|
| `speed` | 2.0 | 目标加速倍率，1~10，支持小数 |
| `accelerateInGameOnly` | true | 仅局内加速 |
| `timerDetect` | true | 本人操作倒计时恢复 1x |
| `allowCoexist` | false | 是否与 SpeedHackMod 共存（默认检测到即停用） |
| `turnClockEnabled` | true | 内置回合时钟补偿总开关 |
| `turnClockHeroSelect` / `Settlement` / `RoomWait` / `StoryAuto` | true | 其余各类倒计时补偿开关 |
| `notify` / `smartEnabled` | true | 通知 / 总开关 |
| `showHud` / `hudX` / `hudY` / `hudFontSize` | true / 0 / 0 / 30 | HUD |
| `speedUpKey` / `speedDownKey` | 61 / 45 | 热键（Equals / Minus） |

## 实现要点

- **倍率**：`CesiumLoader.SDK.Speed.SpeedHack.SetSpeed()`（原生时钟，1~100），`TryGetSpeed` 读回执；`SetSpeed` 返回 true 仅代表请求已发。
- **局内判定**：`SceneManager.currentType.Value` —— `Battle`(3) / `SinglePlayer`(6)。
- **结算排除**：`BattleSettlementPanel` 与 `SinglePlayerSettlementPanel` 均恒 1x、隐藏 HUD。
- **倒计时保护**：`GameEvents.RawAction` 登记本人操作序号，与 `OperationTimer.timerDict` 活动条目匹配才降 1x。
- **回合补偿**：反射修改 Timer 实例 `_startTime`（`push = delta - delta/倍率`），同帧引用去重、失败安全降级；吉星小镇单人模式无 RawAction 匹配时全程目标倍率，结算仍 1x。

## 已知限制

- 单人模式（吉星小镇）不提供"操作倒计时恢复 1x"保护（无对应 RawAction），靠内置回合时钟补偿让倒计时按真实时间走。
- 回合补偿依赖游戏内部 Timer 成员名，游戏大版本更新后可能需要重新适配；失败会安全降级。
- 原生变速影响网络超时，联机建议倍率不超过 3x。

## 许可

MIT。依赖 CesiumLoader，其版权归各自作者所有；不包含任何游戏资源或程序集。
