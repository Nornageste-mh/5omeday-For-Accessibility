// MenuNav —— 逐作层（L3）界面绑定：把键盘焦点、Enter 激活与朗读接到游戏自己的 UI 上。
//
// 形态：B 类（见 docs/交互形态判定.md）。本作标题 / 设置 / 图库 / 返回标题确认 / 退出确认
// 原本只有鼠标 + 手柄；键盘没有方向、没有确认、没有焦点。本层不新增“导航模式”，不扫屏、不列
// 平铺控件表、不抢系统键鼠；只做三件事：
//   1) 给游戏自己的 Selectable 建立/补回键盘焦点（EventSystem.SetSelectedGameObject）；
//   2) 方向键走游戏自己的 Selectable.Navigation 显式链，Tab 做线性轮换；Enter 调 Button.onClick，
//      也就是游戏原来的鼠标/手柄入口；Esc 只补游戏没有的“关闭/取消”（Backspace 原生关闭保持原样）；
//   3) 用 Repeat.Push(..., "menu") 朗读当前焦点、当前值/选中态、页文本；离开界面先 Drop("menu")。
//
// 不直接读 Input 做菜单动作以外的输入；按键边沿统一走框架 KeyEdge（与 GameWatcher 共用同一
// 闩锁），所以菜单里的一次 Enter 不会再被 GameWatcher 当成推进键。滑条是唯一例外：Left/Right
// 写 Slider.value（游戏自己的 onValueChanged 更新音量），Up/Down 仍为前后移动。
//
// 状态来源全是游戏自己的字段（反射读取私有字段，字段缺失时安全降级）：
//   HomeController.isPlayable / isOpenOption / isOpenGallery / isOpenQuit
//   OptionManager.isOpenOption / isOpenConfirmTitle / panelType / CreditNum / nowCreditObj
//   GalleryManager.isOpenGallery / isDisplay / isHideUI / CGDisplayCount / isRush
// 不新增模式标志位；“正在离开”（等待切场景/退出）是一次性闩锁，场景切换或超时自动清除。
//
// 公开入口（与 Plugin 约定）：Install(Harmony)、Tick()、IsMenuActive、Uninstall()。
// 维护提示：Override 任何动作都走游戏自己的 Button.onClick / Slider / 公开方法，不直接调
// LoadScene / Application.Quit，不改游戏状态字段。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using A11yFramework;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace FiveomdayA11y
{
    internal static class MenuNav
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private enum Surface
        {
            None,
            Title,
            Settings,
            Gallery,
            GalleryDisplay,
            TitleCg,
            GoTitleConfirm,
            QuitConfirm
        }

        private static readonly string[] VolumeNames = { "主音量", "背景音乐音量", "音效音量", "语音音量" };
        private static readonly string[] TitleFallbacks = { "开始", "设置", "图库", "退出" };

        // ==================== 运行状态 ====================
        private static bool _installed;
        private static Surface _actual = Surface.None;
        private static Surface _shown = Surface.None;
        private static float _actualAt;
        private static string _sceneName = "";
        private static float _nextFindAt;

        private static OptionManager _om;
        private static HomeController _home;
        private static GalleryManager _gallery;
        private static UIText _ui;

        private static GameObject _lastFocusGo;
        private static string _lastFocusDesc = "";
        private static float _descCheckAt;
        private static float _busyUntil;
        private static float _suppressFocusUntil;

        // 取消“返回标题确认”后恢复设置页原焦点（DoNotGoToTitle 原生不恢复选中）。
        private static GameObject _preferredFocus;
        private static GameObject _lastSettingsFocus;

        // CG 展示态的“下一张/关闭”通过游戏自己的 CGDisplayButton.onClick 走；Esc 提前返回时
        // 调用游戏自己的 PushCGsButton(Count, 来源按钮)（与最后一张关闭是同一代码路径）。
        private static Button _pendingDisplaySource;
        private static Button _displaySource;

        // 离开界面时的一次性闩锁：开始游戏后被 HomeController.PushStart 挡 1.5s；返回标题 2s；退出 2s。
        private static bool _leaving;
        private static float _leavingUntil;

        // Credit 翻页后页面文本另行播报；以游戏自己的 CreditNum 变化为准。
        private static int _creditPageSeen = -1;
        private static float _pageAt;

        private static readonly Dictionary<string, FieldInfo> FieldCache = new Dictionary<string, FieldInfo>();

        // ==================== 入口 ====================

        internal static void Install(Harmony harmony)
        {
            _installed = true;
            ResetRuntime();
            A11yHost.Diag("[菜单] MenuNav installed");
        }

        internal static void Uninstall()
        {
            _installed = false;
            ResetRuntime();
            try { Repeat.Drop("menu"); } catch { }
        }

        /// <summary>当前是否由本层接管键盘与朗读（Plugin 的 IsMenuActive；GameWatcher 据此让路）。</summary>
        internal static bool IsMenuActive
        {
            get
            {
                if (!_installed) return false;
                if (_leaving) return true;
                return _actual != Surface.None;
            }
        }

        private static void ResetRuntime()
        {
            _actual = Surface.None;
            _shown = Surface.None;
            _actualAt = 0f;
            _sceneName = "";
            _nextFindAt = 0f;
            _om = null;
            _home = null;
            _gallery = null;
            _ui = null;
            _lastFocusGo = null;
            _lastFocusDesc = "";
            _descCheckAt = 0f;
            _busyUntil = 0f;
            _suppressFocusUntil = 0f;
            _preferredFocus = null;
            _lastSettingsFocus = null;
            _pendingDisplaySource = null;
            _displaySource = null;
            _leaving = false;
            _leavingUntil = 0f;
            _creditPageSeen = -1;
            _pageAt = 0f;
        }

        // ==================== 每帧 ====================

        internal static void Tick()
        {
            if (!_installed) return;

            float now = Time.unscaledTime;
            string scene = SceneName();

            // 场景切换：清掉跨场景状态。开始游戏 / 返回标题的 _leaving 也在场景变化时解除。
            if (scene != _sceneName)
            {
                _sceneName = scene;
                _leaving = false;
                _actual = Surface.None;
                _shown = Surface.None;
                _lastFocusGo = null;
                _lastFocusDesc = "";
                _preferredFocus = null;
                _lastSettingsFocus = null;
                _pendingDisplaySource = null;
                _displaySource = null;
                _creditPageSeen = -1;
                _pageAt = 0f;
                _descCheckAt = 0f;
                _busyUntil = 0f;
                _suppressFocusUntil = 0f;
                _home = null;
                _om = null;
                _gallery = null;
                _ui = null;
                _nextFindAt = 0f;
                try { KeyEdge.Reset(); } catch { }
                try { Repeat.Drop("menu"); } catch { }
            }

            if (_leaving)
            {
                // 仍在本场景（黑屏/等待）时忽略一切输入与选中写入；超时兜底防止卡死。
                if (now < _leavingUntil) return;
                _leaving = false;
                _actual = Surface.None;
                _shown = Surface.None;
                _lastFocusGo = null;
                _lastFocusDesc = "";
            }

            if (now >= _nextFindAt)
            {
                _nextFindAt = now + 0.2f;
                RefreshRefs();
            }


            Surface actual = DetectSurface();
            if (actual != _actual)
            {
                Surface prev = _actual;

                // 离开设置（去确认框或关闭）前记住原焦点，供确认取消后恢复。
                if (prev == Surface.Settings && _home != null)
                {
                    GameObject cur = Selected();
                    if (cur != null && Contains(Eligible(Surface.Settings), cur)) _lastSettingsFocus = cur;
                }
                if (prev == Surface.GoTitleConfirm && actual == Surface.Settings)
                {
                    _preferredFocus = _lastSettingsFocus;
                }
                if (actual == Surface.GalleryDisplay)
                {
                    if (_pendingDisplaySource != null)
                    {
                        _displaySource = _pendingDisplaySource;
                        _pendingDisplaySource = null;
                    }
                }
                else
                {
                    _displaySource = null;
                    if (actual != Surface.Gallery) _pendingDisplaySource = null;
                }

                _actual = actual;
                _actualAt = now;
                _lastFocusGo = null;
                _lastFocusDesc = "";
                _descCheckAt = 0f;
                _creditPageSeen = -1;
                _pageAt = 0f;

                // 一旦不再是设置页（进入确认框除外），旧焦点不再具有恢复意义。
                if (prev == Surface.Settings && actual != Surface.GoTitleConfirm) _lastSettingsFocus = null;

                try { KeyEdge.Reset(); } catch { }
                A11yHost.Diag("[菜单] surface " + prev + " -> " + actual + " scene=" + scene);
            }

            if (_actual == Surface.None)
            {
                if (_shown != Surface.None)
                {
                    Surface prevShown = _shown;
                    _shown = Surface.None;
                    _lastFocusGo = null;
                    _lastFocusDesc = "";
                    string closing = ClosingLine(prevShown);
                    if (closing.Length > 0)
                    {
                        // 离开界面回到游戏：先撤销菜单优先项，再用普通 Say 播“已关闭”，
                        // 这样重读键不会在剧情里一直念旧菜单。
                        try { Repeat.Drop("menu"); Repeat.Say(closing, true); } catch { }
                    }
                }
                return;
            }

            if (_shown != _actual)
            {
                // 等游戏自己的选中/淡入稳定一点再读，避免读到上一界面的残留焦点。
                if (now - _actualAt < 0.12f) return;
                ShowSurface(now);
                return;
            }

            if (_actual == Surface.TitleCg)
            {
                // 游戏自己用 Input.anyKeyDown 结束标题 CG；本层不读、不消费任何键、不改选中。
                return;
            }

            if (_actual == Surface.GalleryDisplay && _gallery != null && !Flag(_gallery, "isRush"))
            {
                // CG 展示正在淡出关闭：游戏已把选中还回来源 CG 按钮（isDisplay 仍为 true，直到淡出完成）。
                // 这期间不要按展示态修复焦点或读键，否则会把选中抢回下一张按钮，最终落到 CG0。
                return;
            }

            // ---------- 已播报界面：维持焦点 + 跟读 + 处理按键 ----------
            GameObject selected = Selected();
            List<Selectable> list = Eligible(_actual);
            bool repaired = false;

            if (selected == null || !Contains(list, selected))
            {
                if (now >= _suppressFocusUntil)
                {
                    selected = ResolveFocus(_actual, list);
                    repaired = true;
                }
                else
                {
                    // 游戏刚改过选中（SetSelectionNextFrame 先清空再选、CG 关闭后把选中还回来源按钮）：
                    // 这期间选中项仍属于上一界面，不能用当前界面的描述去念它，等游戏自己选好。
                    return;
                }
            }
            if (selected == null) return;

            UpdateCreditPage(now);

            bool focusChanged = !ReferenceEquals(selected, _lastFocusGo);
            bool checkDesc = false;
            if (_descCheckAt > 0f && now >= _descCheckAt)
            {
                _descCheckAt = 0f;
                checkDesc = true;
            }

            if (focusChanged || repaired || checkDesc)
            {
                string desc = Describe(selected, _actual);
                if (focusChanged || repaired || checkDesc || desc != _lastFocusDesc)
                {
                    try { Repeat.Push(desc, "menu", true); } catch { }
                    _lastFocusGo = selected;
                    _lastFocusDesc = desc;
                    if (_actual == Surface.Settings)
                    {
                        _lastSettingsFocus = selected;
                        if (_om != null && _om.panelType == OptionManager.PanelType.Credit && IsTab(selected))
                        {
                            _creditPageSeen = GetInt(_om, "CreditNum", 0);
                            _pageAt = 0f;
                        }
                    }
                }
            }

            if (repaired) return;
            if (now < _busyUntil) return;
            if (!InputAllowed(_actual)) return;

            HandleKeys(selected, list);
        }

        // ==================== 状态判定 ====================

        private static string SceneName()
        {
            try { return SceneManager.GetActiveScene().name; }
            catch { return ""; }
        }

        private static void RefreshRefs()
        {
            _home = FindLive<HomeController>();
            _om = FindLive<OptionManager>();
            _gallery = FindLive<GalleryManager>();
            _ui = FindLive<UIText>();
        }

        private static T FindLive<T>() where T : Component
        {
            T fallback = null;
            Scene active = SceneManager.GetActiveScene();
            T[] all;
            try { all = Resources.FindObjectsOfTypeAll<T>(); }
            catch { return null; }
            for (int i = 0; i < all.Length; i++)
            {
                T c = all[i];
                if (c == null) continue;
                GameObject go = c.gameObject;
                if (go == null || !go.scene.IsValid() || !go.scene.isLoaded) continue;
                if (go.scene == active) return c;
                if (fallback == null) fallback = c;
            }
            return fallback;
        }

        private static Surface DetectSurface()
        {
            if (_home != null)
            {
                // 确认框优先于设置页/图库（它们都叠在标题上）。
                if (Flag(_home, "isOpenQuit")) return Surface.QuitConfirm;
                if (_om != null && _om.isOpenConfirmTitle) return Surface.GoTitleConfirm;
                bool homeOption = Flag(_home, "isOpenOption") || (_om != null && _om.isOpenOption);
                if (homeOption) return Surface.Settings;
                bool homeGallery = Flag(_home, "isOpenGallery") || (_gallery != null && _gallery.isOpenGallery);
                if (homeGallery && _gallery != null)
                {
                    if (Flag(_gallery, "isHideUI")) return Surface.TitleCg;
                    if (_gallery.isDisplay) return Surface.GalleryDisplay;
                    return Surface.Gallery;
                }
                if (_home.isPlayable) return Surface.Title;
                return Surface.None;
            }

            if (_om != null)
            {
                if (_om.isOpenConfirmTitle) return Surface.GoTitleConfirm;
                bool uiOption = _ui != null && Flag(_ui, "isOpenOption");
                if (_om.isOpenOption || uiOption) return Surface.Settings;
            }
            return Surface.None;
        }

        private static bool InputAllowed(Surface s)
        {
            switch (s)
            {
                case Surface.Title:
                    return _home != null && _home.isPlayable;
                case Surface.Settings:
                    if (_om == null || !_om.isOpenOption) return false;
                    if (_home != null && !Flag(_home, "isOpenOption")) return false;
                    return true;
                case Surface.Gallery:
                    return _gallery != null && _gallery.isOpenGallery && !_gallery.isDisplay
                           && !Flag(_gallery, "isHideUI");
                case Surface.GalleryDisplay:
                    return _gallery != null && _gallery.isDisplay && !Flag(_gallery, "isHideUI");
                case Surface.GoTitleConfirm:
                    return _om != null && _om.isOpenConfirmTitle;
                case Surface.QuitConfirm:
                    return _home != null && Flag(_home, "isOpenQuit");
                default:
                    return false;
            }
        }

        // ==================== 播报 ====================

        private static string ClosingLine(Surface prev)
        {
            if (prev == Surface.Settings) return "已关闭设置。";
            if (prev == Surface.Gallery) return "已关闭图库。";
            return "";
        }

        private static string Prefix(Surface prev, Surface next)
        {
            if (prev == Surface.Settings && next == Surface.Title) return "已关闭设置。";
            if (prev == Surface.Gallery && next == Surface.Title) return "已关闭图库。";
            if ((prev == Surface.GalleryDisplay || prev == Surface.TitleCg) && next == Surface.Gallery) return "已返回图库。";
            if (prev == Surface.GoTitleConfirm && next == Surface.Settings) return "已取消，返回设置。";
            if (prev == Surface.QuitConfirm && next == Surface.Title) return "已取消退出。";
            return "";
        }

        private static void ShowSurface(float now)
        {
            Surface s = _actual;
            if (s == Surface.TitleCg)
            {
                PushIntro(s, "", now);
                return;
            }

            List<Selectable> list = Eligible(s);
            GameObject go = ResolveFocus(s, list);
            if (go == null)
            {
                // 淡入/下一帧重选还没完成；先等。超过 1.2s 仍无焦点则先读界面名，之后焦点出现再补。
                if (now - _actualAt < 1.2f) return;
                PushIntro(s, "", now);
                _lastFocusGo = null;
                _lastFocusDesc = "";
                return;
            }

            string desc = Describe(go, s);
            PushIntro(s, desc, now);
            _lastFocusGo = go;
            _lastFocusDesc = desc;
            _suppressFocusUntil = now + 0.2f;

            if (s == Surface.Settings)
            {
                _lastSettingsFocus = go;
                _creditPageSeen = _om != null && _om.panelType == OptionManager.PanelType.Credit ? GetInt(_om, "CreditNum", 0) : -1;
                _pageAt = 0f;
            }
        }

        private static void PushIntro(Surface s, string desc, float now)
        {
            string prefix = Prefix(_shown, s);
            string body;
            switch (s)
            {
                case Surface.Title:
                {
                    string hint = "";
                    try { hint = Plugin.TakeStartupHint(); } catch { }
                    body = "标题。" + desc + "使用方向键选择，回车确认，Tab 键切换控件。" + hint;
                    break;
                }
                case Surface.Settings:
                {
                    // Sound 页的滑块操作提示已由 DescribeSetting 的标签页描述给出，这里不再重复追加。
                    body = "设置。" + desc + "使用方向键选择，Tab 键切换控件，回车确认，Esc 键关闭。";
                    break;
                }
                case Surface.Gallery:
                    body = "图库。" + desc + "使用方向键选择，Tab 键切换控件，回车确认，Esc 键关闭图库。";
                    break;
                case Surface.GalleryDisplay:
                    body = "CG 展示。" + desc + "按回车翻页，最后一张按回车关闭展示；按 Esc 键返回图库。";
                    break;
                case Surface.TitleCg:
                    body = "标题 CG 展示中。按任意键返回图库。";
                    break;
                case Surface.GoTitleConfirm:
                    body = "返回标题确认。" + ConfirmBody(true) + desc + "按左、右键选择，回车确认，Esc 键取消。";
                    break;
                case Surface.QuitConfirm:
                    body = "退出确认。" + ConfirmBody(false) + desc + "按左、右键选择，回车确认，Esc 键取消。";
                    break;
                default:
                    body = prefix + desc;
                    prefix = "";
                    break;
            }
            string msg = prefix + body;
            try { Repeat.Drop("menu"); Repeat.Push(msg, "menu", true); } catch { }
            _shown = s;
            _lastFocusDesc = desc;
            A11yHost.Diag("[菜单] 播报 " + s + " :: " + msg);
        }

        private static string ConfirmBody(bool goTitle)
        {
            if (_om == null) return goTitle ? "确定要返回标题画面吗？" : "确定要退出游戏吗？";
            GameObject panel = Get<GameObject>(_om, goTitle ? "GoTitlePanel" : "QuitPanel");
            string body = panel != null ? CollectTexts(panel, true) : "";
            if (body.Length == 0) body = goTitle ? "确定要返回标题画面吗？" : "确定要退出游戏吗？";
            char last = body[body.Length - 1];
            if ("。！？!?.".IndexOf(last) < 0) body += "。";
            return body;
        }

        // ==================== 焦点 ====================

        private static GameObject Selected()
        {
            try
            {
                EventSystem es = EventSystem.current;
                return es != null ? es.currentSelectedGameObject : null;
            }
            catch { return null; }
        }

        private static void Select(GameObject go)
        {
            if (go == null) return;
            try
            {
                EventSystem es = EventSystem.current;
                if (es == null) return;
                es.SetSelectedGameObject(go);
            }
            catch { }
        }

        private static GameObject ResolveFocus(Surface s, List<Selectable> list)
        {
            if (list == null || list.Count == 0) return null;

            if (_preferredFocus != null)
            {
                GameObject pf = _preferredFocus;
                _preferredFocus = null;
                if (Contains(list, pf)) { Select(pf); return pf; }
            }

            GameObject cur = Selected();
            if (cur != null && Contains(list, cur)) return cur;

            Selectable def = null;
            if (s == Surface.Settings && _om != null && _om.tab_Buttons != null)
            {
                int idx = (int)_om.panelType;
                if (idx >= 0 && idx < _om.tab_Buttons.Length)
                {
                    Button tb = _om.tab_Buttons[idx];
                    if (tb != null && list.Contains(tb)) def = tb;
                }
            }
            if (def == null && (s == Surface.GoTitleConfirm || s == Surface.QuitConfirm))
            {
                // 确认框默认选“否”（游戏自己的 SetSelectionNextFrame(GoTitleButtons[1])）。
                if (list.Count > 1) def = list[1];
            }
            if (def == null && s == Surface.GalleryDisplay && _gallery != null && _gallery.CGDisplayButton != null
                && list.Contains(_gallery.CGDisplayButton))
            {
                def = _gallery.CGDisplayButton;
            }
            if (def == null) def = list[0];

            Select(def.gameObject);
            return def.gameObject;
        }

        private static bool IsTab(GameObject go)
        {
            if (_om == null || go == null || _om.tab_Buttons == null) return false;
            for (int i = 0; i < _om.tab_Buttons.Length; i++)
            {
                Button b = _om.tab_Buttons[i];
                if (b != null && b.gameObject == go) return true;
            }
            return false;
        }

        // ==================== 控件集合 ====================

        private static List<Selectable> Eligible(Surface s)
        {
            var list = new List<Selectable>(24);
            switch (s)
            {
                case Surface.Title:
                    AddButtons(list, BtnArr(_home, "TitleButtons"));
                    break;

                case Surface.Settings:
                    if (_om != null)
                    {
                        AddButtons(list, _om.tab_Buttons);
                        switch (_om.panelType)
                        {
                            case OptionManager.PanelType.Option:
                                AddButtons(list, BtnArr(_om, "Language_Buttons"));
                                AddButtons(list, BtnArr(_om, "TextSpeeds_Buttons"));
                                AddButtons(list, BtnArr(_om, "Vib_Buttons"));
                                AddButtons(list, BtnArr(_om, "WindowSize_Buttons"));
                                AddButtons(list, BtnArr(_om, "Resolution_Buttons"));
                                break;
                            case OptionManager.PanelType.Sound:
                                AddSlider(list, Get<Slider>(_om, "MasterVolumeSlider"));
                                AddSlider(list, Get<Slider>(_om, "BGMVolumeSlider"));
                                AddSlider(list, Get<Slider>(_om, "SEVolumeSlider"));
                                AddSlider(list, Get<Slider>(_om, "VOICEVolumeSlider"));
                                break;
                            case OptionManager.PanelType.Credit:
                                AddButtons(list, BtnArr(_om, "CreditPageButtons"));
                                break;
                        }
                        AddButtons(list, BtnArr(_om, "UnderBarButton"));
                    }
                    break;

                case Surface.Gallery:
                    if (_gallery != null)
                    {
                        AddButtons(list, _gallery.CGButtons);
                        AddButtons(list, BtnArr(_gallery, "BGMButtons"));
                        AddButton(list, Get<Button>(_gallery, "CloseButton"));
                        AddButton(list, Get<Button>(_gallery, "HideUIButton"));
                    }
                    break;

                case Surface.GalleryDisplay:
                    if (_gallery != null) AddButton(list, _gallery.CGDisplayButton);
                    break;

                case Surface.GoTitleConfirm:
                    if (_om != null) AddButtons(list, _om.GoTitleButtons);
                    break;

                case Surface.QuitConfirm:
                    if (_om != null) AddButtons(list, _om.QuitButtons);
                    break;
            }
            return list;
        }

        private static void AddButton(List<Selectable> list, Button b)
        {
            if (b == null) return;
            if (!b.gameObject.activeInHierarchy) return;
            if (!b.IsInteractable()) return;
            if (!list.Contains(b)) list.Add(b);
        }

        private static void AddSlider(List<Selectable> list, Slider sl)
        {
            if (sl == null) return;
            if (!sl.gameObject.activeInHierarchy) return;
            if (!sl.IsInteractable()) return;
            if (!list.Contains(sl)) list.Add(sl);
        }

        private static void AddButtons(List<Selectable> list, Button[] arr)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++) AddButton(list, arr[i]);
        }

        private static bool Contains(List<Selectable> list, GameObject go)
        {
            if (go == null || list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && list[i].gameObject == go) return true;
            }
            return false;
        }

        // ==================== 按键 ====================

        private static bool ShiftHeld()
        {
            try { return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift); }
            catch { return false; }
        }

        private static void HandleKeys(GameObject selected, List<Selectable> list)
        {
            if (KeyEdge.Pressed(KeyCode.Tab))
            {
                MoveTab(selected, list, ShiftHeld());
                return;
            }

            if (_actual == Surface.GalleryDisplay)
            {
                if (GameInput.EnterPressed())
                {
                    ActivateDisplay(selected);
                    return;
                }
                if (KeyEdge.Pressed(KeyCode.Escape)) EscapeDisplay();
                return;
            }

            bool left = KeyEdge.Pressed(KeyCode.LeftArrow);
            bool right = KeyEdge.Pressed(KeyCode.RightArrow);
            bool up = KeyEdge.Pressed(KeyCode.UpArrow);
            bool down = KeyEdge.Pressed(KeyCode.DownArrow);
            if (left || right || up || down)
            {
                KeyCode dir = left ? KeyCode.LeftArrow : right ? KeyCode.RightArrow : up ? KeyCode.UpArrow : KeyCode.DownArrow;
                MoveDirection(selected, dir, list);
                return;
            }

            if (GameInput.EnterPressed())
            {
                Activate(selected);
                return;
            }

            if (KeyEdge.Pressed(KeyCode.Escape)) HandleEscape();
        }

        private static void MoveTab(GameObject selected, List<Selectable> list, bool backward)
        {
            if (list == null || list.Count == 0) return;
            int idx = -1;
            if (selected != null)
            {
                Selectable cur = selected.GetComponent<Selectable>();
                if (cur != null) idx = list.IndexOf(cur);
            }
            int next = idx < 0
                ? (backward ? list.Count - 1 : 0)
                : (idx + (backward ? -1 : 1) + list.Count) % list.Count;
            Select(list[next].gameObject);
            _suppressFocusUntil = Time.unscaledTime + 0.08f;
        }

        private static void MoveDirection(GameObject go, KeyCode dir, List<Selectable> list)
        {
            if (list == null || list.Count == 0) return;
            Surface s = _actual;
            bool left = dir == KeyCode.LeftArrow;
            bool right = dir == KeyCode.RightArrow;
            bool up = dir == KeyCode.UpArrow;
            bool down = dir == KeyCode.DownArrow;
            float now = Time.unscaledTime;

            if ((s == Surface.GoTitleConfirm || s == Surface.QuitConfirm) && (up || down)) return;

            Selectable cur = go != null ? go.GetComponent<Selectable>() : null;

            if (s == Surface.Settings && cur is Slider slider && (left || right))
            {
                AdjustSlider(slider, right);
                return;
            }

            Selectable target = null;
            if (cur != null)
            {
                if (left) target = cur.FindSelectableOnLeft();
                else if (right) target = cur.FindSelectableOnRight();
                else if (up) target = cur.FindSelectableOnUp();
                else if (down) target = cur.FindSelectableOnDown();
            }
            if (target != null && list.Contains(target))
            {
                Select(target.gameObject);
                _suppressFocusUntil = now + 0.08f;
                return;
            }

            int idx = cur != null ? list.IndexOf(cur) : -1;
            int delta = (left || up) ? -1 : 1;
            if (idx < 0) idx = 0;
            else idx += delta;
            if (idx < 0 || idx >= list.Count)
            {
                try { Repeat.Push("到头了。", "menu", true); } catch { }
                return;
            }
            Select(list[idx].gameObject);
            _suppressFocusUntil = now + 0.08f;
        }

        private static void AdjustSlider(Slider slider, bool increase)
        {
            float old = slider.value;
            float step = slider.wholeNumbers ? 1f : Mathf.Max((slider.maxValue - slider.minValue) / 10f, 0.01f);
            float nv = Mathf.Clamp(old + (increase ? step : -step), slider.minValue, slider.maxValue);
            if (!Mathf.Approximately(nv, old))
            {
                try { slider.value = nv; } catch { }
            }
            // 下一帧重读当前值（同步 onValueChanged 已更新游戏的音量/文本）。
            _descCheckAt = Time.unscaledTime + 0.01f;
        }

        private static void Activate(GameObject go)
        {
            if (go == null) return;
            Button b = go.GetComponent<Button>();
            if (b == null)
            {
                // 滑条没有“进入”动作；重读当前值即可。
                _descCheckAt = Time.unscaledTime + 0.01f;
                return;
            }
            if (!b.IsInteractable()) return;

            Surface s = _actual;
            A11yHost.Diag("[菜单] Enter → " + s + " / " + Describe(go, s));
            switch (s)
            {
                case Surface.Title: ActivateTitle(b); break;
                case Surface.Settings: ActivateSetting(b, go); break;
                case Surface.Gallery: ActivateGallery(b, go); break;
                case Surface.GoTitleConfirm: ActivateGoTitle(b); break;
                case Surface.QuitConfirm: ActivateQuit(b); break;
            }
        }

        private static void ActivateTitle(Button b)
        {
            float now = Time.unscaledTime;
            int idx = IndexOfButton(BtnArr(_home, "TitleButtons"), b);
            Click(b);
            if (idx == 0)
            {
                _leaving = true;
                _leavingUntil = now + 8f;
                try { Repeat.Drop("menu"); Repeat.Say("正在开始游戏。", true); } catch { }
            }
            else
            {
                _busyUntil = now + 0.35f;
                _suppressFocusUntil = now + 0.4f;
            }
        }

        private static void ActivateSetting(Button b, GameObject go)
        {
            float now = Time.unscaledTime;
            if (_om == null) { Click(b); return; }

            if (IndexOfButton(_om.tab_Buttons, b) >= 0)
            {
                Click(b);
                _busyUntil = now + 0.2f;
                _suppressFocusUntil = now + 0.25f;
                return;
            }
            Button[] under = BtnArr(_om, "UnderBarButton");
            int ui = IndexOfButton(under, b);
            if (ui == 0)
            {
                Click(b);
                _busyUntil = now + 0.35f;
                _suppressFocusUntil = now + 0.4f;
                return;
            }
            if (ui == 1)
            {
                Click(b);
                _busyUntil = now + 0.3f;
                _suppressFocusUntil = now + 0.35f;
                return;
            }
            if (IndexOfButton(BtnArr(_om, "CreditPageButtons"), b) >= 0)
            {
                // 游戏翻页后下一帧自己重选翻页按钮；CreditNum 的变化触发页面文本播报。
                Click(b);
                _busyUntil = now + 0.15f;
                _suppressFocusUntil = now + 0.3f;
                return;
            }

            // 语言 / 文字速度 / 振动 / 窗口 / 分辨率：游戏改选中高亮与配置；稍后重读当前选项状态。
            Click(b);
            _busyUntil = now + 0.15f;
            _suppressFocusUntil = now + 0.25f;
            _descCheckAt = now + 0.16f;
        }

        private static void ActivateGallery(Button b, GameObject go)
        {
            float now = Time.unscaledTime;
            if (_gallery == null) { Click(b); return; }

            Button[] cgs = _gallery.CGButtons;
            int cg = IndexOfButton(cgs, b);
            if (cg >= 0)
            {
                if (IsCgLocked(cg))
                {
                    try { Repeat.Push("未解锁。", "menu", true); } catch { }
                    return;
                }
                if (cg == 0 || cg == 6)
                {
                    // 标题 CG：游戏自己展示、自己等 Input.anyKeyDown 返回图库。
                    Click(b);
                    _busyUntil = now + 0.35f;
                    _suppressFocusUntil = now + 0.4f;
                    return;
                }
                _pendingDisplaySource = b;
                Click(b);
                _busyUntil = now + 0.5f;
                _suppressFocusUntil = now + 0.5f;
                return;
            }

            Button[] bgms = BtnArr(_gallery, "BGMButtons");
            int bgm = IndexOfButton(bgms, b);
            if (bgm >= 0)
            {
                if (IsBgmLocked(bgm))
                {
                    try { Repeat.Push("未解锁。", "menu", true); } catch { }
                    return;
                }
                string label = BgmLabel(bgm);
                Click(b);
                try { Repeat.Push("正在播放，" + label + "。", "menu", true); } catch { }
                _lastFocusDesc = Describe(go, Surface.Gallery);
                _busyUntil = now + 0.2f;
                _suppressFocusUntil = now + 0.25f;
                return;
            }

            if (b == Get<Button>(_gallery, "CloseButton"))
            {
                Click(b);
                _busyUntil = now + 0.45f;
                _suppressFocusUntil = now + 0.45f;
                return;
            }

            Click(b);
            _busyUntil = now + 0.25f;
            _suppressFocusUntil = now + 0.3f;
        }

        private static void ActivateDisplay(GameObject go)
        {
            float now = Time.unscaledTime;
            if (_gallery == null || _gallery.CGDisplayButton == null) return;
            if (go != null && go != _gallery.CGDisplayButton.gameObject) return;

            try { _gallery.CGDisplayButton.onClick.Invoke(); } catch { }
            // 游戏有 0.5s 的 isRush 防抖/淡入；期间不要补焦点、不要连按。
            _busyUntil = now + 0.7f;
            _suppressFocusUntil = now + 0.75f;
            _descCheckAt = now + 0.6f;
        }

        private static void ActivateGoTitle(Button b)
        {
            float now = Time.unscaledTime;
            int idx = IndexOfButton(_om != null ? _om.GoTitleButtons : null, b);
            Click(b);
            if (idx == 0)
            {
                _leaving = true;
                _leavingUntil = now + 8f;
                try { Repeat.Drop("menu"); Repeat.Say("正在返回标题。", true); } catch { }
            }
            else
            {
                _busyUntil = now + 0.35f;
                _suppressFocusUntil = now + 0.4f;
            }
        }

        private static void ActivateQuit(Button b)
        {
            float now = Time.unscaledTime;
            int idx = IndexOfButton(_om != null ? _om.QuitButtons : null, b);
            Click(b);
            if (idx == 0)
            {
                _leaving = true;
                _leavingUntil = now + 8f;
                try { Repeat.Drop("menu"); Repeat.Say("正在退出游戏。", true); } catch { }
            }
            else
            {
                _busyUntil = now + 0.35f;
                _suppressFocusUntil = now + 0.4f;
            }
        }

        private static void HandleEscape()
        {
            float now = Time.unscaledTime;

            switch (_actual)
            {
                case Surface.Settings:
                {
                    if (_om == null) break;
                    Button close = ArrayItem(BtnArr(_om, "UnderBarButton"), 0);
                    if (close != null && close.IsInteractable()) Click(close);
                    else
                    {
                        try { _om.Close(); } catch { }
                    }
                    _busyUntil = now + 0.4f;
                    _suppressFocusUntil = now + 0.45f;
                    break;
                }
                case Surface.Gallery:
                {
                    if (_gallery == null || !_gallery.isOpenGallery || _gallery.isDisplay) break;
                    if (Flag(_gallery, "isHideUI")) break;
                    Button close = Get<Button>(_gallery, "CloseButton");
                    if (close != null && close.IsInteractable()) Click(close);
                    else
                    {
                        try { _gallery.Close(); } catch { }
                    }
                    _busyUntil = now + 0.45f;
                    _suppressFocusUntil = now + 0.5f;
                    break;
                }
                case Surface.GoTitleConfirm:
                {
                    if (_om == null) break;
                    Button no = ArrayItem(_om.GoTitleButtons, 1);
                    if (no != null && no.IsInteractable()) Click(no);
                    _busyUntil = now + 0.35f;
                    _suppressFocusUntil = now + 0.4f;
                    break;
                }
                case Surface.QuitConfirm:
                {
                    if (_om == null) break;
                    Button no = ArrayItem(_om.QuitButtons, 1);
                    if (no != null && no.IsInteractable()) Click(no);
                    _busyUntil = now + 0.35f;
                    _suppressFocusUntil = now + 0.4f;
                    break;
                }
            }
        }

        private static void EscapeDisplay()
        {
            float now = Time.unscaledTime;
            if (_gallery == null) return;
            if (!Flag(_gallery, "isRush")) return; // 游戏正在淡入淡出，等它完成
            Button source = _displaySource;
            if (source == null) source = FindDisplaySource();
            if (source == null) source = ArrayItem(_gallery.CGButtons, 0);
            if (source == null)
            {
                try { Repeat.Push("请按回车继续；最后一张会自动返回图库。", "menu", true); } catch { }
                return;
            }
            int count = GetInt(_gallery, "CGDisplayCount", 0);
            try { _gallery.PushCGsButton(count, source); } catch { }
            _busyUntil = now + 0.7f;
            _suppressFocusUntil = now + 0.75f;
            A11yHost.Diag("[菜单] Esc → CG 展示返回图库 source=" + source.name);
        }

        // 鼠标打开的 CG 展示没有走我们记录的来源：用当前 CGImages[0] 反查是哪一组 CG1..CG5。
        // 返回给 PushCGsButton 后，游戏关闭展示时会把选中还给这个来源按钮，Tab 顺序不会错位。
        private static Button FindDisplaySource()
        {
            if (_gallery == null) return null;
            Image[] imgs = Field(_gallery, "CGImages") as Image[];
            if (imgs == null || imgs.Length == 0 || imgs[0] == null) return null;
            Sprite cur = imgs[0].sprite;
            if (cur == null) return null;
            for (int n = 1; n <= 5; n++)
            {
                Sprite[] arr = Field(_gallery, "CG" + n) as Sprite[];
                if (arr == null || arr.Length == 0 || arr[0] != cur) continue;
                bool match = true;
                for (int k = 0; k < arr.Length && k < imgs.Length; k++)
                {
                    if (imgs[k] == null || imgs[k].sprite != arr[k]) { match = false; break; }
                }
                if (match) return ArrayItem(_gallery.CGButtons, n);
            }
            return null;
        }

        private static void Click(Button b)
        {
            if (b == null) return;
            try
            {
                A11yHost.Diag("[菜单] click " + b.name);
                b.onClick.Invoke();
            }
            catch (Exception e)
            {
                A11yHost.Diag("[菜单] click 失败 " + b.name + ": " + e.GetType().Name);
            }
        }

        // ==================== 描述 ====================

        private static string Describe(GameObject go, Surface s)
        {
            if (go == null) return "";
            switch (s)
            {
                case Surface.Title:
                {
                    Button[] arr = BtnArr(_home, "TitleButtons");
                    string label = LabelOf(go);
                    if (string.IsNullOrEmpty(label))
                    {
                        int idx = IndexOfButton(arr, go.GetComponent<Button>());
                        label = idx >= 0 && idx < TitleFallbacks.Length ? TitleFallbacks[idx] : "按钮";
                    }
                    return "按钮，" + label + "。";
                }
                case Surface.Settings:
                    return DescribeSetting(go);
                case Surface.Gallery:
                    return DescribeGallery(go);
                case Surface.GalleryDisplay:
                {
                    string d = "按钮，下一张 CG";
                    if (_gallery != null)
                    {
                        int c = GetInt(_gallery, "CGDisplayCount", 0);
                        d += "，当前第 " + (c + 1) + " 张";
                    }
                    return d + "。";
                }
                case Surface.GoTitleConfirm:
                    return "按钮，" + ConfirmButtonLabel(go, _om != null ? _om.GoTitleButtons : null) + "。";
                case Surface.QuitConfirm:
                    return "按钮，" + ConfirmButtonLabel(go, _om != null ? _om.QuitButtons : null) + "。";
                default:
                    return "";
            }
        }

        private static string ConfirmButtonLabel(GameObject go, Button[] arr)
        {
            string label = LabelOf(go);
            if (!string.IsNullOrEmpty(label)) return label;
            int idx = IndexOfButton(arr, go != null ? go.GetComponent<Button>() : null);
            if (idx == 0) return "是";
            if (idx == 1) return "否";
            return "按钮";
        }

        private static string DescribeSetting(GameObject go)
        {
            if (_om == null) return "";
            float now = Time.unscaledTime;

            Button[] tabs = _om.tab_Buttons;
            int ti = IndexOfButton(tabs, go.GetComponent<Button>());
            if (ti >= 0)
            {
                string label = LabelOf(go);
                if (string.IsNullOrEmpty(label))
                {
                    TMP_Text[] tt = TmpArr(_om, "Tab_Texts");
                    if (tt != null && ti < tt.Length && tt[ti] != null) label = Clean(tt[ti].text);
                }
                if (string.IsNullOrEmpty(label)) label = "标签页 " + (ti + 1);
                string d = "标签页，" + label + "，当前。";
                if (_om.panelType == OptionManager.PanelType.Sound)
                {
                    d += "滑块可用左、右方向键调整。";
                }
                else if (_om.panelType == OptionManager.PanelType.Control)
                {
                    string page = CurrentPageText();
                    if (page.Length > 0) d += "说明：" + page;
                }
                else if (_om.panelType == OptionManager.PanelType.Credit)
                {
                    d += CreditPageLabel();
                    string page = CurrentPageText();
                    if (page.Length > 0) d += "内容：" + page;
                }
                return d;
            }

            Slider[] sliders =
            {
                Get<Slider>(_om, "MasterVolumeSlider"),
                Get<Slider>(_om, "BGMVolumeSlider"),
                Get<Slider>(_om, "SEVolumeSlider"),
                Get<Slider>(_om, "VOICEVolumeSlider")
            };
            for (int i = 0; i < sliders.Length; i++)
            {
                if (sliders[i] != null && sliders[i].gameObject == go)
                {
                    string val = sliders[i].wholeNumbers
                        ? Mathf.RoundToInt(sliders[i].value).ToString(CultureInfo.InvariantCulture)
                        : sliders[i].value.ToString("0.##", CultureInfo.InvariantCulture);
                    return "滑块，" + VolumeNames[i] + "，" + val + "。";
                }
            }

            string r = GroupDesc(BtnArr(_om, "Language_Buttons"), TmpArr(_om, "FontTexts"), "语言", go);
            if (r != null) return r;
            r = GroupDesc(BtnArr(_om, "TextSpeeds_Buttons"), TmpArr(_om, "SpeedTexts"), "文字速度", go);
            if (r != null) return r;
            r = GroupDesc(BtnArr(_om, "Vib_Buttons"), TmpArr(_om, "VibTexts"), "振动", go);
            if (r != null) return r;
            r = GroupDesc(BtnArr(_om, "WindowSize_Buttons"), TmpArr(_om, "WindowTexts"), "窗口模式", go);
            if (r != null) return r;
            r = GroupDesc(BtnArr(_om, "Resolution_Buttons"), TmpArr(_om, "ResolutionTexts"), "分辨率", go);
            if (r != null) return r;

            Button[] credit = BtnArr(_om, "CreditPageButtons");
            int ci = IndexOfButton(credit, go.GetComponent<Button>());
            if (ci >= 0)
            {
                string label = ci == 0 ? "上一页" : "下一页";
                string page = CreditPageLabel();
                if (page.Length > 0) page = page.TrimEnd('。');
                return "按钮，" + label + (page.Length > 0 ? "，" + page : "") + "。";
            }

            Button[] under = BtnArr(_om, "UnderBarButton");
            int ui = IndexOfButton(under, go.GetComponent<Button>());
            if (ui >= 0)
            {
                string label = LabelOf(go);
                if (string.IsNullOrEmpty(label)) label = ui == 0 ? "关闭设置" : ui == 1 ? "返回标题" : "按钮";
                return "按钮，" + label + "。";
            }

            string generic = LabelOf(go);
            if (string.IsNullOrEmpty(generic)) generic = "控件";
            return "按钮，" + generic + "。";
        }

        private static string DescribeGallery(GameObject go)
        {
            if (_gallery == null) return "";
            int cg = IndexOfButton(_gallery.CGButtons, go.GetComponent<Button>());
            if (cg >= 0)
            {
                string label = cg == 0 ? "标题CG" : cg == 6 ? "星空标题CG" : "CG " + cg;
                if (cg > 0 && IsCgLocked(cg)) label += "，未解锁";
                return "按钮，" + label + "。";
            }
            Button[] bgms = BtnArr(_gallery, "BGMButtons");
            int bgm = IndexOfButton(bgms, go.GetComponent<Button>());
            if (bgm >= 0)
            {
                string label = BgmLabel(bgm);
                if (IsBgmLocked(bgm)) return "按钮，BGM，未解锁。";
                if (IsBgmPlaying(bgm)) label += "，当前播放";
                return "按钮，BGM，" + label + "。";
            }
            if (go == Get<GameObject>(_gallery, "CloseButton") || go.GetComponent<Button>() == Get<Button>(_gallery, "CloseButton"))
                return "按钮，关闭图库。";
            if (go.GetComponent<Button>() == Get<Button>(_gallery, "HideUIButton"))
                return "按钮，隐藏图库界面。";
            string generic = LabelOf(go);
            if (string.IsNullOrEmpty(generic)) generic = "控件";
            return "按钮，" + generic + "。";
        }

        private static string GroupDesc(Button[] buttons, TMP_Text[] marks, string group, GameObject go)
        {
            if (buttons == null) return null;
            Button target = go != null ? go.GetComponent<Button>() : null;
            for (int i = 0; i < buttons.Length; i++)
            {
                Button b = buttons[i];
                if (b == null || b.gameObject != go) continue;
                string label = LabelOf(go);
                if (string.IsNullOrEmpty(label) && marks != null && i < marks.Length && marks[i] != null)
                    label = Clean(marks[i].text);
                if (string.IsNullOrEmpty(label)) label = "选项 " + (i + 1);
                bool current = marks != null && i < marks.Length && marks[i] != null
                               && marks[i].color.a >= 0.7f;
                return group + "，" + label + "，" + (current ? "当前" : "未选中") + "。";
            }
            return null;
        }

        private static bool IsCgLocked(int index)
        {
            if (_gallery == null) return false;
            Image[] imgs = Field(_gallery, "CGButtonsImage") as Image[];
            Sprite lockSprite = Field(_gallery, "LockImage") as Sprite;
            if (imgs == null || lockSprite == null || index < 0 || index >= imgs.Length) return false;
            Image img = imgs[index];
            if (img == null) return false;
            return img.sprite == lockSprite;
        }

        private static bool IsBgmLocked(int index)
        {
            TMP_Text[] texts = TmpArr(_gallery, "BGM_Texts");
            if (texts == null || index < 0 || index >= texts.Length || texts[index] == null) return false;
            string s = Clean(texts[index].text);
            return s.Length == 0 || s.StartsWith("？", StringComparison.Ordinal) || s.StartsWith("?", StringComparison.Ordinal);
        }

        private static bool IsBgmPlaying(int index)
        {
            if (_gallery == null) return false;
            TMP_Text now = Field(_gallery, "nowBGM_Text") as TMP_Text;
            TMP_Text[] texts = TmpArr(_gallery, "BGM_Texts");
            return now != null && texts != null && index >= 0 && index < texts.Length
                   && texts[index] != null && ReferenceEquals(now, texts[index]);
        }

        private static string BgmLabel(int index)
        {
            string label = "";
            Button[] bgms = BtnArr(_gallery, "BGMButtons");
            if (bgms != null && index >= 0 && index < bgms.Length && bgms[index] != null)
                label = LabelOf(bgms[index].gameObject);
            if (string.IsNullOrEmpty(label))
            {
                TMP_Text[] texts = TmpArr(_gallery, "BGM_Texts");
                if (texts != null && index >= 0 && index < texts.Length && texts[index] != null)
                    label = Clean(texts[index].text);
            }
            if (string.IsNullOrEmpty(label)) label = "BGM " + (index + 1);
            return label;
        }

        // ==================== 页面文本 ====================

        private static void UpdateCreditPage(float now)
        {
            if (_actual != Surface.Settings || _om == null || _om.panelType != OptionManager.PanelType.Credit)
            {
                _creditPageSeen = -1;
                _pageAt = 0f;
                return;
            }
            int cur = GetInt(_om, "CreditNum", -1);
            if (_creditPageSeen < 0) _creditPageSeen = cur;
            else if (cur != _creditPageSeen)
            {
                _creditPageSeen = cur;
                _pageAt = now + 0.12f;
            }
            if (_pageAt > 0f && now >= _pageAt)
            {
                _pageAt = 0f;
                string page = "第 " + (cur + 1) + " 页，共 " + (Get<GameObject[]>(_om, "CreditObjs")?.Length ?? 0) + " 页。";
                string text = CurrentPageText();
                if (text.Length > 0) page += text;
                try { Repeat.Push(page, "menu", true); } catch { }
            }
        }

        private static string CreditPageLabel()
        {
            if (_om == null) return "";
            GameObject[] objs = Get<GameObject[]>(_om, "CreditObjs");
            int total = objs != null ? objs.Length : 0;
            int num = GetInt(_om, "CreditNum", -1);
            if (total > 0 && num >= 0) return "第 " + (num + 1) + " 页，共 " + total + " 页。";
            TMP_Text t = Get<TMP_Text>(_om, "CreditNumText");
            if (t != null)
            {
                string s = Clean(t.text);
                if (s.Length > 0) return "第 " + s + " 页。";
            }
            return "";
        }

        private static string CurrentPageText()
        {
            if (_om == null) return "";
            if (_om.panelType == OptionManager.PanelType.Control)
            {
                CanvasGroup cg = Get<CanvasGroup>(_om, "OptionPanelC");
                if (cg == null) return "";
                return CollectTexts(cg.gameObject, true);
            }
            if (_om.panelType == OptionManager.PanelType.Credit)
            {
                GameObject page = Get<GameObject>(_om, "nowCreditObj");
                if (page == null || !page.activeInHierarchy)
                {
                    GameObject[] objs = Get<GameObject[]>(_om, "CreditObjs");
                    page = null;
                    if (objs != null)
                    {
                        for (int i = 0; i < objs.Length; i++)
                        {
                            if (objs[i] != null && objs[i].activeInHierarchy) { page = objs[i]; break; }
                        }
                    }
                }
                if (page == null) return "";
                return CollectTexts(page, true);
            }
            return "";
        }

        private static string CollectTexts(GameObject root, bool skipButtons)
        {
            if (root == null) return "";
            TMP_Text[] texts;
            try { texts = root.GetComponentsInChildren<TMP_Text>(true); }
            catch { return ""; }
            var sb = new StringBuilder();
            string last = "";
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text t = texts[i];
                if (t == null || !t.enabled || !t.gameObject.activeInHierarchy) continue;
                if (t.color.a <= 0.01f) continue;
                if (skipButtons)
                {
                    try { if (t.GetComponentInParent<Button>() != null) continue; }
                    catch { }
                }
                string s = Clean(TextOf(t));
                if (s.Length == 0 || s == last) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(s);
                last = s;
            }
            return sb.ToString();
        }

        private static string LabelOf(GameObject go)
        {
            if (go == null) return "";
            TMP_Text[] texts;
            try { texts = go.GetComponentsInChildren<TMP_Text>(true); }
            catch { return ""; }
            var sb = new StringBuilder();
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text t = texts[i];
                if (t == null || !t.enabled || !t.gameObject.activeInHierarchy) continue;
                if (t.color.a <= 0.01f) continue;
                string s = Clean(TextOf(t));
                if (s.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(s);
            }
            return sb.ToString().Trim();
        }

        private static string TextOf(TMP_Text t)
        {
            try
            {
                string s = t.GetParsedText();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            catch { }
            try { return t.text ?? ""; } catch { return ""; }
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { return Regex.Replace(s, "\\s+", " ").Trim(); }
            catch { return s.Trim(); }
        }

        // ==================== 反射工具 ====================

        private static object Field(object o, string name)
        {
            if (o == null) return null;
            try
            {
                Type t = o.GetType();
                string key = t.FullName + ":" + name;
                FieldInfo fi;
                if (!FieldCache.TryGetValue(key, out fi))
                {
                    fi = t.GetField(name, Inst);
                    FieldCache[key] = fi;
                }
                if (fi == null) return null;
                return fi.GetValue(o);
            }
            catch { return null; }
        }

        private static T Get<T>(object o, string name) where T : class
        {
            return Field(o, name) as T;
        }

        private static bool Flag(object o, string name)
        {
            object v = Field(o, name);
            return v is bool && (bool)v;
        }

        private static int GetInt(object o, string name, int fallback)
        {
            object v = Field(o, name);
            if (v is int) return (int)v;
            return fallback;
        }

        private static Button[] BtnArr(object o, string name) { return Field(o, name) as Button[]; }
        private static TMP_Text[] TmpArr(object o, string name) { return Field(o, name) as TMP_Text[]; }

        private static T ArrayItem<T>(T[] arr, int i) where T : class
        {
            if (arr == null || i < 0 || i >= arr.Length) return null;
            return arr[i];
        }

        private static int IndexOfButton(Button[] arr, Button b)
        {
            if (arr == null || b == null) return -1;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] == b) return i;
            }
            return -1;
        }
    }
}
