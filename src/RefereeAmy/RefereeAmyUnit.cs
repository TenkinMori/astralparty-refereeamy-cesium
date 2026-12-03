using System;
using System.Collections.Generic;
using System.Reflection;
using Cysharp.Threading.Tasks;
using Core.Unit;
using FairyGUI;
using GameLogic;
using Tools;
using UnityEngine;

namespace RefereeAmy
{
    /// <summary>
    /// 在本地往战场上塞一个真正的裁判艾米（怪物 1061），让它每隔一段随机时间自己乱走 1-10 格。
    ///
    /// 官方那条路是 BattleLogic.InstantiateMonster，但它会抢镜头播「怪物登场」演出，
    /// 所以这里自己走一遍：RoomInfo.TryAddMonster 注册（不注册会被 BattleLogic 的孤儿清理干掉），
    /// 再 new BattlePlayerData + InitCharacter。角色资源要先用 CharacterAssetManager.LoadCharacter 载入，
    /// 否则 InstantiateCharacter 找不到动画控制器；顺带这条路会把 1061 的语音 bank 也载进来。
    ///
    /// 移动直接复用官方的 CharacterMove.ExecuteMove（官方那套转向、补间位移、走格特效和小地图同步都在里面），
    /// 但 _End 传 false、canStep 留 1，绕开官方收尾分支里的方向箭头、地块闪光与 StopMove 对局结算。
    /// </summary>
    internal sealed class RefereeAmyUnit
    {
        /// <summary>本地假单位的玩家 id。用负数避开服务端分配的 id，也方便别处认出「这是我自己加的」。</summary>
        public const long UnitPlayerId = -1061L;

        private const int CharacterId = 1061;

        /// <summary>「深度改造」：无法被攻击或选中，受到伤害降低为 0。本地加它纯粹是为了看着像回事。</summary>
        private const int UntargetableBuffId = 10331101;

        /// <summary>本地造的这个 buff 用的唯一 id，避开服务端下发的那批。</summary>
        private const long UntargetableBuffUid = 1033110101L;

        private const string UnitNick = "裁判艾米";

        private readonly Action<string> _log;

        // 选格子时复用的缓冲：UnitLand.AdjacencyLandIds 每次 get 都清空重建，所以先拷进自己的表。
        private readonly List<int> _candidates = new List<int>();
        private readonly List<int> _spawnCandidates = new List<int>();
        private readonly HashSet<int> _occupiedLands = new HashSet<int>();

        private BattleLogic _battle;
        private party.model.Player _unitPlayer;
        private BattlePlayerData _unit;

        // 下一次自己溜达的时刻：跟回合、跟怪物都无关，纯粹按时间随机。
        private float _nextWalkAt;

        private float _nextSpawnTryAt;
        private float _nextSyncAt;
        private bool _spawning;
        private bool _buffAdded;

        // 是否正在走一条官方位移路径：走完才回到回合逻辑。
        private bool _walking;

        private bool _diagSpawned;
        private bool _diagSpawnFail;
        private bool _diagBuff;
        private bool _diagNoLand;

        public RefereeAmyUnit(Action<string> log)
        {
            _log = log;
        }

        public bool Enabled { get; set; } = true;

        /// <summary>每回合至少走几格。</summary>
        public int WalkMinTiles { get; set; } = 1;

        /// <summary>每次最多走几格。</summary>
        public int WalkMaxTiles { get; set; } = 10;

        /// <summary>两次走动之间最短间隔（秒）。</summary>
        public int WalkIntervalMin { get; set; } = 15;

        /// <summary>两次走动之间最长间隔（秒）。</summary>
        public int WalkIntervalMax { get; set; } = 30;

        /// <summary>场上这个艾米单位的最大生命值（属性面板与血条都读它）。</summary>
        public int UnitHp { get; set; } = 9999;

