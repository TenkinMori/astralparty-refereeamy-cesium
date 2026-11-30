using System;
using System.Collections.Generic;
using FairyGUI;
using GameLogic;
using party.protocol;
using Tools;
using UI;
using UnityEngine;

namespace RefereeAmy
{
    /// <summary>
    /// 在所有地图上重放「裁判艾米」的场边解说。
    ///
    /// 官方只在词条 PVE（MapType 12）里调用 PerformTriggerLogic.InitPerformTrigger，
    /// 而解说台词集又只挂在 83001/83002/83003 三张运动场，所以别的图一句都不会播。
    /// 这里改成：自己订阅官方那几个触发信号，照搬官方的判定条件，命中后自己画气泡。
    /// 不依赖官方的解说窗口，也不需要战斗里真的存在 1061 这个单位。
    /// </summary>
    internal sealed class RefereeAmyCommentator
    {
        private const int RefereeCharacterId = 1061;

        private readonly Action<string> _log;

        // 信号订阅：必须用同一份委托实例退订。
        private Action<long, long, int, bool> _fightHitHandler;
        private Action<long, int> _movePointsHandler;
        private Action<long, int> _starUpHandler;
        private Action<int> _monsterShowHandler;
        private Action<HeroHpChangeS2C, bool> _hpChangeHandler;

        private BattleLogic _boundBattle;
        private bool _bound;

        private List<PerformTriggerConfigure> _triggers;
        private string _triggerSource;
        private int _boundMapId = -1;
        private int _boundDifficulty = -1;

        // 地图层面的判定结果(官方会不会自己播), 随 EnsureTriggers 一起算, 免得每帧查表。
        private int _officialSetId;
        private bool _isMutatorPve;

        private GComponent _bubbleRoot;
        private UIExpression_Com_ChatItem _chatItem;
        private bool _officialUnavailable;
        private bool _packageRequested;
        private BattlePlayerData _amySender;

        private float _bubbleHideAt = -1f;
        private float _nextPlayAt;

        // 上一次播过的触发 id：同优先级里有多条命中时避开它，免得同一句连着刷两遍。
        private int _lastPlayedId;

        // 「裁判加入战斗」那批台词。官方那个信号全仓没有派发点，所以插件自己找时机播：
        // bossAsAmy 打开时绑定到 BOSS 单位登场，关闭时退回每局开头播一次。
        private List<PerformTriggerConfigure> _openers;
        private float _battleBoundAt;
        private bool _openerDone;
        private bool _bossSeen;

        // 订阅失败后的重试时刻。performTriggerLogic 在 GameLogicManager 初始化时才创建，
        // 比首次进战斗早不了多少，抢在它前面绑过一次就得能补上。
        private float _nextBindTryAt;

        // 订阅时用到的 PerformTriggerSignal 实例。GameLogicManager 重建 performTriggerLogic 后
        // 会换一个新的 signal 对象，旧监听会全部失效且不再收到任何回调，必须靠它识别并重订。
        private PerformTriggerSignal _boundSignal;

        // 诊断日志只打一次，避免刷屏。
        private bool _diagHpChange;
        private bool _diagFightHit;
        private bool _diagHitMiss;
        private bool _diagBlocked;
        private bool _diagMove;
        private bool _diagStar;
        private bool _diagMonster;
        private bool _diagPlayed;
        private bool _diagPollStar;
        private bool _diagLevelChange;
        private bool _diagVoice;
        private bool _diagVoiceMissing;
        private bool _diagAudioProbe;

        // 命中候选的复用缓冲：信号回调是主线程同步的，不会重入。
        private readonly List<PerformTriggerConfigure> _matched = new List<PerformTriggerConfigure>();

        // 单人局里 heroMovePointsSignal / monsterShowSignal 经常根本不派发
        // （前者只在多人战斗信息面板里发），所以血量与星级改为自己轮询兜底。
        private readonly Dictionary<long, int> _knownHp = new Dictionary<long, int>();
        private readonly Dictionary<long, int> _knownLevel = new Dictionary<long, int>();
        private readonly HashSet<long> _knownPlayers = new HashSet<long>();

        // 信号与轮询可能同时报同一次伤害，用短时间窗去重。
        private long _lastHitDefender;
        private int _lastHitDamage;
        private float _lastHitAt;
        private long _lastStarId;
        private int _lastStarLevel;
        private float _lastStarAt;

        // 升星是一次性事件：命中却被节流挡下的话，这一局就再也听不到了。
        // 所以记下来，等节流窗口过去再补播一次。
        private long _pendingStarPlayer;
        private int _pendingStarLevel;
        private float _pendingStarAt;
        private const float PendingStarWindowSeconds = 5f;


        // 轮询节流：每帧遍历 PlayerDatas 没必要，5 次/秒足够（伤害结算不会比这更快地漏掉）。
        private float _nextPollAt;
        private const float PollIntervalSeconds = 0.2f;

        // 待播的语音。官方把「音频配置 id」放在 PerformTrigger.Audio 里，value 是延迟毫秒，
        // 到点才 Stage.inst.PlayOneShotSound(id)。这里自己记账，不用 Timer.Register：
        // 一是不依赖 Timer 的全局状态，二是气泡消失时能一起取消。
        private struct PendingVoice
        {
            public int AudioId;
            public float DueAt;
        }

        private readonly List<PendingVoice> _pendingVoices = new List<PendingVoice>();

        // 记录已经报过「Audio 表里没有这个 id」的音频，免得每播一次刷一行错误日志。
        private readonly HashSet<int> _missingAudio = new HashSet<int>();

        public RefereeAmyCommentator(Action<string> log)
        {
            _log = log;
        }

        public bool Enabled { get; set; } = true;

        /// <summary>两次解说之间的最小间隔（毫秒）。</summary>
        public int IntervalMs { get; set; } = 4000;

        /// <summary>气泡停留时间（毫秒）。</summary>
        public int DurationMs { get; set; } = 4200;

        /// <summary>每局开头是否播一句「裁判加入战斗」的台词作开场白。</summary>
        public bool OpenersEnabled { get; set; } = true;

        /// <summary>
        /// 把首领(BOSS)单位当成裁判艾米(1061)来判定。
        /// 官方为「艾米挨打 / 艾米出手 / 艾米倒下」单独写了 T122-T127 一批台词，
        /// 但普通地图场上根本没有 1061，这些台词就永远轮不到。打开后首领单位在判定时的
        /// 身份 id 被当作 1061，打 BOSS、BOSS 出手、BOSS 倒下时就会播艾米那几句。
        /// </summary>
        public bool BossAsAmy { get; set; } = true;

        /// <summary>
        /// 升星不限星级。官方只给「星级正好 3」写了台词（T108/T208 的参数就是 3），
        /// 于是 1 星、2 星升星时整个游戏一句升星台词都没有。打开后只要星级不为 0 就算命中。
        /// </summary>
        public bool StarUpAnyStar { get; set; } = true;

        /// <summary>播报台词时同时播艾米的配音。</summary>
        public bool VoiceEnabled { get; set; } = true;

