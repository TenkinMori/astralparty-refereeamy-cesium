# 裁判艾米解说（RefereeAmy）

让《吉星派对》里的裁判艾米在**所有地图**都能解说，而不是只在三张运动场。

- 模组 id：`RefereeAmy`
- 需要 CesiumLoader 3.1.1 及以上
- 纯本地表现层改动，不发任何网络包
- 单人局、多人局、普通 PVE 地图都能用

## 为什么原来只有三张图有解说

官方解说由 `PerformTriggerLogic` 驱动，它要同时满足三个条件才会说话：

1. 这一局的难度配置里有 `PerformTriggerSetId`。实测全服只有三张图非 0：
   - `83001` 海选赛运动场、`83002` 淘汰赛运动场 → 解说集 S1001
   - `83003` 决赛大赛场 → 解说集 S1002
   其余所有图的 `PerformTriggerSetId` 都是 0，开局就 `Debug.LogError` 后直接返回。
2. 对局必须是「词条 PVE」（`MapType == 12`）。`BattleLogic.BattleStart` 里 `InitPerformTrigger()` 被 `if (roomInfo.IsMutatorPve())` 包着，别的模式连信号监听都不会挂。
3. 战斗里必须真的有一个 `characterConfig.Id == 1061` 的参战单位。1061 就是怪物表里的「裁判艾米」，找不到就只打一行 `PlayTriggerPerformAction 失败 未找到裁判玩家` 然后什么都不做。

三个条件任一不满足，这张图就一句解说都没有。

## 这个模组做了什么

不改配置表、不塞假单位、不碰官方的 `PerformTriggerLogic`（SDK 没有 Harmony，也改不了它内部行为）。改走的路线是：

1. **主动轮询**每 0.2 秒扫一遍战场里所有单位的血量与星级，掉了血就当成一次受击事件、涨了星就当一次升星事件。同时仍然订阅官方那几个信号（`characterFightHitSignal`、`heroMovePointsSignal`、`heroStarUpSignal`、`monsterShowSignal`、`battle.signal.playerHpChange`）当补充，同一事件 1.5 秒内按「同一目标 + 同样伤害」去重，所以不会播两遍。
2. 把官方的判定条件（`CheckTakeDamageTrigger` / `CheckHeroMovePointsTrigger` / `CheckHeroStarUpTrigger` / `CheckMonsterShowTrigger`）逐条复刻成纯逻辑，见 `RefereeRules.cs`。
3. 命中后从 `PerformTriggerActionParams[1..]` 里随机取一条台词，走 `GetLocal(UIStringType.Perform)` 取官方原文。
4. 显示气泡，三级优先：
   - 官方消息窗正开着（多人局/特定模式）：直接 `Dispatch` 一条 `MessageType.REFEREE` 的 `BattleMessage` 到官方信号，跟官方解说走完全同一条路；
   - 窗口没开（单人局）：把官方的 `Expression_Com_ChatItem` 组件单独取出来，调它自己的 `RefreshInfo` 后挂到 `GRoot`；
   - 官方组件还不可用：退回自绘气泡。

   三条路都带艾米头像——头像走官方同一条路：造一个 `HeroId = 1061` 的 `RoomPlayer`，立绘由游戏自己填好，`ProfilePhoto` 就是 `UT_Hero_ProfilePhoto_1061`。

台词用的还是官方那一套 STRPerform 文本，没有自己编词。

### 为什么用轮询而不是全靠信号

官方那几个信号看着齐全，实际上单人局里大半不派发：

- `heroStarUpSignal` 在 `BattleProperty.OnLevelChanged` 里派发，但外面套着 `!curRoomInfo.IsPVE()`——PVE 房间根本不发。
- `heroMovePointsSignal` 只在 `BattleInfoPanel.ThrowDice` 里、且 `controlled == false` 时才派发。单人局玩家自己掷骰属于 `controlled == true`，收不到。
- `refereeJoinBattleSignal` 全仓没有任何派发点。

所以只靠信号会出现「某些地图一句话都不说」。轮询读的是 `BattleProperty.HP.Value` / `level.Value`，都是 `ReactiveProperty` 的纯字段读，5 次/秒的开销可以忽略。

### 两条地图策略

- 地图本身配了解说集（三张运动场）：用官方的解说集，行为跟官方一致。
- 其它地图：回落到 `StaticConfigure.Perform.Triggers` 全表，也就是把 S1001 + S1002 两组台词合起来用。这样每张图都能听到全部 34 组台词。

### 台词全都用得上

