using System;
using A11yFramework;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FiveomdayA11y
{
    /// <summary>
    /// 《五天一夜》（イツカノヨル / 5omeday）读屏无障碍补丁 —— 逐作层入口（Mono / BepInEx 5）。
    ///
    /// 本文件只做四件事：
    ///   1) 注册配置（三组：朗读 / 界面（遗留导航兼容）/ 其它）；
    ///   2) 填 A11yHost 契约并自检；
    ///   3) 初始化语音后端（Tolk → NVDA → 争渡 → SAPI，由 Speech 负责探测与切换）；
    ///   4) 挂上 L3 的两块实现：GameWatcher（剧情朗读 / 选项 / 推进）与 MenuNav（标题与设置菜单键盘操作）。
    ///
    /// 界面交互形态按 docs/交互形态判定.md 的 B 类处理：本作已有鼠标/触屏式 uGUI，
    /// 但键盘无法完整走标题、设置、图库与确认框；MenuNav 只补游戏自己的输入/焦点层，
    /// 不新增「进入/退出导航模式」的元操作，不扫屏，不使用遗留 UiNav 导航模式。
    ///
    /// 所有朗读必须经 Repeat（禁止在本文件直接调用 Speech.Speak），否则重读缓冲区会漏句。
    /// </summary>
    [BepInPlugin(Guid, DisplayName, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.5omeday.a11y";
        public const string DisplayName = "五天一夜读屏无障碍补丁";
        public const string Version = "0.1.0.0";

        /// <summary>统一日志出口。L3 与 A11yHost 都指向它；BepInEx 会在行首加插件名。</summary>
        internal static ManualLogSource L;

        // ==================== 配置项 ====================
        // 组名与三作一致；「界面（遗留导航兼容）」这组是 A11yHost 契约要求的历史字段，
        // 本作不启用 UiNav，菜单键盘操作由 MenuNav 直接挂在游戏自身输入/焦点上。

        // ---- 朗读 ----
        internal static ConfigEntry<string> CfgSpeechBackend;
        internal static ConfigEntry<string> CfgCycleKey;
        internal static ConfigEntry<string> CfgRepeatKey;
        internal static ConfigEntry<bool> CfgReadUnvoiced;
        internal static ConfigEntry<bool> CfgSpeakName;
        internal static ConfigEntry<bool> CfgReadChoices;
        internal static ConfigEntry<bool> CfgChoiceHotkeys;
        internal static ConfigEntry<bool> CfgChoiceArrows;
        internal static ConfigEntry<bool> CfgReadPhone;
        internal static ConfigEntry<bool> CfgSpeakWhenUnknown;
        internal static ConfigEntry<bool> CfgAnnounceOnSkipStop;
        internal static ConfigEntry<bool> CfgAnnouncePushButton;

        // ---- 界面（遗留导航兼容）：只用于填满 A11yHost 契约，本作不读取 ----
        internal static ConfigEntry<bool> CfgMenuNav;
        internal static ConfigEntry<bool> CfgSortByPosition;
        internal static ConfigEntry<bool> CfgVisibleOnly;
        internal static ConfigEntry<bool> CfgQuitConfirm;
        internal static ConfigEntry<string> CfgQuitNames;
        internal static ConfigEntry<string> CfgExcludeNames;

        // ---- 其它 ----
        internal static ConfigEntry<bool> CfgStartupHint;
        internal static ConfigEntry<bool> CfgDiagLog;

        private Harmony _harmony;
        private bool _inited;
        private bool _readyLogged;
        private bool _gameOk;
        private bool _menuOk;
        private bool _gameTickErrorLogged;
        private bool _menuTickErrorLogged;
        private bool _updateErrorLogged;

        // 启动播报：MenuNav 在标题页的第一次播报会调用 TakeStartupHint() 拼入；
        // 若它没有调用（例如游戏刚进标题就自动切走），Plugin 在标题页约 2 秒后兜底念一次。
        private static bool _startupPending;
        private static bool _startupDone;
        private static float _startupAt;

        private void Awake()
        {
            L = Logger;
            try
            {
                Init();
            }
            catch (Exception e)
            {
                L.LogError("5omeday-a11y init failed: " + e);
            }
        }

        private void Update()
        {
            if (!_inited) return;
            try
            {
                TickStartup();
                TickHotkeys();
                // TickUiNav 里按顺序调用 MenuNav.Tick() → GameWatcher.Tick()，
                // 由 A11yHost 统一调度；每层内部各自 try/catch，避免一层异常停掉另一层。
                if (A11yHost.TickUiNav != null) A11yHost.TickUiNav();
            }
            catch (Exception e)
            {
                if (!_updateErrorLogged)
                {
                    _updateErrorLogged = true;
                    L.LogError("5omeday-a11y Update exception: " + e);
                }
            }
        }

        private void OnDestroy()
        {
            try { if (_menuOk) MenuNav.Uninstall(); } catch { }
            try { if (_gameOk) GameWatcher.Uninstall(); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
            try { Repeat.Clear(); } catch { }
            try { Speech.Shutdown(); } catch { }
            try { A11yHost.Clear(); } catch { }
            try { if (L != null) L.LogInfo("5omeday-a11y shutdown"); } catch { }
        }

        private void Init()
        {
            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }
            L.LogInfo("5omeday-a11y starting " + Version + " (unity " + Application.unityVersion + ", scene " + scene + ")");

            // 1) 日志出口最先填：后面每一步失败都要能记下来。
            A11yHost.Log = L;

            // 2) 注册配置项。
            BindConfigs();

            // 3) 填契约层。漏填不会崩，只会静默失效，所以最后必须 Validate()。
            A11yHost.CfgSpeechBackend = CfgSpeechBackend;
            A11yHost.CfgDiagLog = CfgDiagLog;
            A11yHost.CfgVisibleOnly = CfgVisibleOnly;
            A11yHost.CfgSortByPosition = CfgSortByPosition;
            A11yHost.CfgExcludeNames = CfgExcludeNames;
            A11yHost.CfgQuitConfirm = CfgQuitConfirm;
            A11yHost.CfgQuitNames = CfgQuitNames;

            // 本作没有 UiNav；不拦游戏原生推进（Enter 由 GameWatcher 在明确守卫下调用游戏自己的推进）。
            A11yHost.BlockGameAdvance = () => false;
            A11yHost.UseGlobalKeys = false;
            A11yHost.KeyInputAllowed = null;

            // 每帧入口：MenuNav 先（菜单态消费 Enter/Tab/方向/Esc），GameWatcher 后（只在非菜单态推进）。
            A11yHost.TickUiNav = () =>
            {
                if (_menuOk)
                {
                    try { MenuNav.Tick(); }
                    catch (Exception e)
                    {
                        if (!_menuTickErrorLogged)
                        {
                            _menuTickErrorLogged = true;
                            L.LogError("MenuNav.Tick exception: " + e);
                        }
                    }
                }
                if (_gameOk)
                {
                    try { GameWatcher.Tick(); }
                    catch (Exception e)
                    {
                        if (!_gameTickErrorLogged)
                        {
                            _gameTickErrorLogged = true;
                            L.LogError("GameWatcher.Tick exception: " + e);
                        }
                    }
                }
            };

            int missing = A11yHost.Validate();
            L.LogInfo("contract missing=" + missing);
            if (missing > 0)
            {
                // Validate 自己已经打过详细警告；这里保留一个稳定计数行便于验收。
                L.LogWarning("[5omeday-a11y] 契约有 " + missing + " 项没填，相关功能可能静默失效。");
            }

            // 4) 语音后端。Mono 路线在 Awake 里初始化即可；Tolk/NVDA/争渡/SAPI 的探测与失败原因
            //    都在 Speech.Init 内记录，失败不阻塞界面（此时仍可用 SAPI？不可用则只剩阅读历史）。
            try
            {
                Speech.Init(L);
            }
            catch (Exception e)
            {
                L.LogWarning("5omeday-a11y speech init exception: " + e);
            }
            try
            {
                L.LogInfo("speech backend = " + Speech.BackendName
                          + " (configured=" + CfgSpeechBackend.Value
                          + ", lastError=" + (Speech.LastError ?? "") + ")");
                if (!Speech.Ready())
                {
                    L.LogWarning("5omeday-a11y 语音后端不可用；请检查 NVDA/争渡/SAPI 或 BepInEx 日志中的 lastError。");
                }
            }
            catch (Exception e)
            {
                L.LogWarning("5omeday-a11y speech status log failed: " + e);
            }

            // 5) 静态初始化与补丁。两个 L3 共用 Plugin 的 Harmony 实例；卸载时只 UnpatchSelf 一次。
            _harmony = new Harmony(Guid);
            try
            {
                GameWatcher.Install(_harmony);
                _gameOk = true;
            }
            catch (Exception e)
            {
                L.LogError("5omeday-a11y GameWatcher install failed: " + e);
            }
            try
            {
                MenuNav.Install(_harmony);
                _menuOk = true;
            }
            catch (Exception e)
            {
                L.LogError("5omeday-a11y MenuNav install failed: " + e);
            }

            _inited = true;
            _readyLogged = true;
            L.LogInfo("5omeday-a11y ready (repeat=" + KeyText(CfgRepeatKey.Value)
                      + ", cycle=" + KeyText(CfgCycleKey.Value)
                      + ", layers=" + BuildLayerList() + ")");

            // 启动提示的开关：关闭时直接标记完成，避免每帧检查。
            if (!CfgStartupHint.Value)
            {
                _startupDone = true;
            }
        }

        private void BindConfigs()
        {
            // ---- 朗读 ----
            CfgSpeechBackend = Config.Bind("朗读", "语音后端", "自动",
                "用哪个语音后端朗读。可填：自动 / Tolk / NVDA / 争渡 / SAPI。\n" +
                "「自动」按 Tolk → NVDA → 争渡 → SAPI 选择第一个可用后端；钉死的后端不可用时不会回退。\n" +
                "运行中可用「切换语音后端热键」在可用后端之间循环切换（会写回本项）。");

            CfgCycleKey = Config.Bind("朗读", "切换语音后端热键", "Alt+Shift+F9",
                "在可用的语音后端之间循环切换，并朗读当前后端名称。\n" +
                "需要带修饰键（Alt/Ctrl/Shift）以免误触；留空则停用。\n" +
                "切换只落在探测得到可用的后端；不可用的档位会跳过并在播报里说明。");

            CfgRepeatKey = Config.Bind("朗读", "重读按键", "=",
                "重新朗读最近一句（或最近一组选项）的按键。填 KeyCode 名称，可带修饰键；留空则停用。\n" +
                "默认「=」（等号）。不要填游戏原生占用的键：Esc、Backspace、空格、回车、Ctrl、H。\n" +
                "重读键会重念最近一句台词（或最近一组选项），也用于重听当前句。\n" +
                "有配音的台词不自动朗读，只进入重读历史：按重读键可以听整句。");

            CfgReadUnvoiced = Config.Bind("朗读", "朗读无配音剧情", true,
                "朗读没有配音的旁白、独白和台词。\n" +
                "关闭后这些句子只进入重读历史，不会自动朗读；按重读键仍可听到最近一句。");

            CfgSpeakName = Config.Bind("朗读", "朗读时带上说话人", true,
                "无配音的台词如果有说话人，自动朗读时先报名字；旁白没有名字，不加前缀。\n" +
                "有配音的台词不自动朗读，也不自动报名字；整句只进入重读历史，按重读键可听（此配置仍决定重读时是否带名字前缀）。");

            CfgReadChoices = Config.Bind("朗读", "朗读选项", true,
                "出现选项时自动朗读整组选项并编号。\n" +
                "关闭后选项仍会进入重读历史（按重读键可听），只是不自动朗读；\n" +
                "用方向键移动焦点时的逐项确认仍会朗读。\n" +
                "选项的键盘选择与朗读由 GameWatcher 负责，与遗留导航模式无关。");

            CfgChoiceHotkeys = Config.Bind("朗读", "数字键选择选项", true,
                "用数字键 1–9 选择对应编号的选项。\n" +
                "本作主线选项通常是 2–3 个，数字键在选项出现期间生效；不改变游戏自己的鼠标选择。\n" +
                "与「方向键选择选项」可同时使用：数字键直接选中，方向键移动高亮后再按回车确认。");

            CfgChoiceArrows = Config.Bind("朗读", "方向键选择选项", true,
                "出现选项时，用方向键移动高亮：↑ 或 ← 上一项，↓ 或 → 下一项（循环），\n" +
                "每移动一项会朗读「第 N 项：文本。按回车确认。」，然后按回车选择当前高亮项。\n" +
                "选项刚出现时没有默认高亮；此时按回车不会替你猜选项，而是提示先用方向键或数字键。\n" +
                "数字键 1–9 仍可直接选择对应编号；关闭本项只停用方向键，不影响数字键。");

            CfgReadPhone = Config.Bind("朗读", "朗读手机消息", true,
                "朗读手机/消息框中的文字（游戏文本的 DisplayNum=1 分支）。\n" +
                "关闭后手机消息只进入重读历史，不自动朗读。");

            CfgSpeakWhenUnknown = Config.Bind("朗读", "无法判定时也朗读", true,
                "当抓不到当前行的剧本原文（例如刚读档跳进剧情）时，按屏幕上实际显示的文本朗读，而不是跳过。\n" +
                "只对没有语音的行生效；有语音的行始终只记入重读历史，不会因本项而自动朗读。");

            CfgAnnounceOnSkipStop = Config.Bind("朗读", "快进停止时补念当前句", true,
                "快进期间不自动朗读（否则会刷屏）；快进停下时把停在的当前句补念出来。");

            CfgAnnouncePushButton = Config.Bind("朗读", "朗读按钮提示", true,
                "剧情画面下方有一枚红色按钮（原版键盘为空格键）：按下会立即结束当前剧情并进入结局。\n" +
                "本项开启时，按钮可用时播报一次提示并说明它会触发什么；关闭后仍可按空格，只是不再自动提示。\n" +
                "按钮不可用（选项/菜单/结局后）不会提示。");

            // ---- 界面（遗留导航兼容）----
            // 这六项只为填满 A11yHost 契约和兼容通用配置；本作不启用 UiNav 导航模式。
            CfgMenuNav = Config.Bind("界面（遗留导航兼容）", "菜单键盘导航（遗留）", false,
                "【兼容字段】本作不启用 UiNav 通用导航模式；标题/设置/图库的键盘操作由 MenuNav 直接实现，\n" +
                "不依赖本项。保留仅为让通用配置模板可原样装载。");

            CfgSortByPosition = Config.Bind("界面（遗留导航兼容）", "按屏幕位置排序控件", true,
                "【兼容字段】本作不启用 UiNav，不读取本项。");

            CfgVisibleOnly = Config.Bind("界面（遗留导航兼容）", "只导航看得见的控件", true,
                "【兼容字段】本作不启用 UiNav，不读取本项。");

            CfgQuitConfirm = Config.Bind("界面（遗留导航兼容）", "退出前二次确认", true,
                "【兼容字段】本作不启用 UiNav，不读取本项。游戏的退出确认框由 MenuNav 按游戏自身确认流程处理。");

            CfgQuitNames = Config.Bind("界面（遗留导航兼容）", "退出确认对象名", "",
                "【兼容字段】本作不启用 UiNav，不读取本项。");

            CfgExcludeNames = Config.Bind("界面（遗留导航兼容）", "排除的对象名", "",
                "【兼容字段】本作不启用 UiNav，不读取本项。");

            // ---- 其它 ----
            CfgStartupHint = Config.Bind("其它", "启动时播报", true,
                "首次进入标题画面时，朗读一句「无障碍补丁已加载」并提示重读键、切换后端热键与当前后端，\n" +
                "用来确认读屏通路是通的。");

            CfgDiagLog = Config.Bind("其它", "界面诊断日志", false,
                "把朗读判定过程（行类型、有配音判断、清洗后的文本等）写入 LogOutput.log。\n" +
                "排查完请关掉，否则日志会变大。\n" +
                "注意：日志含台词原文，请勿公开（见 README 的 IP 说明）。");
        }

        /// <summary>重读 / 切换语音后端热键。两者都不能替代游戏自身的按键，也都不新增“模式”。</summary>
        private void TickHotkeys()
        {
            try
            {
                if (!string.IsNullOrEmpty(CfgRepeatKey.Value) && Hotkey.Down(CfgRepeatKey.Value))
                {
                    string before = Repeat.Current ?? "";
                    bool ok = Repeat.Again();
                    A11yHost.Diag("[重读] 键=" + KeyText(CfgRepeatKey.Value) + " ok=" + (ok ? "1" : "0")
                                  + " text=[" + before + "]");
                }
            }
            catch (Exception e)
            {
                try { L.LogWarning("5omeday-a11y repeat hotkey failed: " + e.Message); } catch { }
            }

            try
            {
                if (!string.IsNullOrEmpty(CfgCycleKey.Value) && Hotkey.Down(CfgCycleKey.Value))
                {
                    string announce = Speech.CycleAvailable();
                    if (!string.IsNullOrEmpty(announce)) Repeat.Say(announce, true);
                    L.LogInfo("speech backend -> " + Speech.BackendName
                              + " (configured=" + CfgSpeechBackend.Value
                              + ", lastError=" + (Speech.LastError ?? "") + ")");
                }
            }
            catch (Exception e)
            {
                try { L.LogWarning("5omeday-a11y backend cycle failed: " + e.Message); } catch { }
            }
        }

        /// <summary>标题页启动提示的兜底：菜单层没消费时，进入标题约 2 秒后念一次。</summary>
        private static void TickStartup()
        {
            if (_startupDone) return;
            if (CfgStartupHint == null || !CfgStartupHint.Value)
            {
                _startupDone = true;
                return;
            }

            string scene = "";
            try { scene = SceneManager.GetActiveScene().name; } catch { }

            if (scene != "Home")
            {
                // 还没到标题，或玩家已经离开标题：不再等待，避免在剧情里突然插播。
                if (_startupPending)
                {
                    _startupPending = false;
                    _startupDone = true;
                }
                return;
            }

            if (!_startupPending)
            {
                if (!Speech.Ready()) return;
                _startupPending = true;
                _startupAt = Time.unscaledTime;
            }

            if (Time.unscaledTime - _startupAt >= 2f)
            {
                string msg = TakeStartupHint();
                if (!string.IsNullOrEmpty(msg)) Repeat.Say(msg, true);
                _startupDone = true;
            }
        }

        /// <summary>
        /// 供 MenuNav 在标题页第一次播报时拼入启动提示；返回空串表示没有要播的内容。
        /// 只消费一次。MenuNav 即使早于第一帧调用也能拿到（不要求 _startupPending 已置位）。
        /// </summary>
        internal static string TakeStartupHint()
        {
            try
            {
                if (_startupDone) return "";
                if (CfgStartupHint == null || !CfgStartupHint.Value) return "";
                if (SceneManager.GetActiveScene().name != "Home") return "";

                _startupPending = false;
                _startupDone = true;
                return BuildStartupMessage();
            }
            catch
            {
                return "";
            }
        }

        private static string BuildStartupMessage()
        {
            string r = KeyText(CfgRepeatKey != null ? CfgRepeatKey.Value : "");
            string c = KeyText(CfgCycleKey != null ? CfgCycleKey.Value : "");
            string backend = "未知";
            try { backend = Speech.BackendName; } catch { }
            return "五天一夜无障碍补丁已加载。重读按 " + r + "，切换语音后端按 " + c
                   + "，当前语音后端 " + backend + "。";
        }

        private static string KeyText(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return "未设置";
            string t = spec.Trim();
            return t.Length == 0 ? "未设置" : t;
        }

        private string BuildLayerList()
        {
            if (_gameOk && _menuOk) return "game,menu";
            if (_gameOk) return "game";
            if (_menuOk) return "menu";
            return "none";
        }
    }
}