        public void Tick()
        {
            if (!Enabled)
            {
                Unbind();
                HideBubble();
                return;
            }

            try
            {
                BattleLogic battle = CurrentBattle();
                if (battle == null)
                {
                    Unbind();
                    HideBubble();
                    return;
                }

                if (!InBattleScene())
                {
                    Unbind();
                    HideBubble();
                    return;
                }

                PerformTriggerSignal signal = CurrentTriggerSignal();
                bool stale = !ReferenceEquals(battle, _boundBattle) || !ReferenceEquals(signal, _boundSignal);
                if (stale && Time.realtimeSinceStartup >= _nextBindTryAt)
                {
                    if (signal == null)
                    {
                        // performTriggerLogic 还没创建好，退避后重试，不要死等。
                        _boundSignal = null;
                        _nextBindTryAt = Time.realtimeSinceStartup + 0.5f;
                    }
                    else
                    {
                        Bind(battle);
                    }
                }
                else if (!stale)
                {
                    RoomInfo currentRoom = CurrentRoom();
                    int mapId = currentRoom == null ? -1 : currentRoom.MapId;
                    int difficulty = currentRoom == null ? -1 : currentRoom.Difficulty;
                    if (mapId != _boundMapId || difficulty != _boundDifficulty)
                    {
                        EnsureTriggers();
                    }
                }

                // 信号只覆盖一部分情况：heroMovePointsSignal 只在多人战斗信息面板里派发，
                // heroStarUpSignal 在 PVE 房间根本不发（BattleProperty.OnLevelChanged 里判了 !IsPVE），
                // 所以血量和星级再自己低频轮询一遍兜底。读的都是 ReactiveProperty 的字段，开销很小。
                PollState();

                // 官方自己在词条 PVE 且地图配了解说集时会播一份，此时不重复。
                if (_boundBattle != null && OfficialAlreadyHandles(_boundBattle))
                {
                    HideBubble();
                    return;
                }

                TickPendingStar();
                TryPlayOpener();
                TickBubble();
                TickVoices();
            }
            catch (Exception ex)
            {
                Unbind();
                HideBubble();
                _log("tick 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 升星被节流挡下的补播。星级只会往上走，错过这一次就再也没有同样的输入，
        /// 所以留一个短窗口等节流结束。
        /// </summary>
        private void TickPendingStar()
        {
            if (_pendingStarAt <= 0f)
            {
                return;
            }

            if (Time.realtimeSinceStartup - _pendingStarAt > PendingStarWindowSeconds)
            {
                _pendingStarAt = 0f;
                return;
            }

            if (Time.realtimeSinceStartup < _nextPlayAt)
            {
                return;
            }

            long playerId = _pendingStarPlayer;
            int starLevel = _pendingStarLevel;
            _pendingStarAt = 0f;
            StarUpCore(playerId, starLevel);
        }

        public void Dispose()
        {
            Unbind();
            HideBubble();
            _triggers = null;
            _triggerSource = null;
        }

        private static BattleLogic CurrentBattle()
        {
            try
            {
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance)
                {
                    return null;
                }

                GameLogicManager manager = SimpleSingletonProvider<GameLogicManager>.inst;
                if (manager == null)
                {
                    return null;
                }

                BattleLogic battle = manager.battle;
                if (battle == null || battle.PlayerDatas == null || battle.PlayerDatas.Count == 0)
                {
                    return null;
                }

                return battle;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>战斗里是否真的有裁判艾米（1061）且已初始化，官方判定靠的就是它。</summary>
        private static bool HasLiveReferee(BattleLogic battle)
        {
            try
            {
                if (battle == null || battle.PlayerDatas == null)
                {
                    return false;
                }

                foreach (BattlePlayerData playerData in battle.PlayerDatas)
                {
                    if (playerData == null || playerData.player == null || playerData.player.characterConfig == null)
                    {
                        continue;
                    }

                    // 我们自己往场上加的那个艾米不算「官方已经在播」，否则解说会被自己挡掉。
                    if (playerData.player.Id == RefereeAmyUnit.UnitPlayerId)
                    {
                        continue;
                    }

                    if (playerData.player.characterConfig.Id == RefereeCharacterId && playerData.CharacterInst != null)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // 读不到就当作没有，宁可自己播。
            }

            return false;
        }

        private static RoomInfo CurrentRoom()
        {
            try
            {
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance)
                {
                    return null;
                }

                GameLogicManager manager = SimpleSingletonProvider<GameLogicManager>.inst;
                if (manager == null || manager.room == null)
                {
                    return null;
                }

                return manager.room.curRoomInfo;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 是否还在战斗场景里。战斗结束后 battle.PlayerDatas 可能还没清空，
        /// 不加这道判断气泡会一直飘在主页上。
        /// </summary>
        private static bool InBattleScene()
        {
            try
            {
                if (!SimpleSingletonProvider<Core.Scene.SceneManager>.hasInstance)
                {
                    return true;
                }

                Core.Scene.SceneType type = SimpleSingletonProvider<Core.Scene.SceneManager>.inst.currentType.Value;
                return type == Core.Scene.SceneType.Battle || type == Core.Scene.SceneType.SinglePlayer;
            }
            catch
            {
                // 判断不了就不拦，宁可照旧播。
                return true;
            }
        }

        /// <summary>
        /// 官方是否已经在这张图上真的会播解说。除了「词条 PVE + 地图配了解说集」，
        /// 还要战斗中确实存在 1061 这个单位——否则官方自己也只会打一行 Debug.Log 就没了。
        /// </summary>
        private bool OfficialAlreadyHandles(BattleLogic battle)
        {
            // 官方要同时满足: 词条 PVE + 这局难度配了解说集 + 场上真有 1061 且已初始化。
            if (!_isMutatorPve || _officialSetId == 0)
            {
                return false;
            }

            return HasLiveReferee(battle);
        }

        /// <summary>
        /// 取当前这个 PerformTriggerSignal 实例。GameLogicManager 会重建 performTriggerLogic，
        /// 换出新的 signal 对象，此时旧监听全部失效，必须靠实例身份判断是否需要重订。
        /// </summary>
        private static PerformTriggerSignal CurrentTriggerSignal()
        {
            try
            {
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance)
                {
                    return null;
                }

                GameLogicManager manager = SimpleSingletonProvider<GameLogicManager>.inst;
                PerformTriggerLogic logic = manager == null ? null : manager.performTriggerLogic;
                return logic == null ? null : logic.signal;
            }
            catch
            {
                return null;
            }
        }

        private void Bind(BattleLogic battle)
        {
            Unbind();

            _boundBattle = battle;
            _bound = false;
            _battleBoundAt = Time.realtimeSinceStartup;
            _nextBindTryAt = 0f;

            bool subscribed = false;

            try
            {
                if (SimpleSingletonProvider<GameLogicManager>.hasInstance)
                {
                    GameLogicManager manager = SimpleSingletonProvider<GameLogicManager>.inst;
                    PerformTriggerLogic logic = manager == null ? null : manager.performTriggerLogic;
                    if (logic != null && logic.signal != null)
                    {
                        PerformTriggerSignal signal = logic.signal;

                        _fightHitHandler = OnFightHit;
                        _movePointsHandler = OnMovePoints;
                        _starUpHandler = OnStarUp;
                        _monsterShowHandler = OnMonsterShow;

                        signal.characterFightHitSignal.AddListener(_fightHitHandler);
                        signal.heroMovePointsSignal.AddListener(_movePointsHandler);
                        signal.heroStarUpSignal.AddListener(_starUpHandler);
                        signal.monsterShowSignal.AddListener(_monsterShowHandler);
                        _boundSignal = signal;
                        subscribed = true;
                    }
                    else
                    {
                        Diag("performTriggerLogic 尚未就绪，下一帧重试订阅");
                    }
                }

                if (battle.signal != null)
                {
                    _hpChangeHandler = OnHpChange;
                    battle.signal.playerHpChange.AddListener(_hpChangeHandler);
                    subscribed = true;
                }

                EnsureTriggers();
            }
            catch (Exception ex)
            {
                _log("订阅失败：" + ex.Message);
            }

            // 关键：只有真的挂上监听才算绑定成功。之前无条件置 true，一旦在
            // performTriggerLogic 就绪之前绑过一次，之后就再也不会重试，整局都没有声音。
            _bound = subscribed;
            if (!subscribed)
            {
                _nextBindTryAt = Time.realtimeSinceStartup + 0.5f;
            }
            else
            {
                Diag("已订阅触发信号");
            }
        }

        private void Unbind()
        {
            // 注意：不能因为 _bound 为 false 就提前返回。订阅可能只成功了一半
            // （performTriggerLogic 没就绪但 battle.signal 挂上了），那样 playerHpChange
            // 会一直留着旧监听。这里按实际记录的句柄退订。
            try
            {
                PerformTriggerSignal signal = _boundSignal;
                if (signal != null)
                {
                    if (_fightHitHandler != null)
                    {
                        signal.characterFightHitSignal.RemoveListener(_fightHitHandler);
                    }
                    if (_movePointsHandler != null)
                    {
                        signal.heroMovePointsSignal.RemoveListener(_movePointsHandler);
                    }
                    if (_starUpHandler != null)
                    {
                        signal.heroStarUpSignal.RemoveListener(_starUpHandler);
                    }
                    if (_monsterShowHandler != null)
                    {
                        signal.monsterShowSignal.RemoveListener(_monsterShowHandler);
                    }
                }

                if (_boundBattle != null && _boundBattle.signal != null && _hpChangeHandler != null)
                {
                    _boundBattle.signal.playerHpChange.RemoveListener(_hpChangeHandler);
                }
            }
            catch
            {
                // 退订失败不致命，换局后旧实例也不会再派发。
            }

            _fightHitHandler = null;
            _movePointsHandler = null;
            _starUpHandler = null;
            _monsterShowHandler = null;
            _hpChangeHandler = null;
            _bound = false;
            _boundSignal = null;
            _boundBattle = null;
            _nextPlayAt = 0f;
            _boundMapId = -1;
            _boundDifficulty = -1;
            _lastPlayedId = 0;
            _battleBoundAt = 0f;
            _openerDone = false;
            _bossSeen = false;
            _pendingStarAt = 0f;
            _pendingStarPlayer = 0L;
            _pendingStarLevel = 0;
            _nextBindTryAt = 0f;
            _nextPollAt = 0f;
            _knownHp.Clear();
            _knownLevel.Clear();
            _knownPlayers.Clear();
            _lastHitAt = 0f;
            _lastStarAt = 0f;
            _pendingVoices.Clear();
        }

        /// <summary>一次性诊断日志，用来确认信号到底有没有到。</summary>
        private void Diag(string message)
        {
            try
            {
                _log("[diag] " + message);
            }
            catch
            {
            }
        }

        private void Warn(string message)
        {
            try
            {
                _log(message);
            }
            catch
            {
            }
        }

        private void EnsureTriggers()
        {
            RoomInfo room = CurrentRoom();
            _boundMapId = room == null ? -1 : room.MapId;
            _boundDifficulty = room == null ? -1 : room.Difficulty;
            _officialSetId = room == null ? 0 : OfficialSetIdOf(room);
            _isMutatorPve = room != null && BattleConfig.IsMutatorPve(room.MapType);
            string source;
            List<PerformTriggerConfigure> list;

            if (_officialSetId != 0)
            {
                source = "official:" + room.MapId + ":" + room.Difficulty;
                list = LoadFromOfficialSet(room);
            }
            else
            {
                source = "global";
                list = LoadFromAllTriggers();
            }

            if (list == null)
            {
                list = LoadFromAllTriggers();
                source = "global";
            }

            // 开场白用「裁判加入战斗」那批：官方信号没有派发点，只能由插件自己播。
            // 它跟当前的台词集是互补的（S1001 只含 T121、S1002 只含 T221），所以进图时一并取上。
            _openers = LoadOpeners();

            // 一次性音频自检：把 Audio 表、trigger.Audio、angelMode、PostEvent 返回值摊开。
            // 排查「有气泡没声音」时，看日志里这一行就够。
            if (!_diagAudioProbe)
            {
                _diagAudioProbe = true;
                Diag(AudioBridge.Probe());
            }

            if (_triggers != null && _triggerSource == source)
            {
                return;
            }

            _triggers = list;
            _triggerSource = source;

            if (_triggers != null && _triggers.Count > 0)
            {
                _log("解说台词集：" + source + "，共 " + _triggers.Count + " 条触发");
            }
        }

        /// <summary>这一局难度配置里的 PerformTriggerSetId; 取不到或为 0 表示官方在这张图不会播。</summary>
        private static int OfficialSetIdOf(RoomInfo room)
        {
            try
            {
                var items = room.MapDifficultyId.GetMapGameDifficultyItems();
                if (items == null)
                {
                    return 0;
                }

                int difficulty = room.Difficulty;
                if (difficulty < 0 || difficulty >= items.Count || items[difficulty] == null)
                {
                    return 0;
                }

                return items[difficulty].PerformTriggerSetId;
            }
            catch
            {
                return 0;
            }
        }

        private static List<PerformTriggerConfigure> LoadFromOfficialSet(RoomInfo room)
        {
            try
            {
                var items = room.MapDifficultyId.GetMapGameDifficultyItems();
                int difficulty = room.Difficulty;
                if (items == null || difficulty < 0 || difficulty >= items.Count || items[difficulty] == null)
                {
                    return null;
                }

                int setId = items[difficulty].PerformTriggerSetId;
                if (setId == 0)
                {
                    return null;
                }

                PerformTriggerSetConfigure set = setId.GetPerformTriggerSetConfigure();
                if (set == null || set.PerformTriggerSetConfigureItems == null)
                {
                    return null;
                }

                List<PerformTriggerConfigure> list = new List<PerformTriggerConfigure>();
                foreach (PerformTriggerSetConfigureItem item in set.PerformTriggerSetConfigureItems)
                {
                    if (item == null)
                    {
                        continue;
                    }

                    PerformTriggerConfigure trigger = item.TriggerId.GetPerformTriggerConfigure();
                    if (IsUsable(trigger))
                    {
                        list.Add(trigger);
                    }
                }

                SortByPriority(list);
                return list.Count > 0 ? list : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 取「裁判加入战斗」那一批触发当作开场白用。官方把它们挂在
        /// PerformTriggerType.RefereeJoinBattle 上，但 refereeJoinBattleSignal 全仓没有派发点，
        /// 所以正常游戏里这 6 句一次都不会出现；插件在每局开头自己播一次。
        /// </summary>
        private static List<PerformTriggerConfigure> LoadOpeners()
        {
            try
            {
                PerformConfigure configure = StaticConfigure.Perform;
                if (configure == null || configure.Triggers == null)
                {
                    return null;
                }

                List<PerformTriggerConfigure> list = new List<PerformTriggerConfigure>();
                foreach (PerformTriggerConfigure trigger in configure.Triggers)
                {
                    if (IsUsable(trigger) && trigger.PerformTriggerType == PerformTriggerType.RefereeJoinBattle)
                    {
                        list.Add(trigger);
                    }
                }

                // 同优先级档内随机，进来时打乱一次即可。
                SortByPriority(list);
                return list;
            }
            catch
            {
                return null;
            }
        }

        private static List<PerformTriggerConfigure> LoadFromAllTriggers()
        {
            try
            {
                PerformConfigure configure = StaticConfigure.Perform;
                if (configure == null || configure.Triggers == null)
                {
                    return null;
                }

                List<PerformTriggerConfigure> list = new List<PerformTriggerConfigure>();
                foreach (PerformTriggerConfigure trigger in configure.Triggers)
                {
                    if (IsUsable(trigger))
                    {
                        list.Add(trigger);
                    }
                }

                SortByPriority(list);
                return list;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsUsable(PerformTriggerConfigure trigger)
        {
            return trigger != null
                && trigger.PerformTriggerActionType == PerformTriggerActionType.RefereeCall
                && trigger.PerformTriggerActionParams != null
                && trigger.PerformTriggerActionParams.Count > 1;
        }

        /// <summary>
        /// 按优先级分档：档内顺序随机。
        /// 官方表里 1xx（预选/淘汰赛场）与 2xx（决赛场）是两套参数完全相同的镜像，
        /// 优先级也相同；如果按 Id 定序，「第一条命中即播」会让 2xx 那 41 句永远轮不到。
        /// 所以档内打乱，配合 PickPlayable 的同档随机，两套台词都能播出来。
        /// </summary>
        private static void SortByPriority(List<PerformTriggerConfigure> list)
        {
            if (list == null || list.Count < 2)
            {
                return;
            }

            list.Sort(delegate (PerformTriggerConfigure a, PerformTriggerConfigure b)
            {
                return b.Priority.CompareTo(a.Priority);
            });

            // 排序在 .NET 里不稳定，同优先级的分组正好靠这一点随机化；这里再显式洗一次，
            // 保证每次进图顺序都不一样。
            int i = 0;
            while (i < list.Count)
            {
                int j = i + 1;
                while (j < list.Count && list[j].Priority == list[i].Priority)
                {
                    j++;
                }

                for (int k = j - 1; k > i; k--)
                {
                    int swap = UnityEngine.Random.Range(i, k + 1);
                    if (swap != k)
                    {
                        PerformTriggerConfigure temp = list[k];
                        list[k] = list[swap];
                        list[swap] = temp;
                    }
                }

                i = j;
            }
        }

        // ---------------- 信号回调 ----------------

        private void OnFightHit(long defenderId, long attackerId, int changeHp, bool isAlive)
        {
            int damage = changeHp * -1;
            if (!_diagFightHit)
            {
                _diagFightHit = true;
                Diag("收到 characterFightHit: defender=" + defenderId + " attacker=" + attackerId
                    + " changeHp=" + changeHp + " isAlive=" + isAlive);
            }

            if (damage < 0)
            {
                return;
            }

            // 记下来，轮询看到同一处掉血时不再重复解说。
            RecordHit(defenderId, damage, Time.realtimeSinceStartup);
            EvaluateHit(defenderId, attackerId, damage, isAlive, true);
        }

        private void OnHpChange(HeroHpChangeS2C change, bool isFight)
        {
            if (change == null || isFight || change.RealChangeHp > 0)
            {
                return;
            }

            if (!_diagHpChange)
            {
                _diagHpChange = true;
                Diag("收到 playerHpChange: isFight=" + isFight + " dmg=" + change.RealChangeHp
                    + " type=" + change.DamageType + " killer=" + change.Killer
                    + " playerId=" + change.PlayerId + " currHp=" + change.CurrHp);
            }

            int damageType = change.DamageType;
            if ((damageType == 1 || damageType == 2) && change.Killer > 0)
            {
                int damage = change.RealChangeHp * -1;
                RecordHit(change.PlayerId, damage, Time.realtimeSinceStartup);
                EvaluateHit(change.PlayerId, change.Killer, damage, change.CurrHp > 0, false);
                return;
            }

            if (change.CurrHp <= 0)
            {
                BattlePlayerData defender = GetPlayerData(change.PlayerId);
                if (defender != null && defender.characterType == CharacterType.Hero)
                {
                    EvaluateHit(change.PlayerId, change.Killer, change.RealChangeHp * -1, false, false);
                }
            }
        }

        private void OnMovePoints(long playerId, int movePoint)
        {
            if (!_diagMove)
            {
                _diagMove = true;
                Diag("收到 heroMovePoints: playerId=" + playerId + " movePoint=" + movePoint);
            }

            if (_triggers == null || playerId == 0L || movePoint == 0)
            {
                return;
            }

            if (!CanPlay())
            {
                return;
            }

            BattlePlayerData player = GetPlayerData(playerId);
            bool hasPlayer = player != null;
            int characterId = CharacterIdOf(player);

            _matched.Clear();
            foreach (PerformTriggerConfigure trigger in _triggers)
            {
                if (trigger.PerformTriggerType != PerformTriggerType.HeroMoveFinalPoints)
                {
                    continue;
                }

                int roll = Roll();
                if (RefereeRules.MatchMovePoints(trigger, hasPlayer, characterId, movePoint, roll))
                {
                    _matched.Add(trigger);
                }
            }

            PlayMatched(PerformTriggerType.HeroMoveFinalPoints);
        }

        private void OnStarUp(long playerId, int starLevel)
        {
            if (!_diagStar)
            {
                _diagStar = true;
                Diag("收到 heroStarUp: playerId=" + playerId + " starLevel=" + starLevel);
            }

            RecordStar(playerId, starLevel);
            StarUpCore(playerId, starLevel);
        }

        /// <summary>升星判定主体：信号与轮询共用。</summary>
        private void StarUpCore(long playerId, int starLevel)
        {
            if (_triggers == null || playerId == 0L || starLevel <= 0)
            {
                return;
            }

            BattlePlayerData player = GetPlayerData(playerId);
            bool hasPlayer = player != null;
            int characterId = CharacterIdOf(player);

            _matched.Clear();
            foreach (PerformTriggerConfigure trigger in _triggers)
            {
                if (trigger.PerformTriggerType != PerformTriggerType.HeroStarUp)
                {
                    continue;
                }

                int roll = Roll();
                if (RefereeRules.MatchStarUp(trigger, hasPlayer, characterId, starLevel, roll, StarUpAnyStar))
                {
                    _matched.Add(trigger);
                }
            }

            if (_matched.Count == 0)
            {
                if (!_diagPollStar)
                {
                    _diagPollStar = true;
                    Diag("升星无匹配: playerId=" + playerId + " star=" + starLevel +
                         " characterId=" + characterId + " hasPlayer=" + hasPlayer);
                }

                return;
            }

            string reason;
            if (!CanPlay(out reason))
            {
                // 只有「节流中」值得等：其他原因（不在战斗、官方自己会播）等下去也没意义。
                if (reason == "节流中")
                {
                    _pendingStarPlayer = playerId;
                    _pendingStarLevel = starLevel;
                    _pendingStarAt = Time.realtimeSinceStartup;
                }

                Diag("升星命中但被拦下: " + reason + " playerId=" + playerId + " star=" + starLevel);
                _matched.Clear();
                return;
            }

            PlayMatched(PerformTriggerType.HeroStarUp);
        }

        private void OnMonsterShow(int monsterConfigId)
        {
            if (!_diagMonster)
            {
                _diagMonster = true;
                Diag("收到 monsterShow: id=" + monsterConfigId);
            }

            MonsterShowCore(monsterConfigId);
        }

        /// <summary>特定怪物刷新判定主体：信号与轮询共用。</summary>
        private void MonsterShowCore(int monsterConfigId)
        {
            if (_triggers == null || monsterConfigId <= 0)
            {
                return;
            }

            if (!CanPlay())
            {
                return;
            }

            _matched.Clear();
            foreach (PerformTriggerConfigure trigger in _triggers)
            {
                if (trigger.PerformTriggerType != PerformTriggerType.MonsterShow)
                {
                    continue;
                }

                int roll = Roll();
                if (RefereeRules.MatchMonsterShow(trigger, monsterConfigId, roll))
                {
                    _matched.Add(trigger);
                }
            }

            PlayMatched(PerformTriggerType.MonsterShow);
        }

        private void EvaluateHit(long defenderId, long attackerId, int damage, bool isAlive, bool isFight)
        {
            if (_triggers == null || defenderId == 0L)
            {
                return;
            }

            BattlePlayerData defender = GetPlayerData(defenderId);
            BattlePlayerData attacker = GetPlayerData(attackerId);

            // 官方：同阵营互殴不解说。
            if (defender != null && attacker != null && attacker.characterType == defender.characterType)
            {
                return;
            }

            HitInfo hit = new HitInfo();
            hit.IsFight = isFight;
            hit.Damage = damage < 0 ? 0 : damage;
            hit.HasDefender = defender != null;
            if (defender != null)
            {
                hit.DefenderType = defender.characterType;
                hit.DefenderCharacterId = CharacterIdOf(defender);
                hit.DefenderMaxHp = MaxHpOf(defender);
                hit.DefenderAlive = isAlive;
            }

            hit.HasAttacker = attacker != null;
            if (attacker != null)
            {
                hit.AttackerCharacterId = CharacterIdOf(attacker);
            }

            string blocked;
            if (!CanPlay(out blocked))
            {
                if (!_diagBlocked)
                {
                    _diagBlocked = true;
                    Diag("受击被闸门拦下: " + blocked + " defender=" + defenderId);
                }
                return;
            }

            _matched.Clear();
            foreach (PerformTriggerConfigure trigger in _triggers)
            {
                if (trigger.PerformTriggerType != PerformTriggerType.TakeDamage)
                {
                    continue;
                }

                int roll = Roll();
                if (RefereeRules.MatchTakeDamage(trigger, hit, roll))
                {
                    _matched.Add(trigger);
                }
            }

            if (!_diagHitMiss && _matched.Count == 0)
            {
                _diagHitMiss = true;
                Diag("受击未命中任何 trigger: defender=" + defenderId
                    + " hasDefender=" + hit.HasDefender
                    + " defType=" + hit.DefenderType
                    + " defId=" + hit.DefenderCharacterId
                    + " maxHp=" + hit.DefenderMaxHp
                    + " dmg=" + hit.Damage
                    + " alive=" + hit.DefenderAlive
                    + " isFight=" + hit.IsFight
                    + " attackerId=" + hit.AttackerCharacterId);
            }

            PlayMatched(PerformTriggerType.TakeDamage);
        }

        // ---------------- 轮询兜底 ----------------

        /// <summary>
        /// 低频扫描战场状态，把信号覆盖不到的变化补齐：
        ///   ① 血量下降 → 当作一次受击（单人局里 characterFightHit 只在开了命中演出时才发）；
        ///   ② 星级上升 → 当作一次升星（PVE 房间官方根本不发 heroStarUpSignal）；
        ///   ③ 新出现的单位 → 当作一次「特定怪物刷新」（monsterShowSignal 同理覆盖不全）。
        /// 读的都是 ReactiveProperty 的字段值，5 次/秒的开销可以忽略。
        /// </summary>
        private void PollState()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextPollAt)
            {
                return;
            }

            _nextPollAt = now + PollIntervalSeconds;

            BattleLogic battle = _boundBattle;
            if (battle == null || battle.PlayerDatas == null || _triggers == null)
            {
                return;
            }

            List<BattlePlayerData> datas = battle.PlayerDatas;
            for (int i = 0; i < datas.Count; i++)
            {
                BattlePlayerData playerData = datas[i];
                if (playerData == null || playerData.player == null)
                {
                    continue;
                }

                long id = playerData.player.Id;
                int hp = HpOf(playerData);
                int level = LevelOf(playerData);

                int oldHp;
                if (!_knownHp.TryGetValue(id, out oldHp))
                {
                    // 第一次见到这个单位：只记基线，不当成事件，否则一进战斗就满屏解说。
                    _knownHp[id] = hp;
                    _knownLevel[id] = level;
                    if (_knownPlayers.Add(id))
                    {
                        OnUnitAppeared(playerData);
                    }
                    continue;
                }

                if (hp < oldHp)
                {
                    _knownHp[id] = hp;
                    int damage = oldHp - hp;
                    // 与官方一致：同一次伤害已经由信号报过的不再重复。
                    if (IsDuplicateHit(id, damage, now))
                    {
                        continue;
                    }

                    RecordHit(id, damage, now);
                    EvaluateHit(id, 0L, damage, hp > 0, false);
                }
                else if (hp > oldHp)
                {
                    // 回血，只更新基线。
                    _knownHp[id] = hp;
                }

                int oldLevel;
                if (_knownLevel.TryGetValue(id, out oldLevel))
                {
                    if (level != oldLevel && !_diagLevelChange)
                    {
                        _diagLevelChange = true;
                        Diag("轮询到星级变化: id=" + id + " " + oldLevel + " -> " + level + " characterId=" + CharacterIdOf(playerData));
                    }

                    if (level > oldLevel && level > 0)
                    {
                        _knownLevel[id] = level;
                        if (!IsDuplicateStar(id, level, now))
                        {
                            RecordStar(id, level);
                            StarUpCore(id, level);
                        }
                    }
                    else if (level != oldLevel)
                    {
                        _knownLevel[id] = level;
                    }
                }
                else
                {
                    _knownLevel[id] = level;
                }
            }
        }

        /// <summary>新单位出现。只对怪物触发「特定怪物刷新」，并且跳过已经记录过的。</summary>
        private void OnUnitAppeared(BattlePlayerData playerData)
        {
            try
            {
                if (playerData.characterType != CharacterType.Monster)
                {
                    return;
                }

                if (playerData.player.characterConfig == null)
                {
                    return;
                }

                // 首领单位登场：bossAsAmy 打开时它就是「艾米本尊」，
                // 「裁判加入战斗」那批台词等到这一刻才播。
                if (BossAsAmy && IsBoss(playerData))
                {
                    if (!_bossSeen)
                    {
                        _bossSeen = true;
                        Diag("首领登场: id=" + playerData.player.characterConfig.Id);
                    }

                    if (!_openerDone)
                    {
                        PlayOpenerNow();
                    }
                }

                MonsterShowCore(playerData.player.characterConfig.Id);
            }
            catch
            {
            }
        }

        private static int HpOf(BattlePlayerData playerData)
        {
            try
            {
                if (playerData.Property == null || playerData.Property.HP == null)
                {
                    return 0;
                }

                return playerData.Property.HP.Value;
            }
            catch
            {
                return 0;
            }
        }

        private static int LevelOf(BattlePlayerData playerData)
        {
            try
            {
                if (playerData.Property == null || playerData.Property.level == null)
                {
                    return 0;
                }

                return playerData.Property.level.Value;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>信号已经报过这次伤害了吗？同一个人、同样的伤害、1.5 秒内视为同一次。</summary>
        private bool IsDuplicateHit(long defenderId, int damage, float now)
        {
            return _lastHitAt > 0f
                && now - _lastHitAt <= 1.5f
                && _lastHitDefender == defenderId
                && _lastHitDamage == damage;
        }

        private void RecordHit(long defenderId, int damage, float now)
        {
            _lastHitDefender = defenderId;
            _lastHitDamage = damage;
            _lastHitAt = now;
        }

        private bool IsDuplicateStar(long playerId, int level, float now)
        {
            return _lastStarAt > 0f
                && now - _lastStarAt <= 1.5f
                && _lastStarId == playerId
                && _lastStarLevel == level;
        }

        private void RecordStar(long playerId, int level)
        {
            _lastStarId = playerId;
            _lastStarLevel = level;
            _lastStarAt = Time.realtimeSinceStartup;
        }

        // ---------------- 取词与播放 ----------------

        private static int Roll()
        {
            return UnityEngine.Random.Range(0, 1000);
        }

        /// <summary>
        /// 每一个播放路径(信号回调也走这里)的统一闸门。
        /// 信号是在派发当时同步回调的, 不经过 Tick, 所以「官方会自己播」与「已离开战斗」这两个
        /// 条件必须在这里再判一次, 只放在 Tick 里挡不住。
        /// </summary>
        private bool CanPlay()
        {
            string reason;
            return CanPlay(out reason);
        }

        private bool CanPlay(out string reason)
        {
            if (!Enabled)
            {
                reason = "解说已关闭";
                return false;
            }

            if (_triggers == null || _triggers.Count == 0)
            {
                reason = "台词集为空";
                return false;
            }

            if (!InBattleScene())
            {
                reason = "不在战斗场景";
                return false;
            }

            if (OfficialAlreadyHandles(_boundBattle))
            {
                reason = "官方自己会播";
                return false;
            }

            if (Time.realtimeSinceStartup < _nextPlayAt)
            {
                reason = "节流中";
                return false;
            }

            reason = null;
            return true;
        }

        /// <summary>
        /// 从本次命中集合里挑一条：先取最高优先级那一档，档内随机；
        /// 若随机到的是上一次刚播过的那条且还有别的候选，则换一条，避免同一句连着刷两遍。
        /// </summary>
        private void PlayMatched(PerformTriggerType type)
        {
            if (_matched.Count == 0)
            {
                return;
            }

            int bestPriority = _matched[0].Priority;
            int total = 0;
            for (int i = 0; i < _matched.Count; i++)
            {
                if (_matched[i].Priority != bestPriority)
                {
                    break;
                }
                total = i + 1;
            }

            int chosen = 0;
            if (total > 1)
            {
                chosen = UnityEngine.Random.Range(0, total);
                if (_matched[chosen].Id == _lastPlayedId)
                {
                    chosen = (chosen + 1) % total;
                }
            }

            _lastPlayedId = _matched[chosen].Id;
            Play(_matched[chosen]);
            _matched.Clear();
        }

        /// <summary>
        /// 开场白：官方的「裁判加入战斗」信号全仓没有派发点（PerformTriggerLogic 里挂了监听但
        /// 没有任何地方 Dispatch），所以 T121/T221 那 6 句在官服永远播不出来。这里在每局开头
        /// 主动播一次「裁判登场」，把这批台词用起来，也更像比赛开场。
        /// </summary>
        private void TryPlayOpener()
        {
            if (!Enabled || !OpenersEnabled || _openerDone || _boundBattle == null)
            {
                return;
            }

            if (Time.realtimeSinceStartup - _battleBoundAt < 1.2f)
            {
                return;
            }

            // bossAsAmy 打开时，「裁判加入战斗」等首领真的登场再播；
            // 关闭时场上不会有艾米、也没有首领映射，只能每局开头播一次。
            if (BossAsAmy && !_bossSeen)
            {
                return;
            }

            PlayOpenerNow();
        }

        /// <summary>真正播开场白。播成功才标记，被节流挡下就保留机会到下一次。</summary>
        private void PlayOpenerNow()
        {
            if (_openers == null || _openers.Count == 0)
            {
                _openerDone = true;
                return;
            }

            string reason;
            if (!CanPlay(out reason))
            {
                Diag("开场白被拦下: " + reason);
                return;
            }

            _openerDone = true;
            PerformTriggerConfigure opener = _openers[UnityEngine.Random.Range(0, _openers.Count)];
            _lastPlayedId = opener.Id;
            Play(opener);
        }

        private void Play(PerformTriggerConfigure trigger)
        {
            string text = PickLine(trigger);
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _nextPlayAt = Time.realtimeSinceStartup + Mathf.Max(200, IntervalMs) / 1000f;

            if (!_diagPlayed)
            {
                _diagPlayed = true;
                Diag("首次播报: trigger=" + trigger.Id + " type=" + trigger.PerformTriggerType + " text=" + text.Trim());
            }

            ShowBubble(text.Trim());
            ScheduleVoices(trigger);
        }

        /// <summary>
        /// 按官方的做法把这条触发的配音排进队列：Audio 的 key 是音频配置 id，value 是延迟毫秒。
        /// 官方 PlayPerformAudio 只是多了一道「场上必须有 1061 且 CharacterInst 非空」的检查，
        /// 我方是替身发送者、没有 CharacterInst，所以直接排自己的队。
        /// </summary>
        private void ScheduleVoices(PerformTriggerConfigure trigger)
        {
            if (!VoiceEnabled || trigger == null || trigger.Audio == null || trigger.Audio.Count == 0)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            try
            {
                foreach (KeyValuePair<int, int> pair in trigger.Audio)
                {
                    int audioId = pair.Key;
                    if (audioId <= 0)
                    {
                        continue;
                    }

                    float delay = Mathf.Max(0, pair.Value) / 1000f;
                    _pendingVoices.Add(new PendingVoice { AudioId = audioId, DueAt = now + delay });
                }
            }
            catch (Exception ex)
            {
                Warn("[WARN] 排配音失败：" + ex.Message);
            }
        }

        /// <summary>每帧看看有没有到点的配音，到点就交给官方音频管理器播。</summary>
        private void TickVoices()
        {
            if (_pendingVoices.Count == 0)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            for (int i = _pendingVoices.Count - 1; i >= 0; i--)
            {
                PendingVoice voice = _pendingVoices[i];
                if (now < voice.DueAt)
                {
                    continue;
                }

                _pendingVoices.RemoveAt(i);
                PlayVoice(voice.AudioId);
            }
        }

        private void PlayVoice(int audioId)
        {
            // 缺表的事件只记一次，别让官方 SendEvent 每次刷 LogError。
            if (_missingAudio.Contains(audioId))
            {
                return;
            }

            try
            {
                if (StaticConfigure.Audio == null || StaticConfigure.Audio.EventDict == null
                    || !StaticConfigure.Audio.EventDict.ContainsKey(audioId))
                {
                    _missingAudio.Add(audioId);
                    if (!_diagVoiceMissing)
                    {
                        _diagVoiceMissing = true;
                        Diag("配音事件不在 Audio 表里，跳过：" + audioId);
                    }
                    return;
                }

                if (Stage.inst == null)
                {
                    return;
                }

                AudioEventConfigure config = StaticConfigure.Audio.EventDict[audioId];
                bool isBlock = config != null && config.IsBlock;
                bool angelMode = AudioBridge.IsAngelMode();

                uint playingId = AudioBridge.Play(audioId, Stage.inst.gameObject);

                if (!_diagVoice)
                {
                    _diagVoice = true;
                    Diag("首次播配音: audio=" + audioId
                        + " name=" + (config == null ? "?" : config.EventName)
                        + " wwise=" + (config == null ? 0u : config.EventID)
                        + " isBlock=" + isBlock
                        + " angelMode=" + angelMode
                        + " playingId=" + playingId);
                }
            }
            catch (Exception ex)
            {
                _missingAudio.Add(audioId);
                Warn("[WARN] 播配音失败：" + ex.Message);
            }
        }

        private static string PickLine(PerformTriggerConfigure trigger)
        {
            if (trigger == null || trigger.PerformTriggerActionParams == null)
            {
                return null;
            }

            var parameters = trigger.PerformTriggerActionParams;
            int count = parameters.Count;
            if (count <= 1)
            {
                return null;
            }

            // [0] 是演出 id，[1..] 才是台词，跟官方一致随机取一条。
            int start = 1;
            int index = start + UnityEngine.Random.Range(0, count - start);
            int lineId = parameters[index];
            if (lineId <= 0)
            {
                return null;
            }

            try
            {
                return UIHelper.GetLocal(lineId, UIStringType.Perform);
            }
            catch
            {
                return null;
            }
        }

        private static BattlePlayerData GetPlayerData(long playerId)
        {
            try
            {
                BattleLogic battle = CurrentBattle();
                if (battle == null || playerId == 0L)
                {
                    return null;
                }

                return battle.GetPlayerDataById(playerId);
            }
            catch
            {
                return null;
            }
        }

        private int CharacterIdOf(BattlePlayerData playerData)
        {
            try
            {
                if (playerData == null || playerData.player == null || playerData.player.characterConfig == null)
                {
                    return 0;
                }

                int id = playerData.player.characterConfig.Id;
                if (id == RefereeCharacterId)
                {
                    return id;
                }

                // BossAsAmy：首领单位在判定时被当作裁判艾米，这样官方写给艾米的
                // T122-T127 / T222-T227 那批「挨打」「出手」「倒下」的台词，在普通地图打 BOSS 时也能播。
                if (BossAsAmy && IsBoss(playerData))
                {
                    return RefereeCharacterId;
                }

                return id;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>该单位是不是首领。读 Monster 表里的 MonsterType（Enum: None/Normal/Boss/Elite）。</summary>
        private static bool IsBoss(BattlePlayerData playerData)
        {
            try
            {
                if (playerData == null || playerData.player == null || playerData.player.characterConfig == null)
                {
                    return false;
                }

                return playerData.player.characterConfig.MonsterType == MonsterType.Boss;
            }
            catch
            {
                return false;
            }
        }

        private static int MaxHpOf(BattlePlayerData playerData)
        {
            try
            {
                if (playerData == null || playerData.Property == null)
                {
                    return 0;
                }

                return playerData.Property.maxHP;
            }
            catch
            {
                return 0;
            }
        }

        // ---------------- 气泡 ----------------

        /// <summary>
        /// 优先走官方通道，两条路都用官方的组件与配色，只是承载容器不同：
        ///   1) 官方消息窗正在显示（多人局 / MapType 10）——直接 Dispatch battleMessage，跟官方解说完全同一条路；
        ///   2) 窗口没显示（单人局）——用官方 ChatItem 组件自己渲染一条 REFEREE 消息。
        /// 两条都不行时才退回自绘。
        /// </summary>
        private void TickBubble()
        {
            if (GRoot.inst == null)
            {
                return;
            }

            GComponent active = ActiveBubble();
            if (active != null)
            {
                if (active.parent == null)
                {
                    GRoot.inst.AddChild(active);
                }

                GRoot.inst.SetChildIndex(active, GRoot.inst.numChildren - 1);
                PlaceBubble(active);
            }

            if (_bubbleHideAt > 0f && Time.realtimeSinceStartup >= _bubbleHideAt)
            {
                HideBubble();
            }
        }

        private GComponent ActiveBubble()
        {
            // 只在显示计时器未到期时返回当前气泡; 否则 TickBubble 会把刚移除的气泡又挂回去。
            if (_bubbleHideAt <= 0f)
            {
                return null;
            }

            if (_chatItem != null)
            {
                return _chatItem;
            }

            return _bubbleRoot;
        }

        private void PlaceBubble(GComponent root)
        {
            if (root == null || GRoot.inst == null)
            {
                return;
            }

            float x = GRoot.inst.width - root.width - 28f;
            root.SetPosition(Mathf.Max(12f, x), 150f, 0f);
        }

        private void ShowBubble(string text)
        {
            HideBubble();

            if (GRoot.inst == null)
            {
                return;
            }

            _bubbleHideAt = Time.realtimeSinceStartup + Mathf.Max(600, DurationMs) / 1000f;

            if (TryShowOfficialBubble(text))
            {
                return;
            }

            DrawBubble(text);
        }

        /// <summary>
        /// 官方窗口在显示时走信号，否则把官方 ChatItem 组件自己挂到 GRoot 上。
        /// </summary>
        private bool TryShowOfficialBubble(string text)
        {
            BattlePlayerData amy = AmySender();
            if (amy == null)
            {
                return false;
            }

            BattleMessage message = new BattleMessage(amy, text, MessageType.REFEREE);

            try
            {
                if (SimpleSingletonProvider<UIManager>.hasInstance)
                {
                    ExpressionListWindow list = UIManager.inst.ExpressionList;
                    if (list != null && list.isShowing)
                    {
                        if (SimpleSingletonProvider<GameLogicManager>.hasInstance)
                        {
                            CommunicateLogic communicate = SimpleSingletonProvider<GameLogicManager>.inst.communicate;
                            if (communicate != null && communicate.Signal != null)
                            {
                                communicate.Signal.battleMessage.Dispatch(message);
                                return true;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log("官方消息窗投递失败：" + ex.Message);
            }

            UIExpression_Com_ChatItem item = EnsureChatItem();
            if (item == null)
            {
                return false;
            }

            try
            {
                if (item.parent != null)
                {
                    item.parent.RemoveChild(item);
                }

                item.RefreshInfo(message);
                GRoot.inst.AddChild(item);
                PlaceBubble(item);
                GRoot.inst.SetChildIndex(item, GRoot.inst.numChildren - 1);
                return true;
            }
            catch (Exception ex)
            {
                _log("官方气泡渲染失败，改用自绘：" + ex.Message);
                _officialUnavailable = true;
                try
                {
                    item.Dispose();
                }
                catch
                {
                }

                _chatItem = null;
                return false;
            }
        }

        private UIExpression_Com_ChatItem EnsureChatItem()
        {
            if (_chatItem != null)
            {
                return _chatItem;
            }

            if (_officialUnavailable)
            {
                return null;
            }

            if (UIPackage.GetByName("ExpressionList") == null)
            {
                RequestPackage();
                return null;
            }

            try
            {
                _chatItem = UIPackage.CreateObject(
                    "ExpressionList",
                    "Expression_Com_ChatItem",
                    typeof(UIExpression_Com_ChatItem)) as UIExpression_Com_ChatItem;
            }
            catch (Exception ex)
            {
                _log("创建官方气泡失败：" + ex.Message);
                _chatItem = null;
            }

            if (_chatItem == null)
            {
                _officialUnavailable = true;
                return null;
            }

            _chatItem.touchable = false;
            return _chatItem;
        }

        private void RequestPackage()
        {
            if (_packageRequested)
            {
                return;
            }

            _packageRequested = true;
            LoadPackageAsync();
        }

        private async void LoadPackageAsync()
        {
            try
            {
                await UIPackage.AddPackageAsync("ExpressionList", string.Empty);
            }
            catch (Exception ex)
            {
                _log("加载 ExpressionList 包失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 假发送者：走 RoomPlayer(Player) 这条官方路径，characterConfig 与立绘都由游戏自己填。
        /// Id 取负值，避免和真实玩家撞号。
        /// </summary>
        private BattlePlayerData AmySender()
        {
            if (_amySender != null)
            {
                return _amySender;
            }

            try
            {
                party.model.Player player = new party.model.Player();
                player.Id = -RefereeCharacterId;
                player.Nick = "裁判艾米";
                player.Hero = new party.model.Hero();
                player.Hero.HeroId = RefereeCharacterId;
                _amySender = new BattlePlayerData(new RoomPlayer(player));
            }
            catch (Exception ex)
            {
                _log("构造裁判发送者失败：" + ex.Message);
                _amySender = null;
            }

            return _amySender;
        }

        private string ResolveAvatarUrl()
        {
            try
            {
                BattlePlayerData amy = AmySender();
                if (amy == null || amy.player == null || amy.player.standingPainting == null)
                {
                    return null;
                }

                return amy.player.standingPainting.ProfilePhoto;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>官方组件不可用时的兜底：照官方 ChatItem 的布局手搭一个。</summary>
        private void DrawBubble(string text)
        {
            const float width = 452f;
            const float padding = 14f;
            const float headerHeight = 24f;
            const float avatarSize = 68f;
            const float avatarGap = 12f;

            float textLeft = padding + avatarSize + avatarGap;
            float textWidth = width - textLeft - padding;

            GTextField header = new GTextField();
            header.text = "裁判艾米";
            header.textFormat.size = 16;
            header.color = new Color(1f, 0.72f, 0.82f, 1f);

            GTextField body = new GTextField();
            body.autoSize = AutoSizeType.Height;
            body.textFormat.size = 18;
            body.color = Color.white;
            // 先给宽度再给文本, autoSize=Height 才算得出高度。
            body.width = textWidth;
            body.text = text;

            float bodyHeight = body.height;
            if (bodyHeight <= 0f)
            {
                bodyHeight = 24f;
            }

            float textHeight = headerHeight + bodyHeight;
            float height = Mathf.Max(avatarSize + padding * 2f, textHeight + padding * 2f);

            GComponent root = new GComponent();
            root.SetSize(width, height);
            root.opaque = false;
            root.touchable = false;

            GGraph background = new GGraph();
            background.SetSize(width, height);
            background.SetPosition(0f, 0f, 0f);
            background.touchable = false;
            background.DrawRoundRect(width, height, new Color(0.05f, 0.05f, 0.08f, 0.86f), new float[] { 12f, 12f, 12f, 12f });
            root.AddChild(background);

            GGraph accent = new GGraph();
            accent.SetSize(4f, height - 16f);
            accent.SetPosition(0f, 8f, 0f);
            accent.touchable = false;
            accent.DrawRoundRect(4f, height - 16f, new Color(0.95f, 0.32f, 0.52f, 1f), new float[] { 2f, 2f, 2f, 2f });
            root.AddChild(accent);

            // 艾米头像：走 GLoader 的 Resources 外部贴图通道（非 ui:// 前缀）。
            string avatarUrl = ResolveAvatarUrl();
            if (!string.IsNullOrEmpty(avatarUrl))
            {
                GLoader avatar = new GLoader();
                avatar.touchable = false;
                avatar.SetSize(avatarSize, avatarSize);
                avatar.SetPosition(padding, (height - avatarSize) * 0.5f, 0f);
                avatar.url = avatarUrl;
                root.AddChild(avatar);
            }

            float textY = Mathf.Max(padding, (height - textHeight) * 0.5f);
            header.SetPosition(textLeft, textY, 0f);
            header.touchable = false;
            root.AddChild(header);

            body.SetPosition(textLeft, textY + headerHeight, 0f);
            body.touchable = false;
            root.AddChild(body);

            _bubbleRoot = root;
            GRoot.inst.AddChild(root);
            PlaceBubble(root);
            GRoot.inst.SetChildIndex(root, GRoot.inst.numChildren - 1);
        }

        private void HideBubble()
        {
            _bubbleHideAt = -1f;

            if (_chatItem != null)
            {
                try
                {
                    if (_chatItem.parent != null)
                    {
                        _chatItem.parent.RemoveChild(_chatItem);
                    }
                }
                catch
                {
                    // 场景切换时 GRoot 可能已被重建，忽略。
                }
            }

            if (_bubbleRoot == null)
            {
                return;
            }

            try
            {
                if (_bubbleRoot.parent != null)
                {
                    _bubbleRoot.parent.RemoveChild(_bubbleRoot);
                }
                _bubbleRoot.Dispose();
            }
            catch
            {
                // 场景切换时 GRoot 可能已被重建，忽略。
            }

            _bubbleRoot = null;
        }
    }
}
