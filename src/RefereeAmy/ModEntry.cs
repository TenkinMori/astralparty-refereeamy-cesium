using System;
using CesiumLoader.SDK.Configuration;
using CesiumLoader.SDK.Mods;

namespace RefereeAmy
{
    public static class ModEntry
    {
        public static void Main()
        {
            ModBase.Run(new RefereeAmyController());
        }
    }

    public sealed class RefereeAmyController : ModBase
    {
        internal const int DefaultIntervalMs = 4000;
        internal const int MinIntervalMs = 500;
        internal const int MaxIntervalMs = 60000;

        internal const int DefaultDurationMs = 4200;
        internal const int MinDurationMs = 800;
        internal const int MaxDurationMs = 20000;

        internal const int DefaultWalkTiles = 10;
        internal const int MinWalkTiles = 1;
        internal const int MaxWalkTiles = 50;

        private bool _enabled = true;
        private bool _openerEnabled = true;
        private bool _bossAsAmy = true;
        private bool _starUpAnyStar = true;
        private bool _voiceEnabled = true;
        private int _intervalMs = DefaultIntervalMs;
        private int _durationMs = DefaultDurationMs;
        private bool _addUnit = true;
        private int _walkTiles = DefaultWalkTiles;

        private RefereeAmyCommentator _commentator;
        private RefereeAmyUnit _unit;

        public override string Name
        {
            get { return "裁判艾米解说"; }
        }

        public override string Version
        {
            get { return "1.1.0"; }
        }

        public override string Author
        {
            get { return "TenkinMori"; }
        }

        public override string Description
        {
            get { return "让裁判艾米在所有地图都能解说，并可让它在场上自己走动。"; }
        }

        public override void OnInitialize()
        {
            ReadConfig(true);
            Log.Info("已加载，解说=" + (_enabled ? "开" : "关") + "，间隔 " + _intervalMs + "ms，场上单位=" + (_addUnit ? "开" : "关"));
        }

        public override void OnConfigChanged()
        {
            ReadConfig(false);
            ApplyConfig();
        }

        public override void OnUpdate()
        {
            if (_commentator == null)
            {
                _commentator = new RefereeAmyCommentator(Note);
                ApplyConfig();
            }

            if (_unit == null)
            {
                _unit = new RefereeAmyUnit(Note);
                ApplyConfig();
            }

            try
            {
                _commentator.Tick();
            }
            catch (Exception ex)
            {
                Warn("[WARN] 解说循环：" + ex.Message);
            }

            try
            {
                _unit.Tick();
            }
            catch (Exception ex)
            {
                Warn("[WARN] 场上单位循环：" + ex.Message);
            }
        }

        public override void OnUnload()
        {
            if (_commentator != null)
            {
                _commentator.Dispose();
                _commentator = null;
            }

            if (_unit != null)
            {
                _unit.Dispose();
                _unit = null;
            }
        }

        private void ApplyConfig()
        {
            if (_commentator != null)
            {
                _commentator.Enabled = _enabled;
                _commentator.OpenersEnabled = _openerEnabled;
                _commentator.BossAsAmy = _bossAsAmy;
                _commentator.StarUpAnyStar = _starUpAnyStar;
                _commentator.VoiceEnabled = _voiceEnabled;
                _commentator.IntervalMs = _intervalMs;
                _commentator.DurationMs = _durationMs;
            }

            if (_unit != null)
            {
                _unit.Enabled = _addUnit;
                _unit.WalkMinTiles = MinWalkTiles;
                _unit.WalkMaxTiles = _walkTiles;
            }
        }

