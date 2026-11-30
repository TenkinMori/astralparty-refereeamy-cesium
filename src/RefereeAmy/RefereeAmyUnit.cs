using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Core.Unit;
using GameLogic;
using Tools;
using UnityEngine;

namespace RefereeAmy
{
    /// <summary>
    /// 在本地往战场上塞一个真正的裁判艾米（怪物 1061），让它每回合自己乱走 1-10 格。
    ///
    /// 官方那条路是 BattleLogic.InstantiateMonster，但它会抢镜头播「怪物登场」演出，
    /// 所以这里自己走一遍：RoomInfo.TryAddMonster 注册（不注册会被 BattleLogic 的孤儿清理干掉），
    /// 再 new BattlePlayerData + InitCharacter。角色资源要先用 CharacterAssetManager.LoadCharacter 载入，
    /// 否则 InstantiateCharacter 找不到动画控制器；顺带这条路会把 1061 的语音 bank 也载进来。
    ///
    /// 移动不走 CharacterMove：那套私有的 Move 会画方向箭头、闪地块、抢镜头。
    /// 这里自己插值 transform.position，走完再按官方语义收尾（ResetStandLand / minimapMove / DeployPlayers）。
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

        private int _lastRound = -1;
        private int _stepsLeft;
        private float _nextStepAt;
        private float _nextSpawnTryAt;
        private float _nextSyncAt;
        private bool _spawning;
        private bool _buffAdded;

        // 当前这一格的位移进度。
        private bool _moving;
        private float _moveStartAt;
        private float _moveDuration;
        private Vector3 _moveFrom;
        private Vector3 _moveTo;
        private UnitLand _fromLand;
        private UnitLand _toLand;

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

        /// <summary>每回合最多走几格。</summary>
        public int WalkMaxTiles { get; set; } = 10;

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

                if (_moving)
                {
                    AdvanceMove(battle);
                    return;
                }

                float now2 = Time.realtimeSinceStartup;
                KeepRegistered(battle, now2);
                TickRound(battle);

