// TextProc —— 把游戏原文加工成适合朗读的纯文本。
//
// 依据（平台层约定 + 本作实查）：
//   * 平台层「文本加工」约定：台本原文 → 读屏文本的加工只能放在逐作层；
//     本作自己的规则放在 L3 的 TextProc，不在平台层里写任何本作名称。
//   * 不要删改剧情原文，只做“保留语义的格式清洗”；
//     富文本标签（<b>、<color> 等）和 TMP 精灵（<sprite ...>）不是内容，必须去掉；
//     空白折叠；说话人前缀只在名字真实存在时加，由 GameWatcher 按 NameIndeed 决定。
//   * UIText.cs 实查（反编译，见 docs/游戏层.md）：
//       - SpeakIndeed / NameIndeed 保存的是【原始台本】文本，带富文本标记（游戏原样交给 TMP）。
//       - DOText(CharaStatus) 把 _textMari（有名字）或 _textM（旁白）的 text 直接设为
//         SpeakIndeed（DOText 3423-3479 / HandleMainText 3481-3539），TMP 自行解析标签。
//       - 选项文本 _textB1..3 是 Choice() 从 ChoiceAsset 的 QuadLang 按语言取的纯文本。
//       - 手机消息 _textMessage 的 text 也直接取 SpeakIndeed。
//     因此读屏侧在交给 Speech 之前必须自己剥掉这些标签，否则会念出 "color=..." 或
//     "sprite" 之类的标记噪声（TMP 精灵在台本里常用于表情差分占位）。
//
// 规则沿用平台层文本加工模板的约定：
//   * Clean：去富文本标签（含 TMP <sprite>、<link>、<font> 等任何 <...> 标记）、
//     去本作常见的方括号演出记号仅在“确定是舞台指示/占位”时（本作未发现确定的方括号记号，
//     故不猜，保留 [ ] 内文字）；HTML 实体按最小集合解码；换行/制表/连续空白折叠为一个空格；Trim。
//   * Speaker：只做 Trim 与空白折叠；空名返回空串。
//   * ShouldRead：空文本不读。全标点/纯符号保留（属于剧情表现，交给语音后端）。
//   不删改剧情：不删除台词内容、不加括号说明、不改写句子、不做敏感词替换。
//
// 本文件只做纯函数，不碰 Unity 对象，便于单测。

using System.Collections.Generic;
using System.Text;

namespace FiveomdayA11y
{
    /// <summary>
    /// 逐作层文本清洗。所有输入都按“未清洗的原文”处理；输出是可朗读的纯文本。
    /// 纯函数、无状态、可重复调用。
    /// </summary>
    internal static class TextProc
    {
        /// <summary>
        /// 说话人名字清洗：去首尾空白、折叠内部空白。名字一般没有标记，但 TMP 标签同样剥掉
        /// （NameIndeed 与 SpeakIndeed 同源，实查存在带 <color> 的名字写法）。
        /// 空/纯空白 → 空串（调用方据此决定是否加名字前缀）。
        /// </summary>
        internal static string Speaker(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = StripTags(raw);
            s = DecodeEntities(s);
            return CollapseWhitespace(s).Trim();
        }

        /// <summary>
        /// 台词清洗：剥 TMP/富文本标签 → 解常见实体 → 折叠换行/连续空白 → Trim。
        /// 不删除台词本身；只有标签和多余空白被去掉。
        /// </summary>
        internal static string Clean(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = StripTags(raw);
            s = DecodeEntities(s);
            return CollapseWhitespace(s).Trim();
        }

        /// <summary>
        /// 是否值得朗读：去掉标签和空白后仍有可见字符才读。
        /// （全标点、纯颜文字、符号串保留——它们是剧情的一部分，不在这里过滤。）
        /// </summary>
        internal static bool ShouldRead(string raw)
        {
            string s = Clean(raw);
            return s.Length > 0;
        }

        // ------------------------------------------------------------------
        // 内部：标签剥离
        // ------------------------------------------------------------------

        // 只剥“标签形状”的片段：'<' 后跟 字母、'/'、'!'、'?' 之一，到最近的 '>' 结束，且中间不含 '<'（不跨标签）。
        // 这样普通文本里的 "a < b"、"1<2" 之类不会被误剥；未闭合的 '<' 原样保留（宁可不剥，不吞正文）。
        // TMP 精灵：<sprite index=3>、<sprite name="x"> 落在同一规则内；TMP 的 <sprite=3> 也以字母开头。
        // 富文本：<b>、</b>、<color=#fff>、<size=40>、<ruby>、<link="id"> 等全部覆盖。
        private static string StripTags(string raw)
        {
            if (raw.IndexOf('<') < 0) return raw;
            var sb = new StringBuilder(raw.Length);
            int i = 0;
            int len = raw.Length;
            while (i < len)
            {
                char c = raw[i];
                if (c == '<' && i + 1 < len && IsTagStart(raw[i + 1]))
                {
                    int close = -1;
                    for (int j = i + 1; j < len; j++)
                    {
                        char cj = raw[j];
                        if (cj == '>') { close = j; break; }
                        if (cj == '<') break; // 下一个 '<' 先出现 → 这个 '<' 不是标签
                    }
                    if (close > i)
                    {
                        i = close + 1;
                        continue; // 跳过整个标签
                    }
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static bool IsTagStart(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '/' || c == '!' || c == '?';
        }

        // ------------------------------------------------------------------
        // 内部：实体解码（只做最小、不会误伤中文的集合）
        // 先 & 最后（否则 &amp;lt; 会被二次解码）；&nbsp; 当普通空格折叠。
        // 不认识的实体原样保留（不做宽泛的 &#...; 解码，避免把正文里的数字串改坏）。
        // ------------------------------------------------------------------
        private static readonly string[][] Entities =
        {
            new[] { "&nbsp;", " " },
            new[] { "&lt;", "<" },
            new[] { "&gt;", ">" },
            new[] { "&quot;", "\"" },
            new[] { "&apos;", "'" },
            new[] { "&#39;", "'" },
            new[] { "&amp;", "&" },
        };

        private static string DecodeEntities(string s)
        {
            if (s.IndexOf('&') < 0) return s;
            for (int p = 0; p < Entities.Length; p++)
            {
                s = s.Replace(Entities[p][0], Entities[p][1]);
            }
            return s;
        }

        // ------------------------------------------------------------------
        // 内部：空白折叠
        // 换行（\n、\r\n、\r）、制表、全角空格（U+3000）、不换行空格（U+00A0）都视作分隔空白，
        // 连续多个折叠为一个半角空格；首尾 Trim。
        // 保留中文标点原样（全角顿号、句号、问号等不动）。
        // ------------------------------------------------------------------
        private static string CollapseWhitespace(string s)
        {
            var sb = new StringBuilder(s.Length);
            bool pendingSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ' || c == '\u3000' || c == '\u00A0')
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }
                if (pendingSpace)
                {
                    sb.Append(' ');
                    pendingSpace = false;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