        private void ReadConfig(bool firstLoad)
        {
            ModConfig cfg = Config;
            if (cfg == null)
            {
                return;
            }

            bool changed = false;
            changed |= cfg.SetDefault("enabled", true, ConfigDoc.Of(
                "启用裁判艾米解说。",
                "啟用裁判艾米解說。",
                "Enable Referee Amy commentary.",
                "レフェリーエイミーの実況を有効にします。"));
            changed |= cfg.SetDefault("intervalMs", DefaultIntervalMs, ConfigDoc.Of(
                "两条解说之间的最小间隔（毫秒），500-60000。",
                "兩條解說之間的最小間隔（毫秒），500-60000。",
                "Minimum gap between two lines in milliseconds, 500-60000.",
                "2つの実況の最小間隔（ミリ秒）、500-60000。"));
            changed |= cfg.SetDefault("durationMs", DefaultDurationMs, ConfigDoc.Of(
                "气泡停留时间（毫秒），800-20000。",
                "氣泡停留時間（毫秒），800-20000。",
                "How long the bubble stays in milliseconds, 800-20000.",
                "吹き出しの表示時間（ミリ秒）、800-20000。"));
            changed |= cfg.SetDefault("bossAsAmy", true, ConfigDoc.Of(
                "把首领(BOSS)单位当成裁判艾米来判定：打 BOSS、BOSS 出手、BOSS 倒下时播艾米那几句台词。",
                "把首領(BOSS)單位當成裁判艾米來判定。",
                "Treat boss units as Referee Amy when matching commentary triggers.",
                "ボスをレフェリーエイミーとして扱います。"));
            changed |= cfg.SetDefault("starUpAnyStar", true, ConfigDoc.Of(
                "升星不限星级：官方只给「升到 3 星」写了台词，打开后 1 星、2 星升星也会播。",
                "升星不限星級：官方只給「升到 3 星」寫了台詞，打開後 1 星、2 星升星也會播。",
                "Comment on any star-up, not just reaching 3 stars.",
                "スターアップ時に毎回実況します（公式は3スターのみ）。"));
            changed |= cfg.SetDefault("voiceEnabled", true, ConfigDoc.Of(
                "播报台词时同时播艾米的配音。",
                "播報台詞時同時播艾米的配音。",
                "Play Amy's voice line together with the bubble.",
                "吹き出しと同時にエイミーのボイスを再生します。"));
            changed |= cfg.SetDefault("openerEnabled", true, ConfigDoc.Of(
                "每局开头播一句裁判台词作开场白（官方这条触发在游戏里从不触发，关掉就少 6 句可用台词）。",
                "每局開頭播一句裁判台詞作開場白。",
                "Play one referee line at the start of each battle.",
                "各バトルの開始時にレフェリーの台詞を1つ再生します。"));

            changed |= cfg.SetDefault("addAmyUnit", true, ConfigDoc.Of(
                "在战场上添加一个裁判艾米单位，它会每回合自己走动。",
                "在戰場上添加一個裁判艾米單位，它會每回合自己走動。",
                "Spawn a Referee Amy unit on the battlefield that wanders on its own every round.",
                "戦場にレフェリーエイミーのユニットを追加し、毎ラウンド勝手に歩き回らせます。"));
            changed |= cfg.SetDefault("amyWalkTiles", DefaultWalkTiles, ConfigDoc.Of(
                "艾米每回合最多走几格（每回合在 1 到该值之间随机），1-50。",
                "艾米每回合最多走幾格（每回合在 1 到該值之間隨機），1-50。",
                "Up to how many tiles Amy walks each round (random 1 to this value), 1-50.",
                "エイミーが1ラウンドに最大何マス歩くか（1〜この値でランダム）、1-50。"));

            if (changed || firstLoad)
            {
                cfg.SaveIfDirty();
            }

            _enabled = cfg.GetBool("enabled", true);
            _openerEnabled = cfg.GetBool("openerEnabled", true);
            _bossAsAmy = cfg.GetBool("bossAsAmy", true);
            _starUpAnyStar = cfg.GetBool("starUpAnyStar", true);
            _voiceEnabled = cfg.GetBool("voiceEnabled", true);
            _intervalMs = Clamp(cfg.GetInt("intervalMs", DefaultIntervalMs), MinIntervalMs, MaxIntervalMs);
            _durationMs = Clamp(cfg.GetInt("durationMs", DefaultDurationMs), MinDurationMs, MaxDurationMs);
            _addUnit = cfg.GetBool("addAmyUnit", true);
            _walkTiles = Clamp(cfg.GetInt("amyWalkTiles", DefaultWalkTiles), MinWalkTiles, MaxWalkTiles);
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min)
            {
                return min;
            }
            if (value > max)
            {
                return max;
            }
            return value;
        }

        private void Note(string message)
        {
            Log.Info(message);
        }

        private void Warn(string message)
        {
            Log.Warn(message);
        }
    }
}