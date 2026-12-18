// GameInput —— 逐作层的键读取 + 框架按键边沿的唯一取用口。
//
// 背景（见 docs/游戏层.md）：
//   * 本作游玩只绑定 Input System：SendText 只有鼠标左键/手柄 A，PushExecute=Space，skip=Ctrl，
//     openOption=Esc，closeOption=Backspace，HideAllUI=H，控制台=~；**没有任何 Enter 绑定**
//     （实查游戏按键绑定）。
//   * 本模组约定 Enter 推进对白。平台层的 A11yHost.UseGlobalKeys 在本作是 false（Plugin 设定），
//     所以平台层的 GlobalKeys（轮询 Input.GetKey，独立于游戏绑定与窗口焦点）在本作不工作。
//     本层直接读 legacy 键盘（UnityEngine.Input），输入模式实查为 Both，
//     legacy Input 能读到物理键（实机验证可用）。
//   * 按键边沿只允许有一个消费者：MenuNav 先用 KeyEdge.Pressed（内部有“一次按下只返回一次 true”
//     的闩锁），GameWatcher 必须走同一个 KeyEdge，不能用 Input.GetKeyDown 另读一遍，否则菜单
//     打开时按 Enter 关菜单，同一次按键还会被 GameWatcher 当成推进键把下一句也跳掉。
//
// 本类只负责“这次按下算数吗”的边沿判定；推进目标（SendPressedThisFrame）与选项入口
// （PushButtonN）的选择在 GameWatcher；菜单/标题/设置的行为在 MenuNav。
//
// 读取安全：KeyEdge.Pressed 内部 try/catch 了 legacy Input，Input System 独占模式下只是返回
// false，不会抛到调用方；若实机发现 Enter 完全没反应（都返回 false），日志里会有诊断
// （见 GameWatcher 的 [推进] 诊断行），届时应改用本作自己的 InputAction 或直接给 Bindings
// 增加键盘绑定——那需要改游戏输入资产，属于实查后才决定的事，不在这里猜。

using System;
using A11yFramework;
using UnityEngine;

namespace FiveomdayA11y
{
    internal static class GameInput
    {
        /// <summary>
        /// 诊断用：直接看 legacy Input 对某个键的原始状态（H=held, D=down；异常记类型名）。
        /// 只给 GameWatcher 在诊断日志开启时打印，不参与任何业务判定。
        /// </summary>
        internal static string LegacyProbe(KeyCode k)
        {
            try
            {
                bool held = Input.GetKey(k);
                bool down = Input.GetKeyDown(k);
                return (held ? "H" : "-") + (down ? "D" : "-");
            }
            catch (Exception e)
            {
                return "EX:" + e.GetType().Name;
            }
        }

        /// <summary>
        /// Enter 是否“这次按下”。主键 Return（主键盘回车），副键 KeypadEnter（小键盘回车）。
        /// 两者按顺序取用；KeyEdge 的闩锁保证同一次按下不会被读两次（无论哪个调用者）。
        /// </summary>
        internal static bool EnterPressed()
        {
            // 先读主回车，再读小键盘；两者同帧同时按下的极端情况只取一个（另一个留到下一帧的
            // KeyEdge 闩锁自动清掉，不会误触发两次推进——KeyEdge.Remove 只在松开时清，同帧
            // 第二次读另一个键仍可能 true，但那意味着玩家真的按了两个键，属于正常输入）。
            if (KeyEdge.Pressed(KeyCode.Return)) return true;
            return KeyEdge.Pressed(KeyCode.KeypadEnter);
        }

        /// <summary>
        /// 数字键 1..9（主键盘数字与小键盘数字），未按下返回 0。
        /// 只在选项态（isChoicing）调用；非选项态不读，避免“吞键”且避免与菜单数字键冲突。
        /// 读取顺序固定 1..9：一次按下只会命中一个数字（KeyEdge 闩锁）。
        /// </summary>
        internal static int ChoiceDigitPressed()
        {
            for (int n = 1; n <= 9; n++)
            {
                if (KeyEdge.DigitPressed(n)) return n;
            }
            return 0;
        }

        /// <summary>
        /// 选项态的方向键：↑/← 返回 -1（上一项），↓/→ 返回 +1（下一项），未按下返回 0。
        /// 只在选项态调用，且和菜单层、推进键一样统一走 KeyEdge 的按下沿闩锁，一次按键只算一次。
        /// 游戏自己的 uGUI Navigate 只绑了手柄（见 docs/交互形态判定.md），键盘方向键没有原生绑定，
        /// 所以这里读到的是“无人占用”的键；菜单打开时 MenuNav 先处理方向键，GameWatcher 不会走到这里。
        /// </summary>
        internal static int ChoiceArrowPressed()
        {
            if (KeyEdge.Pressed(KeyCode.UpArrow) || KeyEdge.Pressed(KeyCode.LeftArrow)) return -1;
            if (KeyEdge.Pressed(KeyCode.DownArrow) || KeyEdge.Pressed(KeyCode.RightArrow)) return 1;
            return 0;
        }
    }
}