官方 34 组触发里有 17 组是「镜像」——S1002 的 2xx 与 S1001 的 1xx 参数、优先级完全一致，官方只按 Id 升序取第一条，所以 2xx 的 41 句永远轮不到。模组改成**同一优先级档位内随机**，并在首领登场时播一句「裁判加入战斗」的台词当开场白（官方那条信号全仓没有派发点，那 6 句在游戏里本来就一次都不会出现）。`bossAsAmy` 关掉时没有「首领登场」这个时机可用，退回每局开头播一次。

按全表模拟枚举状态空间的结果：34 组触发全部可成为播报者，96 句台词里 **94 句可播**。剩下 2 句（`20702`、`20802`）在官方数据里就没有任何触发引用，是纯粹的遗留文本。

### 升星也能说话

官方 34 组触发里只有 T108/T208 两条是升星触发，参数都写死成「星级正好 3」。也就是说游戏升到 1 星、2 星时，官方数据里根本没有对应台词，这是数据层面的空缺，不是 bug。

`starUpAnyStar`（默认开）把「星级必须正好 3」这一条放宽成「任何星级都算命中」，于是每次升星都会从这两条里挑一句播。关掉则恢复官方的严格行为。

### 把首领当成艾米

官方有一批台词是专门写「艾米挨打 / 艾米出手 / 艾米倒下」的（T122–T127、T222–T227），判定条件里写死了受击方或攻击方 characterId == 1061。普通地图上根本没有艾米这个单位，这 24 句就永远轮不到。

打开 `bossAsAmy`（默认开）后，模组在判定时把**首领单位**（Monster 表 `MonsterType == Boss`）当作 `1061` 处理，于是打 BOSS、BOSS 出手、BOSS 被击倒时都会播艾米那几句吐槽。英雄单位不受影响，伤害上下限、千分比阈值等数值判定仍然按真实单位算。

### 不重复播

如果这一局官方自己真的会播（词条 PVE + 配了解说集 + 场上确实有 1061 且已初始化），模组自动让位，不会一句话播两遍。

### 为什么不直接 Show 官方的消息窗口

`ExpressionListWindow` 的 `OnShown` 会把自己压进 `propUpWindows` 栈并抢键盘焦点，单人局里还得替它收尾。而且它依赖异步加载 UI 包，`contentPane` 没好之前 `AddMessage` 会被静默丢掉。自己画气泡没有这些副作用，也不会挡住鼠标。

## 配置

配置文件在 `<加载器目录>/configs/RefereeAmy.json`（首次启动自动生成，带多语言注释），改完即时生效，支持热重载：

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 总开关 |
| `intervalMs` | `4000` | 两条解说之间的最小间隔，500–60000 |
| `durationMs` | `4200` | 气泡停留时间，800–20000 |
| `openerEnabled` | `true` | 首领登场时播一句「裁判加入战斗」的台词作开场白（`bossAsAmy` 关闭时退回每局开头播一次）。关掉后 T121/T221 那 6 句就没有出场机会 |
| `bossAsAmy` | `true` | 把首领(BOSS)单位当成艾米来判定，让 T122–T127 / T222–T227 那批台词在普通地图也能播 |
| `starUpAnyStar` | `true` | 升星不限星级。官方只给「升到 3 星」写了台词，打开后 1 星、2 星升星也会播 |

## 安装

把 `dist/RefereeAmy` 整个目录放到：

```
<游戏沙盒>/CesiumLoader/mods/RefereeAmy/
```

目录里应当有 `RefereeAmy.dll`、`RefereeAmy.json`、`icon.png` 三个文件。

## 构建

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

产物在 `dist/RefereeAmy` 与 `dist/RefereeAmy-1.0.0.zip`。

## 已知边界

- 官方「裁判加入战斗」那条触发（`RefereeJoinBattle`）全仓库没有任何派发点，本模组把它改绑到**首领登场**这一时机上，不跟随真实的裁判入场时机。
- 官方的 `PlayPlayerShow` 演出（`106121`–`106124`）没有跟播，只播台词气泡。演出资源依赖场上真实的裁判单位，在没有 1061 的局里调用不安全。
- 解说纯客户端表现，不影响结算，也不与其他玩家同步。
- 只在 `Battle` / `SinglePlayer` 场景里工作。战斗结束后 `PlayerDatas` 可能还没清空，不加这道判断气泡会留在主页上。
- 掷骰点数那一组（T106/T107/T206/T207）在单人局基本听不到：官方只在多人战斗信息面板派发移动点数信号，轮询也拿不到「这一步掷了几点」。
- 升星是一次性事件，若正好撞上两条解说的最小间隔（`intervalMs`），模组会把这次升星挂起，最多等 5 秒补播；超过 5 秒才放弃。
- 官方 34 组触发里只有 T108/T208 是升星触发，参数都写死「星级正好 3」。想让 1 星、2 星升星也有声音，靠的是 `starUpAnyStar`（默认开）放宽匹配，不是官方数据本身有的。