        public void Tick()
        {
            if (!Enabled)
            {
                return;
            }

            try
            {
                BattleLogic battle = CurrentBattle();
                if (battle == null)
                {
                    ResetBattleState(null);
                    return;
                }

                if (!ReferenceEquals(battle, _battle))
                {
                    ResetBattleState(battle);
                }

                // 官方自己还没收完开局数据时不许动，CharacterMove 里也是这道判断。
                if (!battle.clientFinishReady)
                {
                    return;
                }

                if (!IsUnitAlive(battle))
                {
                    if (_spawning)
                    {
                        return;
                    }

                    float now = Time.realtimeSinceStartup;
                    if (now < _nextSpawnTryAt)
                    {
                        return;
                    }

                    _nextSpawnTryAt = now + 1f;
                    TrySpawn(battle);
                    return;
                }

                if (_walking)
                {
                    return;
                }

                float now2 = Time.realtimeSinceStartup;
                KeepRegistered(battle, now2);

                // 不跟回合、也不跟怪物走：每隔一段随机时间自己溜达一趟。
                if (now2 >= _nextWalkAt)
                {
                    BeginTurn(battle);
                }
            }
            catch (Exception ex)
            {
                _walking = false;
                _log("[WARN] 场上单位循环：" + ex.GetType().Name + ":" + ex.Message);
            }
        }

        /// <summary>战斗结束/换局时把引用清掉，别去碰已经销毁的 GameObject。</summary>
        public void Dispose()
        {
            ResetBattleState(null);
        }

        private void ResetBattleState(BattleLogic battle)
        {
            _battle = battle;
            _unitPlayer = null;
            _unit = null;
            _nextWalkAt = 0f;
            _walking = false;
            _spawning = false;
            _buffAdded = false;
            _nextSpawnTryAt = 0f;
            _nextSyncAt = 0f;
        }

        private bool IsUnitAlive(BattleLogic battle)
        {
            if (_unit == null || _unit.CharacterInst == null)
            {
                return false;
            }

            return battle.PlayerDatas != null && battle.PlayerDatas.Contains(_unit);
        }

        /// <summary>
        /// RoomInfo 那边一旦重新收怪物快照就会把我们从 RoomActorDict 里清出去，
        /// 而 BattleLogic 的孤儿清理看到 GetPlayerById 为空会直接把单位杀掉。所以每次都要补登记。
        /// </summary>
        private void KeepRegistered(BattleLogic battle, float now)
        {
            if (_unitPlayer == null || now < _nextSyncAt)
            {
                return;
            }

            _nextSyncAt = now + 0.5f;

            RoomInfo room = CurrentRoom();
            if (room == null)
            {
                return;
            }

            if (room.Monsters != null)
            {
                for (int i = 0; i < room.Monsters.Count; i++)
                {
                    RoomPlayer existing = room.Monsters[i];
                    if (existing != null && existing.Id == UnitPlayerId)
                    {
                        return;
                    }
                }
            }

            if (room.GetPlayerById(UnitPlayerId) == null)
            {
                room.TryAddMonster(_unitPlayer);
            }
        }

        /// <summary>每趟走几格：在 [WalkMinTiles, WalkMaxTiles] 里随机。</summary>
        private int RollSteps()
        {
            int min = Mathf.Max(1, WalkMinTiles);
            int max = Mathf.Max(min, WalkMaxTiles);
            return UnityEngine.Random.Range(min, max + 1);
        }

        /// <summary>两次走动之间隔多久：在 [WalkIntervalMin, WalkIntervalMax] 秒里随机。</summary>
        private float RollInterval()
        {
            int min = Mathf.Max(1, WalkIntervalMin);
            int max = Mathf.Max(min, WalkIntervalMax);
            return UnityEngine.Random.Range(min, max + 1);
        }

        private async void TrySpawn(BattleLogic battle)
        {
            _spawning = true;
            try
            {
                RoomInfo room = CurrentRoom();
                if (room == null)
                {
                    return;
                }

                UnitLand land = PickSpawnLand(battle);
                if (land == null)
                {
                    if (!_diagNoLand)
                    {
                        _diagNoLand = true;
                        _log("[WARN] 找不到能落脚的地块，本局不添加艾米单位");
                    }

                    return;
                }

                party.model.Player player = BuildPlayer(battle, land);

                // 先加载角色资源（含动画控制器与语音 bank）。官方怪物预载走的就是这一句。
                RoomPlayer rp = room.TryAddMonster(player);
                if (rp == null)
                {
                    LogSpawnFail("TryAddMonster 返回空");
                    return;
                }

                _unitPlayer = player;

                if (rp.standingPainting != null)
                {
                    await SimpleSingletonProvider<Core.CharacterAssetManager>.inst.LoadCharacter(0L, CharacterId, rp.standingPainting, CharacterType.Monster);
                }

                if (!ReferenceEquals(battle, _battle) || battle == null)
                {
                    return;
                }

                BattlePlayerData data = new BattlePlayerData(rp);
                battle.PlayerDatas.Add(data);

                // initialization=false：不要放大登场、不要抢镜头，走的是「中途接回来」那条分支。
                data.InitCharacter(false);

                if (data.CharacterInst == null)
                {
                    LogSpawnFail("InitCharacter 之后没有 CharacterInst");
                    battle.PlayerDatas.Remove(data);
                    return;
                }

                _unit = data;
                _walking = false;
                _buffAdded = false;
                // 刚上场先站 3 秒，之后按随机间隔自己走。
                _nextWalkAt = Time.realtimeSinceStartup + 3f;

                battle.signal.minimapUpdate.Dispatch();
                AddUntargetableBuff(data);

                if (!_diagSpawned)
                {
                    _diagSpawned = true;
                    _log("已在场上添加裁判艾米单位，起始地块 " + land.Id + "，血量 " + Mathf.Max(1, UnitHp) + "，每 " + WalkIntervalMin + "-" + WalkIntervalMax + " 秒走一次，每次 1-" + WalkMaxTiles + " 格");
                }
            }
            catch (Exception ex)
            {
                LogSpawnFail(ex.GetType().Name + ":" + ex.Message);
            }
            finally
            {
                _spawning = false;
            }
        }

