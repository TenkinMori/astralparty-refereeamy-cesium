using Google.Protobuf.Collections;

namespace RefereeAmy
{
    /// <summary>
    /// 一次「角色受到伤害」事件的上下文，字段与官方 PerformTriggerLogic.CheckTakeDamageTrigger
    /// 读取的信息一一对应。
    /// </summary>
    internal sealed class HitInfo
    {
        public bool IsFight;
        public bool HasDefender;
        public CharacterType DefenderType;
        public int DefenderCharacterId;
        public int DefenderMaxHp;
        public bool DefenderAlive;
        public bool HasAttacker;
        public int AttackerCharacterId;
        public int Damage;
    }

    /// <summary>
    /// 官方解说触发条件的纯逻辑复刻（PerformTriggerLogic.cs:411-631）。
    /// 这里不碰任何游戏单例，方便离线核对：每个函数只依据 params 与事件上下文返回命中与否。
    ///
    /// 参数语义（与 Perform.bin 一致）：
    ///   TakeDamage : [0]是否战斗命中(1=只战斗 2=只非战斗) [1]受击方类型(1=仅英雄 2=仅怪物)
    ///                [2]受击方 characterId [3]伤害下限 [4]伤害上限 [5]存活(1=仅已死 2=仅存活)
    ///                [6]按 maxHP 的千分比阈值 [7]攻击方 characterId
    ///   MovePoints : [0]最小点数 [1]最大点数 [2]characterId
    ///   StarUp     : [0]星数(必须严格相等) [1]characterId
    ///   MonsterShow: [0]怪物 id
    /// </summary>
    internal static class RefereeRules
    {
        /// <summary>与官方 TryGetPerformTriggerParam 一致：越界返回默认值。</summary>
        public static int Param(PerformTriggerConfigure trigger, int index, int defaultValue)
        {
            if (trigger == null)
            {
                return defaultValue;
            }
            RepeatedField<int> list = trigger.PerformTriggerParams;
            if (list == null || index < 0 || index >= list.Count)
            {
                return defaultValue;
            }
            return list[index];
        }

        /// <summary>与官方一致：ApplyProbability 大于等于 1000 视为必定触发。</summary>
        private static bool Roll(PerformTriggerConfigure trigger, int roll)
        {
            if (trigger == null)
            {
                return false;
            }
            if (trigger.ApplyProbability >= 1000)
            {
                return true;
            }
            return trigger.ApplyProbability >= roll;
        }

        public static bool MatchTakeDamage(PerformTriggerConfigure trigger, HitInfo hit, int roll)
        {
            if (trigger == null || hit == null)
            {
                return false;
            }

            int isFightFilter = Param(trigger, 0, 0);
            int defenderTypeFilter = Param(trigger, 1, 0);
            int defenderCharacterId = Param(trigger, 2, 0);
            int damageMin = Param(trigger, 3, -1);
            int damageMax = Param(trigger, 4, -1);
            int aliveFilter = Param(trigger, 5, 0);
            int maxHpPerMille = Param(trigger, 6, 0);
            int attackerCharacterId = Param(trigger, 7, 0);

            if (isFightFilter != 0)
            {
                if (isFightFilter == 1 && !hit.IsFight)
                {
                    return false;
                }
                if (isFightFilter == 2 && hit.IsFight)
                {
                    return false;
                }
            }

            if (defenderCharacterId != 0)
            {
                if (!hit.HasDefender || defenderCharacterId != hit.DefenderCharacterId)
                {
                    return false;
                }
            }

            if (attackerCharacterId != 0 && (!hit.HasAttacker || attackerCharacterId != hit.AttackerCharacterId))
            {
                return false;
            }

            if (aliveFilter != 0)
            {
                if (aliveFilter == 1 && hit.DefenderAlive)
                {
                    return false;
                }
                if (aliveFilter == 2 && !hit.DefenderAlive)
                {
                    return false;
                }
            }

            if (defenderTypeFilter != 0)
            {
                if (!hit.HasDefender)
                {
                    return false;
                }
                if (hit.DefenderType == CharacterType.Monster && defenderTypeFilter == 1)
                {
                    return false;
                }
                if (hit.DefenderType == CharacterType.Hero && defenderTypeFilter == 2)
                {
                    return false;
                }
            }

            if (damageMin >= 0 && hit.Damage < damageMin)
            {
                return false;
            }
            if (damageMax >= 0 && hit.Damage > damageMax)
            {
                return false;
            }

            if (maxHpPerMille > 0)
            {
                if (!hit.HasDefender)
                {
                    return false;
                }
                float threshold = (float)hit.DefenderMaxHp * ((float)maxHpPerMille / 1000f);
                if ((float)hit.Damage < threshold)
                {
                    return false;
                }
            }

            return Roll(trigger, roll);
        }

        public static bool MatchMovePoints(PerformTriggerConfigure trigger, bool hasPlayer, int playerCharacterId, int movePoint, int roll)
        {
            if (trigger == null)
            {
                return false;
            }

            int min = Param(trigger, 0, -1);
            int max = Param(trigger, 1, -1);
            int characterId = Param(trigger, 2, 0);

            if (min != -1 && movePoint < min)
            {
                return false;
            }
            if (max != -1 && movePoint > max)
            {
                return false;
            }
            if (characterId != 0)
            {
                if (!hasPlayer || characterId != playerCharacterId)
                {
                    return false;
                }
            }
            return Roll(trigger, roll);
        }

        /// <param name="anyStar">
        /// 放宽星级匹配。官方只有 T108/T208 两条升星触发，参数都写死「星级正好 3」，
        /// 于是 1 星、2 星升星时整个游戏一句升星台词都没有。打开后只要星级非 0 就算命中，
        /// 由调用方在同一优先级档位里随机挑一条。
        /// </param>
        public static bool MatchStarUp(PerformTriggerConfigure trigger, bool hasPlayer, int playerCharacterId, int starLevel, int roll, bool anyStar = false)
        {
            if (trigger == null)
            {
                return false;
            }

            int star = Param(trigger, 0, 0);
            int characterId = Param(trigger, 1, 0);

            if (characterId != 0)
            {
                if (!hasPlayer || characterId != playerCharacterId)
                {
                    return false;
                }
            }
            // 官方：星数为 0 属于配置错误，直接判定不命中。
            if (star == 0)
            {
                return false;
            }
            if (!anyStar && star != starLevel)
            {
                // anyStar 打开时忽略「正好几星」，让 1 星、2 星升星也能说话。
                return false;
            }
            return Roll(trigger, roll);
        }

        public static bool MatchMonsterShow(PerformTriggerConfigure trigger, int monsterConfigId, int roll)
        {
            if (trigger == null)
            {
                return false;
            }

            int monsterId = Param(trigger, 0, 0);
            if (monsterId == 0 || monsterId != monsterConfigId)
            {
                return false;
            }
            return Roll(trigger, roll);
        }
    }
}
