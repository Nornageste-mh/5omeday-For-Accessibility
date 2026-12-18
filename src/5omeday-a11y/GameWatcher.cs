// GameWatcher —— 逐作层（L3）剧情绑定：台词朗读、选项播报与选择、Enter 推进、结局播报。
//
// 依据（全部实查，见 docs/游戏层.md 的补丁点表）：
//   * 台词到达：patch `UIText.DOText(CharaStatus)`（UIText.cs:3423，private void，postfix 在方法末尾
//     执行）。DOText 的入参 charaStatus 就是这句台的完整状态（Voice、DisplayNum、charaName 等），
//     且调用方在 DOText 之前已把 SpeakIndeed / NameIndeed 置成本句原文（Speak 协程，逐句）。
//     台词原文以 SpeakIndeed 为准，名字以 NameIndeed 为准；屏幕文本（_textMari/_textM/_textMessage）
//     只作“SpeakIndeed 抓不到”时的兜底。
//   * 选项到达：patch `UIText.Choice(ChoiceAsset, int)`（UIText.cs:1368，private，仅 5 处内部调用）。
//     postfix 时 isChoicing 已置 true、Button1/2/3 的 SetActive 与 _textB1..3 已按 hideMask 写好；
//     可见选项 = ButtonN.activeSelf，文本 = _textB{i}（已是本地化后的目标语言文字）。
//     可见项按 1..3 的先后重新编号 1..K（K≤3），游戏入口仍按实际序号用 PushButton1/2/3。
//   * 选项选择：调用游戏自己的 `PushButton1/2/3`（UIText.cs:1661/1731/1793，public），不手改
//     isChoicing、不伪造按钮点击。PushButtonN 内部 `if (isChoicing)` 守卫后置 isChoicing=false
//     并走原版收尾（选择音效/回调/下一句），重复调用安全。
//   * Enter 推进：patch `UIText.SendPressedThisFrame()`（UIText.cs:810，private）。原版只在
//     `IsConditionMet()`（UIText.cs:801，对白协程 `WaitUntil(IsConditionMet)` 每帧轮询）里被调用，
//     且 IsConditionMet 之后还有 `!EventSystem.current.IsPointerOverGameObject()` 指针守卫。
//     所以推进做法是“一次性门闩”：Tick 里在全部条件满足时 arm；postfix 只把紧接着的那一次
//     调用结果改成 true。IsConditionMet 其余守卫（!isOpenOption/isStart/isComplete/!isWatching/
//     clickDelayTimer>0.05）照常生效，不会飞过剧情，不碰鼠标、不改 IsConditionMet。
//   * 结局：patch `UIText.EndProcess(string Key)`（UIText.cs:2574，private）。Key 为实查的
//     End1..End13 / HiddenEnd1 / HiddenEnd2；只播报已达成的那一个（按 key 查表），不剧透其它结局。
//     HiddenEnd1/2 没有独立标题句（实查），播报“结局：HiddenEnd1/2”保留原键。
//   * 选项/人名/台词的清洗在 TextProc；按键边沿在 GameInput（统一走框架 KeyEdge，只消费一次）。
//   * 有配音的台词（charaStatus.Voice != null，与游戏是否播放语音同一判据）：永远不自动朗读，
//     只进 Repeat 历史（重读键可听整句）——平台层流水线「有配音的行只记不念」。手机/快进分支
//     本来也是只记，所以统一先判语音；不因 CfgSpeakWhenUnknown 或抓不到原文而漏成自动朗读。
//   * 选项两种输入并存：数字键 1–9 直接按可见序号选择；方向键（↑/← 上一项，↓/→ 下一项）
//     把游戏的焦点设到对应 ButtonN 并朗读该项，Enter 确认当前高亮项；无高亮时 Enter 只提示、不猜。
//   * 快进/跳过：isSkip 为 true 时只 Note 不 Say（不刷屏）；停下时若当前句是“到达时就处于快进”
//     的句子，按平台层约定补念当前句（配置 CfgAnnounceOnSkipStop，默认开）。
//   * 所有播报走 Repeat（Say/Note/Push/Drop），绝不直接 Speech.Speak；重读/重复语义由 Plugin 管。
//
// 公开入口（本模组约定）：GameWatcher.Install(Harmony)、GameWatcher.Tick()；
// 另 Uninstall()（Plugin.OnDestroy 调用）、SelectChoice(int)（备用：按可见序号选，MenuNav 现不调用）。
//
// 维护提示：本文件不写游戏目录、不改游戏资产、不直接读 Input（按键走 GameInput/KeyEdge）。
// 日志可能含台词原文（diag 开启时）：只留在本机日志，不写入仓库。

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using A11yFramework;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

namespace FiveomdayA11y
{
    internal static class GameWatcher
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // ------------------------------------------------------------------
        // 实查字段（UIText.cs 行号见 docs/游戏层.md）。一律按名字反射取，字段缺失时
        // 相关分支安全降级（读不到就当 false/空），不会让补丁整体抛异常。
        // ------------------------------------------------------------------
        private static readonly FieldInfo FSpeakIndeed = F("SpeakIndeed");
        private static readonly FieldInfo FNameIndeed = F("NameIndeed");
        private static readonly FieldInfo FIsStart = F("isStart");
        private static readonly FieldInfo FIsComplete = F("isComplete");
        private static readonly FieldInfo FIsOpenOption = F("isOpenOption");
        private static readonly FieldInfo FIsChoicing = F("isChoicing");
        private static readonly FieldInfo FIsWatching = F("isWatching");
        private static readonly FieldInfo FIsFinishGame = F("isFinishGame");
        private static readonly FieldInfo FChoiceNum = F("ChoiceNum");
        private static readonly FieldInfo FButton1 = F("Button1");
        private static readonly FieldInfo FButton2 = F("Button2");
        private static readonly FieldInfo FButton3 = F("Button3");
        private static readonly FieldInfo FTextB1 = F("_textB1");
        private static readonly FieldInfo FTextB2 = F("_textB2");
        private static readonly FieldInfo FTextB3 = F("_textB3");
        private static readonly FieldInfo FTextM = F("_textM");
        private static readonly FieldInfo FTextMari = F("_textMari");
        private static readonly FieldInfo FTextMessage = F("_textMessage");
        // Space 处刑/推进按钮（PushExecute=Space，PushButton(true)）的可用状态与提示分类。
        private static readonly FieldInfo FIsPushOK = F("isPushOK");
        private static readonly FieldInfo FIsPushWhenEndBend = F("isPushWhenEndBend");
        private static readonly FieldInfo FIsBend = F("isBend");
        private static readonly FieldInfo FHiddenEnd = F("CurrentHiddenEndNum");
        private static readonly FieldInfo FDayNum = S("DayNum");

