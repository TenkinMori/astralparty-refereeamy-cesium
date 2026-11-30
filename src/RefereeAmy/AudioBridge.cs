using System;
using System.Collections;
using System.Reflection;
using Cysharp.Threading.Tasks;
using FairyGUI;
using Tools;
using UI;
using UnityEngine;

namespace RefereeAmy
{
    /// <summary>
    /// 语音出口。之前这里用反射找 AudioManager，但游戏的类型是 Core.AudioManager（带命名空间），
    /// 用 "AudioManager" 查类型永远查不到，于是 Play 每次都直接返回 0 —— 从头到尾没真正发出过一次 PostEvent，
    /// 这就是「艾米没声音」的真正原因。现在直接调用 Core.AudioManager.inst.SendEvent（public 方法，编译期可见）。
    ///
    /// 返回 0 依然可能没放出去：Audio 表里没有该事件、天使模式屏蔽、或者 Wwise 里没有这个事件（bank 没装）。
    /// </summary>
    internal static class AudioBridge
    {
        private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>1061 的语音表 id（VoiceDict 里怪物 1061 用的那条，SoundBank=1001061001 / Monster_1061）。</summary>
        private const int AmyVoiceId = 1001061001;

        private static bool _settingsLooked;
        private static FieldInfo _angelModeField;
        private static FieldInfo _cachedBanksField;