        private void LogSpawnFail(string why)
        {
            if (_diagSpawnFail)
            {
                return;
            }

            _diagSpawnFail = true;
            _log("[WARN] 添加裁判艾米单位失败：" + why);
        }

        private party.model.Player BuildPlayer(BattleLogic battle, UnitLand land)
        {
            party.model.Hero hero = new party.model.Hero();
            hero.PlayerId = UnitPlayerId;
            hero.HeroId = CharacterId;
            hero.NodeId = land.Id;
            hero.BeBornNodeId = land.Id;
            hero.Lv = 1;
            int hp = Mathf.Max(1, UnitHp);
            hero.MaxHp = hp;
            hero.Hp = hp;
            hero.Attack = 0;
            hero.Defense = 0;
            hero.MovePoint = 1;

            // 官方「无法被挑战」用的就是这个字段：不能选中、不会被追击。
            hero.NotSelect = true;

            // 跟着自己的阵营走，避免被当成敌人画成红名；NotSelect 已经保证谁都选不中它。
            hero.TeamId = (int)SelfTeamId(battle);

            party.model.Player player = new party.model.Player();
            player.Id = UnitPlayerId;
            player.Nick = UnitNick;
            player.IsBot = true;
            player.Hero = hero;
            return player;
        }

        private static long SelfTeamId(BattleLogic battle)
        {
            try
            {
                if (battle.PlayerDatas == null)
                {
                    return 0L;
                }

                for (int i = 0; i < battle.PlayerDatas.Count; i++)
                {
                    BattlePlayerData data = battle.PlayerDatas[i];
                    if (data == null || data.player == null || data.characterType != CharacterType.Hero)
                    {
                        continue;
                    }

                    return data.player.TeamId;
                }
            }
            catch
            {
                // 取不到就用 0，官方怪物默认也是 0。
            }

            return 0;
        }

        /// <summary>优先落在某个英雄旁边，看起来像是「裁判站到场边」；不行就随便找个可用地块。</summary>
        private UnitLand PickSpawnLand(BattleLogic battle)
        {
            LandManager manager = HasLandManager() ? SimpleSingletonProvider<LandManager>.inst : null;
            if (manager == null || manager.NodeDict == null)
            {
                return null;
            }

            CollectOccupiedLands(battle);

            _spawnCandidates.Clear();

            BattlePlayerData anchor = null;
            if (battle.PlayerDatas != null)
            {
                for (int i = 0; i < battle.PlayerDatas.Count; i++)
                {
                    BattlePlayerData data = battle.PlayerDatas[i];
                    if (data == null || data.characterType != CharacterType.Hero || data.CharacterInst == null)
                    {
                        continue;
                    }

                    if (data.CharacterInst.standLand == null)
                    {
                        continue;
                    }

                    if (anchor == null || UnityEngine.Random.Range(0, 2) == 0)
                    {
                        anchor = data;
                    }
                }
            }

            if (anchor != null)
            {
                List<int> neighbours = anchor.CharacterInst.standLand.AdjacencyLandIds;
                for (int i = 0; i < neighbours.Count; i++)
                {
                    UnitLand candidate = manager.GetLandById(neighbours[i]);
                    if (IsGoodSpawnLand(candidate, anchor.CharacterInst.standLand.Id))
                    {
                        _spawnCandidates.Add(candidate.Id);
                    }
                }
            }

            if (_spawnCandidates.Count == 0)
            {
                foreach (KeyValuePair<int, UnitLand> item in manager.NodeDict)
                {
                    if (IsGoodSpawnLand(item.Value, 0))
                    {
                        _spawnCandidates.Add(item.Key);
                    }
                }
            }

            if (_spawnCandidates.Count == 0)
            {
                return null;
            }

            int pick = _spawnCandidates[UnityEngine.Random.Range(0, _spawnCandidates.Count)];
            return manager.GetLandById(pick);
        }