                if (_stepsLeft > 0 && now2 >= _nextStepAt)
                {
                    BeginStep(battle);
                }
            }
            catch (Exception ex)
            {
                _moving = false;
                _stepsLeft = 0;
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
            _lastRound = -1;
            _stepsLeft = 0;
            _moving = false;
            _spawning = false;
            _buffAdded = false;
            _nextStepAt = 0f;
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

        private void TickRound(BattleLogic battle)
        {
            RoomInfo room = CurrentRoom();
            int round = room == null ? 0 : room.Round;
            if (round == _lastRound)
            {
                return;
            }

            _lastRound = round;
            _stepsLeft = RollSteps();
            _nextStepAt = Time.realtimeSinceStartup;
        }

        private int RollSteps()
        {
            int min = Mathf.Max(0, WalkMinTiles);
            int max = Mathf.Max(min, WalkMaxTiles);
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
                _moving = false;
                _buffAdded = false;
                _lastRound = room.Round;
                _stepsLeft = RollSteps();
                _nextStepAt = Time.realtimeSinceStartup + 0.5f;

                battle.signal.minimapUpdate.Dispatch();
                AddUntargetableBuff(data);

                if (!_diagSpawned)
                {
                    _diagSpawned = true;
                    _log("已在场上添加裁判艾米单位，起始地块 " + land.Id + "，本回合走 " + _stepsLeft + " 格");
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
            hero.MaxHp = 9999;
            hero.Hp = 9999;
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

        private void BeginStep(BattleLogic battle)
        {
            Character character = _unit == null ? null : _unit.CharacterInst;
            if (character == null)
            {
                _stepsLeft = 0;
                return;
            }

            UnitLand from = character.standLand;
            if (from == null)
            {
                _stepsLeft = 0;
                return;
            }

            LandManager manager = HasLandManager() ? SimpleSingletonProvider<LandManager>.inst : null;
            if (manager == null)
            {
                _stepsLeft = 0;
                return;
            }

            CollectOccupiedLands(battle);

            // 先把 id 拷出来：AdjacencyLandIds 是同一个 List 反复重建，拿在手上再取别人会串。
            _candidates.Clear();
            List<int> neighbours = from.AdjacencyLandIds;
            for (int i = 0; i < neighbours.Count; i++)
            {
                _candidates.Add(neighbours[i]);
            }

            UnitLand target = null;
            int attempt = 0;
            while (attempt < _candidates.Count && target == null)
            {
                int index = UnityEngine.Random.Range(0, _candidates.Count);
                int landId = _candidates[index];
                _candidates.RemoveAt(index);
                attempt++;

                UnitLand land = manager.GetLandById(landId);
                if (land == null || land.Id == from.Id || land.Disable)
                {
                    continue;
                }

                if (land.LandType == LandType.Hospital)
                {
                    continue;
                }

                // 有人站着的格子先跳过；实在没别的可走再用。
                if (_occupiedLands.Contains(land.Id))
                {
                    continue;
                }

                target = land;
            }

            if (target == null)
            {
                // 这一格没有可走的地方（地图边角/单格区域），本回合就此打住。
                _stepsLeft = 0;
                return;
            }

            _fromLand = from;
            _toLand = target;

            float height = battle.mapCharacterOffsetHeight;
            _moveFrom = character.transform.position;
            _moveTo = new Vector3(target.transform.position.x, height, target.transform.position.z);

            Vector3 dir = _moveTo - _moveFrom;
            dir.y = 0f;

            FaceMoveDirection(character, dir);

            float speed = 1f;
            try
            {
                speed = character.movementSpeed;
            }
            catch
            {
                speed = 1f;
            }

            if (speed < 1f)
            {
                speed = 1f;
            }

            float distance = dir.magnitude;
            _moveDuration = Mathf.Clamp(distance / speed, 0.15f, 1.5f);
            _moveStartAt = Time.realtimeSinceStartup;
            _moving = true;

            character.characterAnimator.Move(true, 1f, WalkDirOf(dir));
        }

        /// <summary>照抄 CharacterMove.GetDirection 的左右翻转规则，走出门时朝向不会反。</summary>
        private static void FaceMoveDirection(Character character, Vector3 dir)
        {
            Transform target = character.characterObject;
            if (target == null)
            {
                return;
            }

            float absX = Mathf.Abs(target.localScale.x);
            if (absX <= 0.0001f)
            {
                absX = 1f;
            }

            Vector3 normalized = dir.normalized;
            float sign;
            if (Mathf.Abs(Mathf.Abs(normalized.x) - Mathf.Abs(normalized.z)) < 0.1f)
            {
                sign = normalized.x > 0f ? -1f : 1f;
            }
            else
            {
                sign = normalized.x + normalized.z > 0f ? -1f : 1f;
            }

            Vector3 scale = new Vector3(sign * absX, target.localScale.y, target.localScale.z);
            target.localScale = scale;

            if (character.CharacterEffectParent != null)
            {
                character.CharacterEffectParent.localScale = scale;
            }
        }

        /// <summary>照抄 CharacterMove.GetWalkDirection：决定播正走还是倒退走的动画。</summary>
        private static int WalkDirOf(Vector3 dir)
        {
            Vector3 normalized = dir.normalized;
            float dot = Vector2.Dot(new Vector2(1f, -1f), new Vector2(normalized.x, normalized.z));
            if (Mathf.Abs(dot) < 0.1f)
            {
                return normalized.z > 0f ? -1 : 1;
            }

            return dot >= 0f ? -1 : 1;
        }

        private void AdvanceMove(BattleLogic battle)
        {
            Character character = _unit == null ? null : _unit.CharacterInst;
            if (character == null)
            {
                _moving = false;
                _stepsLeft = 0;
                return;
            }

            float progress = _moveDuration <= 0f ? 1f : (Time.realtimeSinceStartup - _moveStartAt) / _moveDuration;
            if (progress < 1f)
            {
                character.transform.position = Vector3.Lerp(_moveFrom, _moveTo, Mathf.Clamp01(progress));
                return;
            }

            character.transform.position = _moveTo;
            FinishStep(battle, character);
        }

        private void FinishStep(BattleLogic battle, Character character)
        {
            _moving = false;

            character.characterAnimator.Move(false);
            character.ResetStandLand(_toLand);
            character.ResetFromLandId(_fromLand == null ? 0 : _fromLand.Id);

            if (_unit != null && _unit.player != null)
            {
                _unit.player.NodeId = _toLand.Id;
            }

            if (_unitPlayer != null && _unitPlayer.Hero != null)
            {
                _unitPlayer.Hero.NodeId = _toLand.Id;
            }

            try
            {
                battle.signal.minimapMove.Dispatch(UnitPlayerId, _toLand.Id);
            }
            catch
            {
                // 小地图不在就跳过，不影响移动本身。
            }

            try
            {
                // 同一格上有别人的话，官方也是靠这个错开站位。
                battle.DeployPlayers(character, false);
            }
            catch
            {
                // 站位微调失败无所谓。
            }

            _stepsLeft--;
            _nextStepAt = Time.realtimeSinceStartup + 0.1f;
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