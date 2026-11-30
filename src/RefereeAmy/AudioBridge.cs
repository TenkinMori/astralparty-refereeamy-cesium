using System;
using System.Reflection;
using FairyGUI;
using UI;
using UnityEngine;

namespace RefereeAmy
{
    /// <summary>
    /// 官方 AudioManager 与 GameSettings 这两个类型不在我们引用的程序集元数据里
    /// （编译期找不到类型），但它们确实存在于游戏运行时程序集，
    /// 所以这里用反射调用 AudioManager.SendEvent 直接拿到 Wwise 的 PostEvent 返回值。
    /// 返回 0 就说明没放出去：可能是 Audio 表里没有、可能是被天使模式屏蔽、也可能 Wwise 拒绝。
    /// </summary>
    internal static class AudioBridge
    {
        private const BindingFlags StaticPublic = BindingFlags.Static | BindingFlags.Public;
        private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags InstancePublic = BindingFlags.Instance | BindingFlags.Public;

        private static bool _audioManagerLooked;
        private static Type _audioManagerType;
        private static PropertyInfo _instProperty;
        private static PropertyInfo _hasInstanceProperty;
        private static MethodInfo _sendEventMethod;

        private static bool _settingsLooked;
        private static FieldInfo _angelModeField;

        /// <summary>当前是否开着「天使模式」。开着时官方会屏蔽所有 IsBlock 的音频事件。</summary>
        public static bool IsAngelMode()
        {
            try
            {
                if (!_settingsLooked)
                {
                    _settingsLooked = true;
                    Type type = FindType("GameSettings");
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
        /// 播一条 UI 音频事件，返回 Wwise 的 playingId。0 表示没播出去。
        /// 取不到 AudioManager 时退回 Stage.PlayOneShotSound（返回 0，看不到结果）。
        /// </summary>
        public static uint Play(int audioId, GameObject attached)
        {
            try
            {
                EnsureAudioManager();
                if (_audioManagerType == null)
                {
                    return 0u;
                }

                object instance = GetInstance();
                if (instance == null)
                {
                    Stage.inst?.PlayOneShotSound(audioId);
                    return 0u;
                }

                object result = _sendEventMethod.Invoke(instance, new object[] { audioId, attached });
                return result is uint ? (uint)result : 0u;
            }
            catch
            {
                return 0u;
            }
        }

        private static object GetInstance()
        {
            if (_instProperty == null)
            {
                return null;
            }

            if (_hasInstanceProperty != null)
            {
                object has = _hasInstanceProperty.GetValue(null);
                if (has is bool && !(bool)has)
                {
                    return null;
                }
            }

            return _instProperty.GetValue(null);
        }

        private static void EnsureAudioManager()
        {
            if (_audioManagerLooked)
            {
                return;
            }

            _audioManagerLooked = true;
            _audioManagerType = FindType("AudioManager");
            if (_audioManagerType == null)
            {
                return;
            }

            // inst / hasInstance 定义在泛型基类 SimpleSingletonProvider<T> 上。
            Type baseType = _audioManagerType.BaseType;
            while (baseType != null && _instProperty == null)
            {
                _instProperty = baseType.GetProperty("inst", StaticPublic | StaticAny);
                if (_instProperty == null)
                {
                    baseType = baseType.BaseType;
                }
            }

            baseType = _audioManagerType.BaseType;
            while (baseType != null && _hasInstanceProperty == null)
            {
                _hasInstanceProperty = baseType.GetProperty("hasInstance", StaticPublic | StaticAny);
                if (_hasInstanceProperty == null)
                {
                    baseType = baseType.BaseType;
                }
            }

            _sendEventMethod = _audioManagerType.GetMethod(
                "SendEvent",
                InstancePublic,
                null,
                new[] { typeof(int), typeof(GameObject) },
                null);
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
                bool angel = IsAngelMode();
                sb.Append("angelMode=").Append(angel);

                var audio = StaticConfigure.Audio;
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
                    if (StaticConfigure.Audio == null || StaticConfigure.Audio.EventDict == null
                        || !StaticConfigure.Audio.EventDict.TryGetValue(id, out cfg) || cfg == null)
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

        private static Type FindType(string name)
        {
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly assembly = assemblies[i];
                    Type found = null;
                    try
                    {
                        found = assembly.GetType(name, false);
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
                // 忽略：反射查不到就退回 Stage.PlayOneShotSound。
            }

            return null;
        }
    }
}