        /// <summary>AudioManager 是否已经创建（游戏自己的 UI 音效一直在用，进战斗时必然为 true）。</summary>
        public static bool HasAudioManager
        {
            get
            {
                try
                {
                    return SimpleSingletonProvider<Core.AudioManager>.hasInstance;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>当前是否开着「天使模式」。开着时官方会屏蔽所有 IsBlock 的音频事件。</summary>
        public static bool IsAngelMode()
        {
            try
            {
                if (!_settingsLooked)
                {
                    _settingsLooked = true;
                    Type type = FindType("GameSettings") ?? FindType("Core.GameSettings");
                    if (type != null)
                    {
                        _angelModeField = type.GetField("angelMode", StaticAny);
                    }
                }

                if (_angelModeField == null)
                {
                    return false;
                }

                object value = _angelModeField.GetValue(null);
                return value is bool && (bool)value;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 播一条音频事件，返回 Wwise 的 playingId。0 表示没播出去。
        /// AudioManager 还没创建时退回 Stage.PlayOneShotSound（官方也是走这条回调，只是拿不到结果）。
        /// </summary>
        public static uint Play(int audioId, GameObject attached)
        {
            try
            {
                if (audioId == 0)
                {
                    return 0u;
                }

                GameObject target = attached;
                if (target == null && Stage.inst != null)
                {
                    target = Stage.inst.gameObject;
                }

                if (!HasAudioManager)
                {
                    Stage.inst?.PlayOneShotSound(audioId);
                    return 0u;
                }

                // 官方角色语音最终也是 SendEvent(eventID, Stage.inst.gameObject)，这里走同一条路。
                return SimpleSingletonProvider<Core.AudioManager>.inst.SendEvent(audioId, target);
            }
            catch (Exception ex)
            {
                try
                {
                    UnityEngine.Debug.LogError("[RefereeAmy] 播放语音失败 " + audioId + "：" + ex.GetType().Name + ":" + ex.Message);
                }
                catch
                {
                    // 日志失败就算了。
                }

                return 0u;
            }
        }

        /// <summary>
        /// 一次性自检：把 Audio 表、trigger 的 Audio 字段、angelMode 和 PostEvent 返回值全部摊开。
        /// 排查「没声音」时看这一段就够。
        /// </summary>
        public static string Probe()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                sb.Append("angelMode=").Append(IsAngelMode());
                sb.Append(" · AudioManager=").Append(HasAudioManager ? "就绪" : "未创建");

                AudioConfigure audio = StaticConfigure.Audio;
                sb.Append(" · Audio.EventDict=").Append(audio == null || audio.EventDict == null ? -1 : audio.EventDict.Count);

                PerformTriggerConfigure t107 = 107.GetPerformTriggerConfigure();
                if (t107 == null)
                {
                    sb.Append(" · trigger107=缺失");
                }
                else
                {
                    sb.Append(" · trigger107.Audio=[").Append(t107.Audio == null ? "null" : t107.Audio.Count.ToString()).Append("]");
                    if (t107.Audio != null)
                    {
                        foreach (var kv in t107.Audio)
                        {
                            sb.Append(" ").Append(kv.Key).Append(":").Append(kv.Value).Append("ms");
                        }
                    }
                }

                for (int id = 10610801; id <= 10610818; id++)
                {
                    AudioEventConfigure cfg;
                    if (audio == null || audio.EventDict == null
                        || !audio.EventDict.TryGetValue(id, out cfg) || cfg == null)
                    {
                        sb.Append(" | ").Append(id).Append("=缺");
                        continue;
                    }

                    sb.Append(" | ").Append(id).Append(":").Append(cfg.EventName)
                      .Append(" wwise=").Append(cfg.EventID)
                      .Append(" block=").Append(cfg.IsBlock);
                }

                if (Stage.inst != null)
                {
                    uint pid = Play(10610801, Stage.inst.gameObject);
                    sb.Append(" | PostEvent(10610801)=").Append(pid).Append(pid == 0u ? "(没播出去)" : "(已送出)");
                }
            }
            catch (Exception ex)
            {
                sb.Append(" · 自检异常:").Append(ex.GetType().Name).Append(":").Append(ex.Message);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 显式把艾米的语音 bank 装上，并把 AudioManager 内部的 bank 缓存状态摊出来。
        /// 官方只在 CharacterAssetManager.LoadCharacter 里顺带 LoadHeroVoiceBank(roleId, standingPainting.Voice)，
        /// 而那条路只有 standingPainting.Voice 非 0 时才真的去装 bank；拿不到就退回写死的 1001061001。
        /// </summary>
        public static async UniTask<string> EnsureAmyVoiceBankAsync(int roleId, int voiceConfigId)
        {
            var sb = new System.Text.StringBuilder();
            int voiceId = voiceConfigId != 0 ? voiceConfigId : AmyVoiceId;
            sb.Append("standingPainting.Voice=").Append(voiceConfigId).Append(" -> voiceId=").Append(voiceId);

            try
            {
                CharacterVoiceConfigure voiceConfigure = voiceId.GetVoiceConfigure();
                sb.Append(" bank=").Append(voiceConfigure == null ? 0 : voiceConfigure.SoundBank);

                if (!SimpleSingletonProvider<Core.CharacterAssetManager>.hasInstance)
                {
                    sb.Append(" · CharacterAssetManager 未就绪，跳过预载");
                }
                else
                {
                    await SimpleSingletonProvider<Core.CharacterAssetManager>.inst.LoadHeroVoiceBank(roleId, voiceId);
                    sb.Append(" · LoadHeroVoiceBank 已返回");
                }
            }
            catch (Exception ex)
            {
                sb.Append(" · LoadHeroVoiceBank 异常:").Append(ex.GetType().Name).Append(':').Append(ex.Message);
            }

            sb.Append(" · ").Append(DumpBanks());
            return sb.ToString();
        }

        /// <summary>把 AudioManager._cachedWwiseBank 里每个 bank 的 LoadKey / IsWwiseLoaded 摊出来。</summary>
        public static string DumpBanks()
        {
            try
            {
                if (!HasAudioManager)
                {
                    return "AudioManager 未创建";
                }

                object instance = SimpleSingletonProvider<Core.AudioManager>.inst;
                if (instance == null)
                {
                    return "AudioManager 实例为空";
                }

                if (_cachedBanksField == null)
                {
                    _cachedBanksField = typeof(Core.AudioManager).GetField("_cachedWwiseBank", InstanceAny);
                }

                IDictionary dict = _cachedBanksField == null ? null : _cachedBanksField.GetValue(instance) as IDictionary;
                if (dict == null)
                {
                    return "_cachedWwiseBank 读不到";
                }

                var sb = new System.Text.StringBuilder();
                sb.Append("bank 缓存 ").Append(dict.Count).Append(" 条");
                foreach (DictionaryEntry item in dict)
                {
                    object entry = item.Value;
                    Type entryType = entry == null ? null : entry.GetType();
                    object loaded = null;
                    if (entryType != null)
                    {
                        FieldInfo loadedField = entryType.GetField("IsWwiseLoaded", InstanceAny);
                        loaded = loadedField == null ? null : loadedField.GetValue(entry);
                    }

                    sb.Append(" [").Append(item.Key).Append(" loaded=").Append(loaded).Append("]");
                }

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "读 bank 缓存异常:" + ex.GetType().Name + ":" + ex.Message;
            }
        }

        private static Type FindType(string name)
        {
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Type found = null;
                    try
                    {
                        found = assemblies[i].GetType(name, false);
                    }
                    catch
                    {
                        found = null;
                    }

                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            catch
            {
                // 反射查不到就当作没开天使模式。
            }

            return null;
        }
    }
}