        private bool IsGoodSpawnLand(UnitLand land, int excludeLandId)
        {
            if (land == null || land.Id == excludeLandId)
            {
                return false;
            }

            if (land.Disable)
            {
                return false;
            }

            if (land.LandType == LandType.Hospital)
            {
                return false;
            }

            return !_occupiedLands.Contains(land.Id);
        }

        private void CollectOccupiedLands(BattleLogic battle)
        {
            _occupiedLands.Clear();
            if (battle.PlayerDatas == null)
            {
                return;
            }

            for (int i = 0; i < battle.PlayerDatas.Count; i++)
            {
                BattlePlayerData data = battle.PlayerDatas[i];
                if (data == null || data.CharacterInst == null || data.CharacterInst.standLand == null)
                {
                    continue;
                }

                _occupiedLands.Add(data.CharacterInst.standLand.Id);
            }
        }

        private void AddUntargetableBuff(BattlePlayerData data)
        {
            if (_buffAdded || data == null || data.buffContainer == null)
            {
                return;
            }

            _buffAdded = true;

            try
            {
                party.model.Buff buff = new party.model.Buff();
                buff.UniqueId = UntargetableBuffUid;
                buff.BuffId = UntargetableBuffId;
                // GetShowBuffs 只画 Progress 非 0 的图标（或者表里配了「0 层也显示」）。
                buff.Progress = 1;
                data.buffContainer.InsertBuff(buff).Forget();

                // 属性面板与战斗信息面板都挂在 BuffLogic.buff 信号上，手动敲一下才会重画图标。
                SimpleSingletonProvider<GameLogicManager>.inst.buff.buff.Dispatch();

                if (!_diagBuff)
                {
                    _diagBuff = true;
                    _log("已给艾米单位挂上「无法被选中」状态图标");
                }
            }
            catch (Exception ex)
            {
                _log("[WARN] 加状态图标失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 开走一趟：先随机拼一条相邻地块的路径，再交给官方的 CharacterMove.ExecuteMove 一格一格走过去。
        /// _End 传 false、canStep 留 1，官方收尾分支就不会画方向箭头、不会闪地块，也不会调 StopMove
        /// （StopMove 会拿假的 player id 去做对局属性结算）。
        /// </summary>
        private async void BeginTurn(BattleLogic battle)
        {
            Character character = _unit == null ? null : _unit.CharacterInst;
            if (character == null)
            {
                _nextWalkAt = Time.realtimeSinceStartup + 1f;
                return;
            }

            int tiles = RollSteps();
            Queue<int> path = BuildPath(battle, character, tiles);
            if (path == null || path.Count == 0)
            {
                // 四周都走不了（地图边角/单格区域），过两秒再试。
                _nextWalkAt = Time.realtimeSinceStartup + 2f;
                return;
            }

            _walking = true;
            try
            {
                // canStep 是官方「这回合还能走几步」的计数，每走一格减一；留 1 就不会触发 canStep==0 的收尾。
                character.ResetStep(path.Count + 1);

                CharacterMove move = MoveOf(character);
                if (move == null)
                {
                    TeleportAlong(battle, character, path);
                }
                else
                {
                    await move.ExecuteMove(path, false);
                }

                SyncAfterWalk(battle, character);
            }
            catch (Exception ex)
            {
                _log("[WARN] 场上单位走路：" + ex.GetType().Name + ":" + ex.Message);
                SyncAfterWalk(battle, character);
            }
            finally
            {
                _walking = false;
                _nextWalkAt = Time.realtimeSinceStartup + RollInterval();
            }
        }

        /// <summary>
        /// 从当前地块随机拼一条最多 tiles 格的相连路径。每步都避开来路、Disable、医院和别人站着的格子，
        /// 没得选就提前收工，宁可少走几格也别穿模。
        /// </summary>
        private Queue<int> BuildPath(BattleLogic battle, Character character, int tiles)
        {
            UnitLand current = character.standLand;
            LandManager manager = HasLandManager() ? SimpleSingletonProvider<LandManager>.inst : null;
            if (current == null || manager == null)
            {
                return null;
            }

            CollectOccupiedLands(battle);

            Queue<int> path = new Queue<int>();
            int backId = character.fromLandId;
            for (int step = 0; step < tiles; step++)
            {
                UnitLand next = PickNextLand(manager, current, backId);
                if (next == null)
                {
                    break;
                }

                path.Enqueue(next.Id);
                backId = current.Id;
                current = next;
            }

            return path;
        }

        /// <summary>按官方 CanSelectedLandId（排除来路）取候选，再排除走不了/不想踩的地块。</summary>
        private UnitLand PickNextLand(LandManager manager, UnitLand from, int backId)
        {
            List<int> options = from.CanSelectedLandId(backId);
            _candidates.Clear();

            for (int i = 0; i < options.Count; i++)
            {
                UnitLand land = manager.GetLandById(options[i]);
                if (land == null || land.Id == from.Id || land.Disable || land.LandType == LandType.Hospital)
                {
                    continue;
                }

                if (_occupiedLands.Contains(land.Id))
                {
                    continue;
                }

                _candidates.Add(land.Id);
            }

            // 全被别人占着时退一步：允许踩有人站的地块，官方也是靠 DeployPlayers 错开站位。
            if (_candidates.Count == 0)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    UnitLand land = manager.GetLandById(options[i]);
                    if (land != null && land.Id != from.Id && !land.Disable && land.LandType != LandType.Hospital)
                    {
                        _candidates.Add(land.Id);
                    }
                }
            }

            if (_candidates.Count == 0)
            {
                return null;
            }

            return manager.GetLandById(_candidates[UnityEngine.Random.Range(0, _candidates.Count)]);
        }

        /// <summary>走完一条路径后，把本地单位的数据对齐到官方算出来的落点。</summary>
        private void SyncAfterWalk(BattleLogic battle, Character character)
        {
            UnitLand land = character.standLand;
            if (land == null || _unitPlayer == null)
            {
                return;
            }

            if (_unit != null && _unit.player != null)
            {
                _unit.player.NodeId = land.Id;
            }

            if (_unitPlayer.Hero != null)
            {
                _unitPlayer.Hero.NodeId = land.Id;
            }

            try
            {
                battle.signal.minimapMove.Dispatch(UnitPlayerId, land.Id);
                battle.DeployPlayers(character, false);
            }
            catch
            {
                // 小地图或站位微调不在都无所谓，位置已经由官方位移写好了。
            }
        }

        /// <summary>反射拿不到 CharacterMove 时的兜底：直接把单位放到路径终点。</summary>
        private void TeleportAlong(BattleLogic battle, Character character, Queue<int> path)
        {
            LandManager manager = HasLandManager() ? SimpleSingletonProvider<LandManager>.inst : null;
            if (manager == null || path.Count == 0)
            {
                return;
            }

            int last = 0;
            foreach (int landId in path)
            {
                last = landId;
            }

            UnitLand target = manager.GetLandById(last);
            if (target == null)
            {
                return;
            }

            if (character.standLand != null)
            {
                character.ResetFromLandId(character.standLand.Id);
            }

            character.ResetStandLand(target);
            character.transform.position = new Vector3(target.transform.position.x, battle.mapCharacterOffsetHeight, target.transform.position.z);
        }

        private static FieldInfo _moveField;
        private static bool _moveFieldLooked;

        /// <summary>Character.move 是私有字段（Character.cs:49），只能反射拿；拿不到就走兜底瞬移。</summary>
        private static CharacterMove MoveOf(Character character)
        {
            try
            {
                if (!_moveFieldLooked)
                {
                    _moveFieldLooked = true;
                    _moveField = typeof(Character).GetField("move", BindingFlags.Instance | BindingFlags.NonPublic);
                }

                return _moveField == null ? null : _moveField.GetValue(character) as CharacterMove;
            }
            catch
            {
                return null;
            }
        }

        private static bool HasLandManager()
        {
            try
            {
                return SimpleSingletonProvider<LandManager>.hasInstance;
            }
            catch
            {
                return false;
            }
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

                if (!InBattleScene())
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
                return true;
            }
        }
    }
}