        private static FieldInfo F(string name)
        {
            try { return typeof(UIText).GetField(name, Inst); }
            catch { return null; }
        }

        private static FieldInfo S(string name)
        {
            try { return typeof(UIText).GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); }
            catch { return null; }
        }

        // ------------------------------------------------------------------
        // 结局键 → 标题（EndKey→标题 来自结局脚本第一句；HiddenEnd 无标题）。
        // 只用于播报“刚刚达成的这个结局”；没列出的键原样报键名，不猜标题。
        // ------------------------------------------------------------------
        private static readonly Dictionary<string, string> EndingTitles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "End1", "永远的一夜" },
            { "End2", "同一片星空下" },
            { "End3", "日常" },
            { "End4", "沉睡在记忆深处的星星" },
            { "End5", "伏诛" },
            { "End6", "轻率" },
            { "End7", "懊悔" },
            { "End8", "独善" },
            { "End9", "隔阂" },
            { "End10", "怨念" },
            { "End11", "昭示离别的流星" },
            { "End12", "陨龙" },
            { "End13", "闪过黎明的流星" },
        };

        private static bool _installed;
        private static readonly HashSet<string> _warned = new HashSet<string>();

        // UIText 当前实例：postfix 里顺手记录；Tick 里兜底限频查找（0.25s 一次）。
        private static UIText _ui;
        private static float _nextFindAt;

        // Enter 推进：一次性门闩。Tick 里 arm（时间戳=frameCount），SendPressedThisFrame 的
        // postfix 消费它并把这一次 __result 改成 true。只在同一帧或下一帧有效（对白协程会
        // 在 WaitUntil 里立刻重试），过期自动作废；一次按键只 arm 一次。
        private static int _enterArmedFrame = -1;
        private static bool _pointerBlockedLogged;

        // 当前句状态
        private static string _lineName = "";
        private static string _lineText = "";
        private static string _lineFull = "";
        private static bool _lineKnown;          // 是否拿到剧本原文（SpeakIndeed 非空）
        private static bool _lineHasVoice;
        private static bool _lineIsPhone;
        private static bool _lineArrivedDuringSkip;
        private static bool _wasSkip;
        private static int _lineSeq;

        // 诊断与按钮提示状态
        private static bool _tickSeen;
        private static string _lastLegacyProbe = "";
        private static bool _pushAnnounced;
        // 按钮提示的“等台词先开口”计时（unscaledTime；<0 = 还没排期）。见 AnnouncePushButtonIfNeeded。
        private static float _pushHintAt = -1f;
        private const float PushHintDelay = 0.35f;

        // 选项状态
        private static bool _choiceActive;
        private static string _lastChoiceGroup = "";
        private static int _choiceSeq;
        // 当前用方向键/手柄高亮到的选项（实际序号 1..3；0 = 没有高亮）。Enter 只确认它，不猜默认项。
        private static int _choiceFocusActual;

        private sealed class ChoiceItem
        {
            public int Actual;   // 1..3 → PushButton1/2/3
            public string Text;  // 已清洗
        }

        private static readonly List<ChoiceItem> _lastItems = new List<ChoiceItem>();

        // ==================================================================
        // 安装 / 卸载
        // ==================================================================

        /// <summary>
        /// 安装 4 个 postfix。由 Plugin.Awake 在 Harmony 实例上调用一次。
        /// 任一目标方法缺失只警告不抛（游戏更新导致签名漂移时尽量保住其余能力）；
        /// 一个都没装上才抛，让 Plugin 判 _gameOk=false。
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (harmony == null) throw new ArgumentNullException("harmony");
            if (_installed) return;
            ResetState(_installed);
            int ok = 0;
            ok += Patch(harmony, "DOText", new[] { typeof(UIText.CharaStatus) }, nameof(DotTextPostfix));
            ok += Patch(harmony, "Choice", new[] { typeof(ChoiceAsset), typeof(int) }, nameof(ChoicePostfix));
            ok += Patch(harmony, "EndProcess", new[] { typeof(string) }, nameof(EndProcessPostfix));
            ok += Patch(harmony, "SendPressedThisFrame", Type.EmptyTypes, nameof(SendPressedPostfix));
            if (ok == 0)
            {
                throw new InvalidOperationException("GameWatcher: none of the 4 UIText patch targets could be patched.");
            }
            _installed = true;
            LogInfo("GameWatcher installed " + ok + "/4 postfixes (DOText, Choice, EndProcess, SendPressedThisFrame)");
        }

        private static int Patch(Harmony harmony, string methodName, Type[] argTypes, string postfixName)
        {
            try
            {
                MethodInfo original = typeof(UIText).GetMethod(methodName, Inst, null, argTypes, null);
                if (original == null)
                {
                    WarnOnce("missing:" + methodName, "patch target missing: UIText." + methodName + " (游戏版本变化？)");
                    return 0;
                }
                MethodInfo postfix = typeof(GameWatcher).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
                if (postfix == null)
                {
                    WarnOnce("nopostfix:" + postfixName, "GameWatcher postfix method not found: " + postfixName);
                    return 0;
                }
                harmony.Patch(original, postfix: new HarmonyMethod(postfix));
                return 1;
            }
            catch (Exception e)
            {
                WarnOnce("patchfail:" + methodName, "patch failed: UIText." + methodName + " : " + e.Message);
                return 0;
            }
        }

        /// <summary>卸载：清掉选项优先项与运行时状态（补丁本身由 Plugin 的 UnpatchSelf 统一撤）。</summary>
        internal static void Uninstall()
        {
            try
            {
                if (_choiceActive) Repeat.Drop("choice");
            }
            catch { }
            _installed = false;
            ResetState(_installed);
            LogInfo("GameWatcher uninstalled");
        }

        private static void ResetState(bool _)
        {
            _ui = null;
            _nextFindAt = 0f;
            _enterArmedFrame = -1;
            _pointerBlockedLogged = false;
            _lineName = "";
            _lineText = "";
            _lineFull = "";
            _lineKnown = false;
            _lineHasVoice = false;
            _lineIsPhone = false;
            _lineArrivedDuringSkip = false;
            _wasSkip = false;
            _tickSeen = false;
            _lastLegacyProbe = "";
            _pushAnnounced = false;
            _pushHintAt = -1f;
            _choiceActive = false;
            _lastChoiceGroup = "";
            _choiceFocusActual = 0;
            _lastItems.Clear();
        }

        // ==================================================================
        // 每帧（Plugin → A11yHost.TickUiNav：MenuNav.Tick 之后）
        // ==================================================================

        internal static void Tick()
        {
            if (!_installed) return;

            // 诊断：Tick 是否被 Plugin.Update → TickUiNav 调到；legacy Input 是否看到 Enter。
            if (!_tickSeen)
            {
                _tickSeen = true;
                A11yHost.Diag("[game] Tick 运行中（scene=" + SceneName() + "）");
            }
            if (DiagEnabled())
            {
                string probe = GameInput.LegacyProbe(KeyCode.Return);
                if (probe != _lastLegacyProbe)
                {
                    _lastLegacyProbe = probe;
                    A11yHost.Diag("[输入] legacy Return=" + probe + " frame=" + Time.frameCount);
                }
            }

            UIText ui = _ui;
            if (ui == null)
            {
                // 限频查找。Home 场景没有 UIText；Main/Init 有。找到后一直复用（场景切换后
                // Unity 对象会变成“假 null”，下面的 `ui == null` 会触发重查）。
                float now = Time.unscaledTime;
                if (now >= _nextFindAt)
                {
                    _nextFindAt = now + 0.25f;
                    ui = FindUi();
                    if (ui != null) _ui = ui;
                }
            }
            if (ui == null)
            {
                // 离开剧情场景（EndProcess → Home）或 UI 尚未加载：清会话状态，避免回标题后补念。
                if (_lineFull.Length > 0 || _choiceActive || _wasSkip) ClearSession();
                _enterArmedFrame = -1;
                return;
            }

            bool skip = ui.isSkip;
            if (_wasSkip && !skip)
            {
                // 快进停下：只有“到达时就在快进”的句子需要补念（中途开始快进、停在句中的句子
                // 早已播过；按约定不补念，避免重复）。补念内容按正常朗读策略（含手机/配音/人名过滤）。
                bool reannounce = _lineArrivedDuringSkip && _lineFull.Length > 0
                                  && (Plugin.CfgAnnounceOnSkipStop == null || Plugin.CfgAnnounceOnSkipStop.Value);
                _lineArrivedDuringSkip = false;
                if (reannounce)
                {
                    string mode = Deliver(skipping: false);
                    A11yHost.Diag("[快进] 停止，补念当前句 → " + mode);
                }
            }
            _wasSkip = skip;

            bool menuActive = MenuNav.IsMenuActive;
            if (menuActive)
            {
                // 菜单态归 MenuNav（标题/设置/图库/退出确认）。选项态的按键不在这里处理。
                _enterArmedFrame = -1;
                return;
            }

            bool choicing = Flag(FIsChoicing, ui);
            if (_choiceActive && !choicing)
            {
                // 选项已被清掉（选完/跳转/重载/超时）：撤销优先项，重读回到台词。
                EndChoice();
            }

            if (choicing)
            {
                // 选项态，两条输入并存：
                //   A) 数字键 1–9：按可见序号直接选（CfgChoiceHotkeys，默认开）；
                //   B) 方向键移动高亮 + Enter 确认（CfgChoiceArrows，默认开）。
                // 游戏自己的高亮（手柄方向/鼠标停留）也认：每帧把 EventSystem 选中项同步进 _choiceFocusActual。
                // 选项刚出现时游戏不设默认选中项；没有高亮时 Enter 只提示、不猜默认项——猜错会替玩家选错分支。
                int highlighted = SelectedChoice(ui);
                if (highlighted != _choiceFocusActual) _choiceFocusActual = highlighted;

                bool arrowsEnabled = Plugin.CfgChoiceArrows == null || Plugin.CfgChoiceArrows.Value;
                int arrow = arrowsEnabled ? GameInput.ChoiceArrowPressed() : 0;
                if (arrow != 0)
                {
                    MoveChoiceFocus(ui, arrow);
                }
                else if (GameInput.EnterPressed())
                {
                    int sel = _choiceFocusActual;
                    if (sel > 0)
                    {
                        int ordinal = OrdinalOfActual(ui, sel);
                        if (ordinal > 0) PushActual(ui, sel, "enter-focus#" + ordinal);
                        else A11yHost.Diag("[选项] Enter 高亮项不在可见选项内，忽略");
                    }
                    else
                    {
                        A11yHost.Diag("[选项] Enter 未选：当前没有高亮项，请先用方向键选择或按数字键 1-" + _lastItems.Count);
                        Repeat.Say("请先用方向键选择选项，或按数字键直接选择。", true);
                    }
                }
                else if (Plugin.CfgChoiceHotkeys != null && Plugin.CfgChoiceHotkeys.Value)
                {
                    int digit = GameInput.ChoiceDigitPressed();
                    if (digit > 0) SelectVisible(ui, digit);
                }
                _enterArmedFrame = -1;
                _pushAnnounced = false;
                _pushHintAt = -1f;
                return;
            }

            // 非选项态：Enter 推进。只在全部守卫满足时 arm；真正把 IsConditionMet 变 true
            // 发生在 SendPressedThisFrame 的 postfix（仍受游戏全部守卫约束）。
            if (GameInput.EnterPressed())
            {
                if (CanAdvance(ui))
                {
                    if (PointerOverUi())
                    {
                        // 原版 IsConditionMet 末尾有 !IsPointerOverGameObject() 守卫：鼠标正悬停在
                        // 可点击 UI 上时 SendPressedThisFrame 为 true 也不会推进。提前拦住并诊断。
                        if (!_pointerBlockedLogged)
                        {
                            _pointerBlockedLogged = true;
                            WarnOnce("enter-pointer", "Enter 被原版指针守卫拦住：鼠标正悬停在可点击 UI 上；请把鼠标移开（键盘操作不受影响）。");
                        }
                        A11yHost.Diag("[推进] Enter 被原版指针守卫拦住（鼠标正悬停在可点击 UI 上）");
                    }
                    else
                    {
                        _pointerBlockedLogged = false;
                        _enterArmedFrame = Time.frameCount;
                        A11yHost.Diag("[推进] Enter → 门闩 arm frame=" + Time.frameCount + " (isStart=1 isComplete=1 isWatching=0)");
                    }
                }
                else
                {
                    // 不 arm：诊断是哪个守卫没过（打字机未完成 / 模态 / 已结局 等）。
                    A11yHost.Diag("[推进] Enter 按下但未就绪：" + GuardDetail(ui));
                }
            }
            else if (_enterArmedFrame >= 0 && Time.frameCount - _enterArmedFrame > 2)
            {
                // 过期兜底：正常情况下 arm 后 1-2 帧内 IsConditionMet 就会轮询到 postfix 并消费。
                _enterArmedFrame = -1;
                A11yHost.Diag("[推进] 门闩过期作废（未等到 SendPressedThisFrame 调用）");
            }

            // Space 处刑/推进按钮可用提示（本模组约定：不改 Space 语义，只在 isPushOK 变可用时说一次）。
            AnnouncePushButtonIfNeeded(ui);
        }

        // ==================================================================
        // 补丁 postfix
        // ==================================================================

        // DOText(CharaStatus) —— 一句台词开始。协程在调用时（enumerator 创建）触发 postfix；
        // 此时调用方已写好 SpeakIndeed / NameIndeed。
        private static void DotTextPostfix(UIText __instance, UIText.CharaStatus charaStatus)
        {
            try
            {
                if (__instance == null) return;
                _ui = __instance;
                OnLine(__instance, charaStatus);
            }
            catch (Exception e)
            {
                WarnOnce("dottext", "DOText postfix 异常: " + e);
            }
        }

        // Choice(ChoiceAsset, int) —— 选项面板出现。ChoiceCo 一帧后才 TurnUpButton，但
        // ButtonN.activeSelf 与 _textB* 在 Choice 内已就绪，所以立即播报。
        private static void ChoicePostfix(UIText __instance, ChoiceAsset cs, int hideMask)
        {
            try
            {
                if (__instance == null) return;
                _ui = __instance;
                OnChoice(__instance, cs, hideMask);
            }
            catch (Exception e)
            {
                WarnOnce("choice", "Choice postfix 异常: " + e);
            }
        }

        // EndProcess(string Key) —— 结局达成。
        private static void EndProcessPostfix(UIText __instance, string Key)
        {
            try
            {
                if (__instance != null) _ui = __instance;
                EndChoice();
                _lineArrivedDuringSkip = false;
                ClearLine();

                string key = (Key ?? "").Trim();
                string title;
                string say;
                if (EndingTitles.TryGetValue(key, out title)) say = "结局：" + title;
                else if (key.Length > 0) say = "结局：" + key;
                else say = "结局达成";
                Repeat.Say(say, true);
                A11yHost.Diag("[结局] EndProcess key=[" + key + "] say=[" + say + "]");
            }
            catch (Exception e)
            {
                WarnOnce("endprocess", "EndProcess postfix 异常: " + e.Message);
            }
        }

        // SendPressedThisFrame() —— 只在 IsConditionMet 里调用（已全库核对）。一次性门闩：
        // 只把这一帧紧跟 Tick arm 之后的那一次返回值改为 true；其余情况原样放行。
        private static void SendPressedPostfix(UIText __instance, ref bool __result)
        {
            try
            {
                if (__result) return;
                if (_enterArmedFrame < 0) return;
                int age = Time.frameCount - _enterArmedFrame;
                if (age < 0 || age > 2)
                {
                    _enterArmedFrame = -1;
                    return;
                }
                _enterArmedFrame = -1; // 一次性：无论后面守卫是否通过都消费掉，一次按键只推一步
                if (__instance == null) return;
                if (!ReferenceEquals(__instance, _ui) && _ui != null) return;
                if (MenuNav.IsMenuActive) return;
                if (!CanAdvance(__instance)) return;
                if (PointerOverUi()) return;
                __result = true;
                A11yHost.Diag("[推进] 门闩生效 → SendPressedThisFrame=true (+" + age + " 帧)");
            }
            catch (Exception e)
            {
                WarnOnce("sendpressed", "SendPressedThisFrame postfix 异常: " + e.Message);
            }
        }

        // ==================================================================
        // 台词
        // ==================================================================

        private static void OnLine(UIText ui, UIText.CharaStatus charaStatus)
        {
            _lineSeq++;
            if (_choiceActive) EndChoice(); // 新台词 = 选项已经结束（正常由 Push 清理；兜底）

            string rawName = Str(FNameIndeed, ui);
            string rawText = Str(FSpeakIndeed, ui);
            bool known = rawText.Trim().Length > 0;
            string name = TextProc.Speaker(rawName);
            string text = TextProc.Clean(rawText);
            if (text.Length == 0)
            {
                // 抓不到 SpeakIndeed（异常/特殊演出）：按屏幕实际显示兜底（TMP 已解析标签）。
                text = TextProc.Clean(VisibleText(ui, charaStatus.DisplayNum));
                name = name.Length > 0 ? name : "";
            }
            _lineKnown = known;
            _lineHasVoice = charaStatus.Voice != null;
            _lineIsPhone = charaStatus.DisplayNum == 1;
            _lineName = name;
            _lineText = text;

            if (text.Length == 0)
            {
                ClearLine();
                A11yHost.Diag("[朗读] #" + _lineSeq + " 空行，跳过");
                return;
            }

            bool speakName = Plugin.CfgSpeakName == null || Plugin.CfgSpeakName.Value;
            _lineFull = (speakName && name.Length > 0) ? (name + "，" + text) : text;
            _lineArrivedDuringSkip = ui.isSkip;

            // 按钮提示跟着“当前这段”走：新台词到达时撤掉还没播出的排期，让 Tick 重新等本句先开口。
            if (!_pushAnnounced) _pushHintAt = -1f;

            string mode = Deliver(skipping: _lineArrivedDuringSkip);
            A11yHost.Diag("[朗读] #" + _lineSeq + " mode=" + mode
                          + " known=" + (known ? 1 : 0)
                          + " phone=" + (_lineIsPhone ? 1 : 0)
                          + " voice=" + (_lineHasVoice ? 1 : 0)
                          + " name=[" + name + "] text=[" + text + "] full=[" + _lineFull + "]");
        }

        /// <summary>
        /// 按当前配置把“当前句”（_lineFull 等）送进 Repeat。
        /// 返回本次走的策略名（日志/诊断用）；不改策略状态。
        /// 策略（按「有配音的行只记不念」约定）：
        ///   1. 手机消息（DisplayNum==1）且 CfgReadPhone=false → Note（只记，重读可听），不按文字类型细分。
        ///   2. 快进中（skipping）→ Note，不自动念；等快进停下由 Tick 补念。
        ///   3. 有配音（Voice != null）→ 永远 Note 整句：不自动朗读、不自动报名字，重读键可听整句。
        ///      放在 !_lineKnown 之前：抓不到剧本原文但 Voice 有值时，也不能落到 say-unknown 被误读。
        ///   4. 抓不到原文（known=false）且无配音 → CfgSpeakWhenUnknown=true 用屏幕文本 Say；否则 Note。
        ///   5. 无配音且 CfgReadUnvoiced=true → Say；否则 Note。
        /// </summary>
        private static string Deliver(bool skipping)
        {
            bool readUnvoiced = Plugin.CfgReadUnvoiced == null || Plugin.CfgReadUnvoiced.Value;
            bool readPhone = Plugin.CfgReadPhone == null || Plugin.CfgReadPhone.Value;
            bool readUnknown = Plugin.CfgSpeakWhenUnknown == null || Plugin.CfgSpeakWhenUnknown.Value;

            if (_lineIsPhone && !readPhone)
            {
                Repeat.Note(_lineFull);
                return "note-phone";
            }
            if (skipping)
            {
                Repeat.Note(_lineFull);
                return "note-skip";
            }
            if (_lineHasVoice)
            {
                // 平台层：有配音的行只记不念。游戏本体正在播这句的语音；中文 TTS 不叠读。
                // 重读缓冲（Repeat）里保留整句，按重读键可随时听。
                Repeat.Note(_lineFull);
                return "note-voiced";
            }
            if (!_lineKnown)
            {
                if (readUnknown)
                {
                    Repeat.Say(_lineFull, true);
                    return "say-unknown";
                }
                Repeat.Note(_lineFull);
                return "note-unknown";
            }
            if (readUnvoiced)
            {
                Repeat.Say(_lineFull, true);
                return "say-unvoiced";
            }
            Repeat.Note(_lineFull);
            return "note-unvoiced";
        }

        // ==================================================================
        // 选项
        // ==================================================================

        private static void OnChoice(UIText ui, ChoiceAsset cs, int hideMask)
        {
            _choiceSeq++;
            _lastItems.Clear();
            var sb = new StringBuilder();
            for (int i = 0; i < 3; i++)
            {
                GameObject b = ButtonAt(ui, i);
                if (b == null || !b.activeSelf) continue;
                string t = TextProc.Clean(TmpText(ui, i == 0 ? FTextB1 : (i == 1 ? FTextB2 : FTextB3)));
                if (t.Length == 0) t = "（无文字）";
                _lastItems.Add(new ChoiceItem { Actual = i + 1, Text = t });
                if (sb.Length > 0) sb.Append("；");
                sb.Append(_lastItems.Count).Append('、').Append(t);
            }

            int choiceNum = Int(FChoiceNum, ui);
            if (_lastItems.Count == 0)
            {
                _choiceFocusActual = 0;
                A11yHost.Diag("[选项] #" + _choiceSeq + " 没有可见选项（ChoiceNum=" + choiceNum + " hideMask=" + hideMask + "）");
                return;
            }

            string group = "选项：" + sb;
            bool readChoices = Plugin.CfgReadChoices == null || Plugin.CfgReadChoices.Value;

            // 同一组选项仍在展示（Choice 被重复调用/重入）时不再重复播报，不刷屏。
            if (_choiceActive && group == _lastChoiceGroup)
            {
                A11yHost.Diag("[选项] #" + _choiceSeq + " 重复出现，不再重复播报");
                return;
            }
            _choiceActive = true;
            _lastChoiceGroup = group;
            _choiceFocusActual = 0;
            // 新一组选项：如果旧的选项按钮还留着 EventSystem 选中项，清掉，避免 Enter 误选上一组的高亮。
            if (EventSystem.current != null && SelectedChoice(ui) > 0)
            {
                try { EventSystem.current.SetSelectedGameObject(null); } catch { }
            }
            if (readChoices)
            {
                // Push 会立刻播报并把选项组写进历史；选完 Drop("choice") 后重读回到台词。
                Repeat.Push(group, "choice");
            }
            else
            {
                // 不自动念：只进重读历史/缓冲；数字键仍可用（不吞键）。
                Repeat.Drop("choice");
                Repeat.Note(group);
            }
            A11yHost.Diag("[选项] #" + _choiceSeq + " ChoiceNum=" + choiceNum + " n=" + _lastItems.Count
                          + " mode=" + (readChoices ? "push" : "note")
                          + " mask=" + hideMask + " items=[" + group + "]");
        }

        private static void EndChoice()
        {
            _choiceActive = false;
            _lastChoiceGroup = "";
            _choiceFocusActual = 0;
            try { Repeat.Drop("choice"); } catch { }
        }

        /// <summary>
        /// 按可见序号（1..K）选择。供外部/测试调用；MenuNav 不调用（选项归 game-binding）。
        /// 返回是否真的触发了游戏的选择入口。
        /// </summary>
        internal static bool SelectChoice(int number)
        {
            UIText ui = _ui;
            if (ui == null) ui = FindUi();
            if (ui == null) return false;
            _ui = ui;
            if (!Flag(FIsChoicing, ui)) return false;
            return SelectVisible(ui, number);
        }

        private static bool SelectVisible(UIText ui, int ordinal)
        {
            if (ordinal < 1) return false;
            int seen = 0;
            for (int i = 0; i < 3; i++)
            {
                GameObject b = ButtonAt(ui, i);
                if (b == null || !b.activeSelf) continue;
                seen++;
                if (seen == ordinal) return PushActual(ui, i + 1, "digit-" + ordinal);
            }
            A11yHost.Diag("[选项] 数字 " + ordinal + " 超出可见选项数 " + seen + "，忽略");
            return false;
        }

        // 实际序号（1..3）在可见项里的序号；不可见返回 0。
        private static int OrdinalOfActual(UIText ui, int actual)
        {
            int seen = 0;
            for (int i = 0; i < 3; i++)
            {
                GameObject b = ButtonAt(ui, i);
                if (b == null || !b.activeSelf) continue;
                seen++;
                if (i + 1 == actual) return seen;
            }
            return 0;
        }

        // 事件系统当前选中的按钮 → 实际序号（1..3），没有返回 0。
        private static int SelectedChoice(UIText ui)
        {
            EventSystem es = EventSystem.current;
            if (es == null) return 0;
            GameObject go = es.currentSelectedGameObject;
            if (go == null) return 0;
            for (int i = 0; i < 3; i++)
            {
                GameObject b = ButtonAt(ui, i);
                if (b != null && ReferenceEquals(b, go)) return i + 1;
            }
            return 0;
        }

        /// <summary>
        /// 方向键在可见选项间循环移动高亮：dir=-1 上一项，dir=+1 下一项。
        /// 高亮用 EventSystem.SetSelectedGameObject 设到游戏自己的 ButtonN——原生 Selectable 高亮/选中音
        /// 照常，Enter 也能从 SelectedChoice 读到；游戏没有给键盘绑定 Navigate（仅手柄），不会双触发。
        /// 播报走 Repeat.Say（不改 "choice" 优先项，"=" 仍重读整组选项）。
        /// </summary>
        private static bool MoveChoiceFocus(UIText ui, int dir)
        {
            int count = _lastItems.Count;
            if (count == 0) return false;

            int currentOrdinal = _choiceFocusActual > 0 ? OrdinalOfActual(ui, _choiceFocusActual) : 0;
            int nextOrdinal;
            if (currentOrdinal <= 0) nextOrdinal = dir > 0 ? 1 : count;
            else nextOrdinal = ((currentOrdinal - 1 + (dir > 0 ? 1 : -1) + count) % count) + 1;

            ChoiceItem item = _lastItems[nextOrdinal - 1];
            GameObject button = ButtonAt(ui, item.Actual - 1);
            if (button == null || !button.activeSelf)
            {
                A11yHost.Diag("[选项] arrow 目标按钮不可用 ordinal=" + nextOrdinal + " actual=" + item.Actual);
                return false;
            }

            _choiceFocusActual = item.Actual;
            EventSystem es = EventSystem.current;
            if (es != null)
            {
                try { es.SetSelectedGameObject(button); } catch { }
            }
            Repeat.Say("第 " + nextOrdinal + " 项：" + item.Text + "。按回车确认。", true);
            A11yHost.Diag("[选项] arrow " + (dir > 0 ? "next" : "prev") + " focus#" + nextOrdinal
                          + " actual=" + item.Actual + " text=[" + item.Text + "]");
            return true;
        }

        // 调用游戏自己的 PushButton1/2/3。先 Drop("choice") 让优先项回到台词（Push 内部
        // 置 isChoicing=false 后，onClick 回调/下一句可能同步发生）。重复调用安全。
        private static bool PushActual(UIText ui, int actual, string via)
        {
            if (!Flag(FIsChoicing, ui)) return false;
            EndChoice();
            _enterArmedFrame = -1;
            try
            {
                switch (actual)
                {
                    case 1: ui.PushButton1(); break;
                    case 2: ui.PushButton2(); break;
                    case 3: ui.PushButton3(); break;
                    default: return false;
                }
            }
            catch (Exception e)
            {
                WarnOnce("push:" + actual, "PushButton" + actual + " 调用失败: " + e.Message);
                return false;
            }
            if (_ui == null) _ui = ui;
            A11yHost.Diag("[选项] " + via + " → PushButton" + actual);
            return true;
        }

        // ==================================================================
        // 守卫 / 工具
        // ==================================================================

        // Enter 可以推进的条件（对应原版 IsConditionMet 的可推进状态 + 本层约束）。
        // 注意：这里只判断“游戏接下来会轮询 IsConditionMet 并接受点击吗”；不判断指针
        // （指针在 Tick 里单独检查并诊断，在 postfix 里再查一次）。
        private static bool CanAdvance(UIText ui)
        {
            if (ui == null) return false;
            if (!SceneIsMain()) return false;
            if (ui.isSkip) return false;
            if (!Flag(FIsStart, ui)) return false;
            if (!Flag(FIsComplete, ui)) return false;
            if (Flag(FIsChoicing, ui)) return false;
            if (Flag(FIsOpenOption, ui)) return false;
            if (Flag(FIsWatching, ui)) return false;
            if (Flag(FIsFinishGame, ui)) return false;
            if (ui.clickDelayTimer <= 0.05f) return false;
            return true;
        }

        private static bool SceneIsMain()
        {
            try { return SceneManager.GetActiveScene().name == "Main"; }
            catch { return false; }
        }

        // 原版 IsConditionMet 末尾的 `!EventSystem.current.IsPointerOverGameObject()`。
        private static bool PointerOverUi()
        {
            try
            {
                EventSystem es = EventSystem.current;
                return es != null && es.IsPointerOverGameObject();
            }
            catch { return false; }
        }

        private static UIText FindUi()
        {
            try { return UnityEngine.Object.FindObjectOfType<UIText>(); }
            catch { return null; }
        }

        // 屏幕实际显示文本（SpeakIndeed 抓不到时的兜底；TMP 已解析标签）。
        // HandleMainText（UIText.cs:3481-3539）实查规则：有名字→_textMari，无名字→_textM；
        // DisplayNum==1 的手机消息→_textMessage。
        private static string VisibleText(UIText ui, int display)
        {
            if (display == 1)
            {
                string msg = TmpText(ui, FTextMessage);
                if (msg.Length > 0) return msg;
            }
            bool named = Str(FNameIndeed, ui).Trim().Length > 0;
            if (named)
            {
                string mari = TmpText(ui, FTextMari);
                if (mari.Length > 0) return mari;
            }
            string mono = TmpText(ui, FTextM);
            if (mono.Length > 0) return mono;
            return TmpText(ui, FTextMari);
        }

        private static GameObject ButtonAt(UIText ui, int i)
        {
            return Obj<GameObject>(i == 0 ? FButton1 : (i == 1 ? FButton2 : FButton3), ui);
        }

        private static void ClearLine()
        {
            _lineName = "";
            _lineText = "";
            _lineFull = "";
            _lineKnown = false;
            _lineHasVoice = false;
            _lineIsPhone = false;
            _lineArrivedDuringSkip = false;
        }

        private static void ClearSession()
        {
            ClearLine();
            _wasSkip = false;
            _pushAnnounced = false;
            _pushHintAt = -1f;
            _choiceFocusActual = 0;
            if (_choiceActive) EndChoice();
        }

        private static object Field(FieldInfo f, UIText ui)
        {
            if (f == null || ui == null) return null;
            try { return f.GetValue(ui); }
            catch { return null; }
        }

        private static bool Flag(FieldInfo f, UIText ui)
        {
            object v = Field(f, ui);
            return v is bool && (bool)v;
        }

        private static int Int(FieldInfo f, UIText ui)
        {
            object v = Field(f, ui);
            return v is int ? (int)v : 0;
        }

        private static string Str(FieldInfo f, UIText ui)
        {
            object v = Field(f, ui);
            return v as string ?? "";
        }

        private static T Obj<T>(FieldInfo f, UIText ui) where T : UnityEngine.Object
        {
            return Field(f, ui) as T;
        }

        private static string TmpText(UIText ui, FieldInfo f)
        {
            TMP_Text t = Obj<TMP_Text>(f, ui);
            return t != null ? (t.text ?? "") : "";
        }

        private static bool DiagEnabled()
        {
            try { return A11yHost.DiagOn || (A11yHost.CfgDiagLog != null && A11yHost.CfgDiagLog.Value); }
            catch { return false; }
        }

        private static string SceneName()
        {
            try { return SceneManager.GetActiveScene().name; }
            catch { return "?"; }
        }

        private static string GuardDetail(UIText ui)
        {
            return "scene=" + SceneName()
                   + " skip=" + (ui.isSkip ? 1 : 0)
                   + " isStart=" + (Flag(FIsStart, ui) ? 1 : 0)
                   + " isComplete=" + (Flag(FIsComplete, ui) ? 1 : 0)
                   + " isChoicing=" + (Flag(FIsChoicing, ui) ? 1 : 0)
                   + " isOpenOption=" + (Flag(FIsOpenOption, ui) ? 1 : 0)
                   + " isWatching=" + (Flag(FIsWatching, ui) ? 1 : 0)
                   + " isFinishGame=" + (Flag(FIsFinishGame, ui) ? 1 : 0)
                   + " clickDelay=" + ui.clickDelayTimer.ToString("0.000")
                   + " pointerOverUi=" + (PointerOverUi() ? 1 : 0);
        }

        // Space（PushExecute，原版按键）按钮可用判定：与 PushButton(bool isSpace) 开头守卫及
        // 各处 isPushOKtrue 调用点对应（UIText.cs:1424-1515 / 1661+）。只用于“按钮可按”提示，
        // 不接管 Space，也不改原版行为。
        private static bool PushButtonAvailable(UIText ui)
        {
            if (ui == null || !SceneIsMain()) return false;
            if (!Flag(FIsPushOK, ui)) return false;
            if (Flag(FIsPushWhenEndBend, ui)) return false;
            if (Flag(FIsOpenOption, ui)) return false;
            if (Flag(FIsChoicing, ui)) return false;
            if (Flag(FIsWatching, ui)) return false;
            if (Flag(FIsFinishGame, ui)) return false;
            return true;
        }

        // 播报时机（2026-12-17 19:00 修）：不要和同一句的台词朗读抢。
        //   · 每段的 isPushOKtrue() 与第一句 DOText 同帧（UIText.cs:1875/1880、1893/1898…），
        //     首版在 Tick 里立刻 Repeat.Say(msg, interrupt=true)：实机日志（18:03:15.871）里
        //     提示先发声，同帧稍后 DOText 的 `[朗读] 该句`（interrupt=true）把提示 purge 掉，
        //     玩家基本听不到提示。
        //   · 现在先等 PushHintDelay 秒让台词开口，再用 Repeat.Say(msg, interrupt=false) 排队：
        //     SAPI 是 SPF_ASYNC 且不带 SPF_PURGEBEFORESPEAK（Sapi.cs:170），Tolk/NVDA 的
        //     interrupt=false 同样是“不打断、接在当前朗读后面”；本句念完才念提示。
        //   · 新台词到达时 OnLine 会把还没播出的排期清掉（_pushHintAt=-1），下一帧重新从
        //     新句开口起算；提示只在 isPushOK 由不可用变可用时说一次（_pushAnnounced）。
        private static void AnnouncePushButtonIfNeeded(UIText ui)
        {
            bool avail = PushButtonAvailable(ui);
            if (!avail)
            {
                _pushAnnounced = false;
                _pushHintAt = -1f;
                return;
            }
            if (_pushAnnounced) return;

            float now = Time.unscaledTime;
            if (_pushHintAt < 0f) { _pushHintAt = now + PushHintDelay; return; }
            if (now < _pushHintAt) return;

            _pushHintAt = -1f;
            _pushAnnounced = true;

            int hidden = Int(FHiddenEnd, ui);
            bool bend = Flag(FIsBend, ui);
            int day = 0;
            try
            {
                object v = FDayNum != null ? FDayNum.GetValue(null) : null;
                if (v is int) day = (int)v;
            }
            catch { }

            // 提示文本（本模组约定；docs/游戏层.md 写清：Space 是原版按键，Enter 不代替它）。
            string msg;
            if (hidden == 1 || hidden == 2) msg = "按钮可按：按空格进入隐藏结局。";
            else if (bend && day == 5) msg = "按钮可按：按空格继续终局。";
            else if (bend && day == 4) msg = "按钮可按：按空格进入 END12。";
            else msg = "按钮可按：按空格会立即进入结局，请慎重。";

            A11yHost.Diag("[按钮] isPushOK 可用 (hidden=" + hidden + " bend=" + (bend ? 1 : 0) + " day=" + day + ") → 排队播报：" + msg);

            if (Plugin.CfgAnnouncePushButton != null && !Plugin.CfgAnnouncePushButton.Value) return;
            try { Repeat.Say(msg, false); }   // interrupt=false：接在当前句朗读之后，不打断
            catch (Exception e) { WarnOnce("push-say", "按钮提示播报失败：" + e.Message); }

            // 按「有配音的行只记不念」约定：有配音的台词只记不念，重读键是玩家听这行的唯一通路。
            // Repeat.Say(msg) 会把提示写进历史末尾并成为 Current；若停在这里，玩家在提示
            // 刚播完时按 =，听到的是提示而不是被语音盖住的当前句（08:28 受控实测复现：
            // `[重读] 键== ... text=[按钮可按：…]` 而不是 #13 的台词）。
            // 提示照常排队播报（不打断），随后只把当前句重新 Note 一次、让它回到 Current：
            // 不重新发声、不绕过 Repeat、不改变提示的语音队列；重读键因此始终回到当前句。
            // 代价：提示本身不再是 = 的重读目标（已播一次；后续推进/重读都可能打断其队列，
            // 与 08:17 文档已接受的“按钮提示是一次性旁白”一致）。
            try { Repeat.Note(_lineFull); }
            catch (Exception e) { WarnOnce("push-renote", "按钮提示后恢复重读目标失败：" + e.Message); }
        }

        private static void LogInfo(string msg)
        {
            try { if (A11yHost.Log != null) A11yHost.Log.LogInfo("[game] " + msg); }
            catch { }
        }

        private static void WarnOnce(string key, string msg)
        {
            try
            {
                if (_warned.Contains(key)) return;
                _warned.Add(key);
                if (A11yHost.Log != null) A11yHost.Log.LogWarning("[game] " + msg);
            }
            catch { }
        }
    }
}
