using System.Text;
using System.Windows.Controls;
using System.Windows.Input;

namespace LiquidNook;

public enum NoteInputMode
{
    Telex, // Built-in Vietnamese Telex (works even under UIAccess UIPI when UniKey/EVKey is non-admin)
    Vni,   // Built-in Vietnamese VNI (1-5 tones, 6-9 diacritics, 0 clear)
    Off    // Raw input / external IME only (English or Windows built-in Vietnamese IME)
}

/// <summary>
/// Lightweight, zero-dependency Vietnamese Telex &amp; VNI syllable engine for Liquid Nook's Notebook.
/// Ensures smooth Vietnamese typing inside uiAccess="true" windows even when UniKey/EVKey runs at normal
/// Medium integrity (blocked by Windows UIPI), while staying 100% compatible with external IMEs and paste.
/// </summary>
public static class VietnameseInputEngine
{
    // 12 base vowels x 6 tones: [0=none, 1=sắc, 2=huyền, 3=hỏi, 4=ngã, 5=nặng]
    private static readonly string[] LowerVowelTable =
    [
        "aáàảãạ", // 0: a
        "ăắằẳẵặ", // 1: ă
        "âấầẩẫậ", // 2: â
        "eéèẻẽẹ", // 3: e
        "êếềểễệ", // 4: ê
        "iíìỉĩị", // 5: i
        "oóòỏõọ", // 6: o
        "ôốồổỗộ", // 7: ô
        "ơớờởỡợ", // 8: ơ
        "uúùủũụ", // 9: u
        "ưứừửữự", // 10: ư
        "yýỳỷỹỵ"  // 11: y
    ];

    private static readonly string[] UpperVowelTable =
    [
        "AÁÀẢÃẠ",
        "ĂẮẰẲẴẶ",
        "ÂẤẦẨẪẬ",
        "EÉÈẺẼẸ",
        "ÊẾỀỂỄỆ",
        "IÍÌỈĨỊ",
        "OÓÒỎÕỌ",
        "ÔỐỒỔỖỘ",
        "ƠỚỜỞỠỢ",
        "UÚÙỦŨỤ",
        "ƯỨỪỬỮỰ",
        "YÝỲỶỸỴ"
    ];

    private const int V_A = 0, V_AW = 1, V_AA = 2, V_E = 3, V_EE = 4, V_I = 5,
                      V_O = 6, V_OO = 7, V_OW = 8, V_U = 9, V_UW = 10, V_Y = 11;

    private static readonly Dictionary<char, (int BaseIdx, int Tone, bool IsUpper)> CharToVowel = BuildVowelMap();

    private static Dictionary<char, (int BaseIdx, int Tone, bool IsUpper)> BuildVowelMap()
    {
        var map = new Dictionary<char, (int, int, bool)>(144);
        for (int b = 0; b < LowerVowelTable.Length; b++)
        {
            for (int t = 0; t < 6; t++)
            {
                map[LowerVowelTable[b][t]] = (b, t, false);
                map[UpperVowelTable[b][t]] = (b, t, true);
            }
        }
        return map;
    }

    private static char MakeVowel(int baseIdx, int tone, bool isUpper) =>
        isUpper ? UpperVowelTable[baseIdx][tone] : LowerVowelTable[baseIdx][tone];

    private static bool IsModifiedVowel(int baseIdx) =>
        baseIdx is V_AW or V_AA or V_EE or V_OO or V_OW or V_UW;

    private static bool IsWordChar(char c) =>
        char.IsLetter(c) || c == 'đ' || c == 'Đ';

    /// <summary>
    /// Returns true if the word already contains a consonant after a vowel that cannot exist in any Vietnamese coda
    /// (valid Vietnamese codas only use c, h, m, n, g, p, t). This prevents English words or undone Telex words
    /// (e.g. "pas" + "s" -> "pass", "pass" + "w" -> "passw", "for" + "m") from being corrupted.
    /// </summary>
    private static bool HasNonVietnamesePostVowelChar(string word)
    {
        bool seenVowel = false;
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (CharToVowel.ContainsKey(c))
            {
                seenVowel = true;
                continue;
            }
            if (!seenVowel) continue;

            char lower = char.ToLowerInvariant(c);
            if (lower is not ('c' or 'h' or 'm' or 'n' or 'g' or 'p' or 't'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Attaches real-time Vietnamese Telex / VNI handling to any WPF TextBox.
    /// Does not interfere with Ctrl/Alt shortcuts, copy/paste, or external Unicode IMEs.
    /// </summary>
    public static void Attach(TextBox textBox, Func<NoteInputMode> modeProvider)
    {
        textBox.PreviewTextInput += (_, e) =>
        {
            var mode = modeProvider();
            if (mode == NoteInputMode.Off) return;
            if (string.IsNullOrEmpty(e.Text) || e.Text.Length != 1) return;

            char ch = e.Text[0];
            // Never interfere with already-composed Unicode characters (e.g. from Windows IME or Admin UniKey)
            if (ch > 127) return;

            // If user has a selection, let normal typing replace selection first unless no selection exists
            if (textBox.SelectionLength > 0) return;

            int caret = textBox.CaretIndex;
            string fullText = textBox.Text ?? string.Empty;
            if (caret < 0 || caret > fullText.Length) return;

            // Extract contiguous word directly before caret
            int wordStart = caret;
            while (wordStart > 0 && IsWordChar(fullText[wordStart - 1]))
                wordStart--;

            string word = fullText[wordStart..caret];

            if (TryProcessKey(word, ch, mode, out string replacement))
            {
                textBox.Select(wordStart, caret - wordStart);
                textBox.SelectedText = replacement;
                textBox.CaretIndex = wordStart + replacement.Length;
                e.Handled = true;
            }
        };
    }

    /// <summary>
    /// Pure, stateless Vietnamese syllable transform: given the current word before the caret and the newly typed ASCII key,
    /// returns true with the transformed word if a Telex/VNI diacritic, tone, or tone-migration rule applied.
    /// </summary>
    public static bool TryProcessKey(string word, char inputChar, NoteInputMode mode, out string result)
    {
        result = word;
        if (mode == NoteInputMode.Off || word.Length > 7) return false;
        if (HasNonVietnamesePostVowelChar(word)) return false;

        char lower = char.ToLowerInvariant(inputChar);

        if (mode == NoteInputMode.Telex)
        {
            // Standalone 'w' at start of empty word -> 'ư' (or 'Ư') just like UniKey
            if (word.Length == 0)
            {
                if (lower == 'w')
                {
                    result = char.IsUpper(inputChar) ? "Ư" : "ư";
                    return true;
                }
                return false;
            }

            // 1. Tone keys: s(sắc), f(huyền), r(hỏi), x(ngã), j(nặng), z(xóa dấu)
            int tone = lower switch
            {
                's' => 1,
                'f' => 2,
                'r' => 3,
                'x' => 4,
                'j' => 5,
                'z' => 0,
                _ => -1
            };
            if (tone >= 0)
                return TryApplyTone(word, tone, inputChar, out result);

            // 2. 'dd' -> 'đ' (and 'đ' + 'd' -> 'dd' undo!)
            if (lower == 'd')
                return TryApplyDStroke(word, inputChar, out result);

            // 3. Circumflex doubles: aa->â, ee->ê, oo->ô (with undo: â+a->aa, ê+e->ee, ô+o->oo)
            if (lower is 'a' or 'e' or 'o')
            {
                if (TryApplyCircumflex(word, lower, inputChar, out result))
                    return true;
            }

            // 4. Horn/breve key 'w': aw->ă, ow->ơ, uw->ư, uo+w->ươ (with undo: ă+w->aw, ơ+w->ow, ư+w->uw)
            if (lower == 'w')
                return TryApplyWModifier(word, inputChar, out result);

            // 5. Normal letter appended to a word that already has a tone -> re-normalize tone placement
            //    (e.g., "tís" + "e" or "hòa" + "n" -> keeps tone on exact orthographic vowel!)
            if (char.IsLetter(inputChar))
                return TryAppendAndRebalance(word, inputChar, out result);

            return false;
        }
        else // NoteInputMode.Vni
        {
            if (word.Length == 0) return false;

            // 1. VNI tones: 1=sắc, 2=huyền, 3=hỏi, 4=ngã, 5=nặng, 0=xóa dấu
            if (inputChar is >= '0' and <= '5')
            {
                int tone = inputChar - '0';
                return TryApplyTone(word, tone, inputChar, out result);
            }

            // 2. VNI circumflex '6' (a->â, e->ê, o->ô)
            if (inputChar == '6')
                return TryApplyVniCircumflex(word, inputChar, out result);

            // 3. VNI horn '7' (o->ơ, u->ư, uo->ươ)
            if (inputChar == '7')
                return TryApplyWModifier(word, inputChar, out result, allowBreveA: false);

            // 4. VNI breve '8' (a->ă)
            if (inputChar == '8')
                return TryApplyVniBreve(word, inputChar, out result);

            // 5. VNI d-stroke '9' (d->đ)
            if (inputChar == '9')
                return TryApplyDStroke(word, inputChar, out result);

            // 6. Normal letter appended -> rebalance tone if syllable structure changed
            if (char.IsLetter(inputChar))
                return TryAppendAndRebalance(word, inputChar, out result);

            return false;
        }
    }

    private static bool TryApplyDStroke(string word, char inputChar, out string result)
    {
        result = word;
        // Find leading 'd'/'đ' (in Vietnamese, 'đ' is always the initial consonant)
        int dIdx = -1;
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (c is 'd' or 'D' or 'đ' or 'Đ')
            {
                dIdx = i;
                break;
            }
        }
        if (dIdx != 0) return false;

        char[] chars = word.ToCharArray();
        char orig = chars[0];

        if (orig is 'd' or 'D')
        {
            // Only convert if 'd' is at start and looks like a Vietnamese syllable (not e.g. 'add' in middle)
            chars[0] = orig == 'D' ? 'Đ' : 'đ';
            result = new string(chars);
            return true;
        }

        // Undo: 'đ' + 'd' (or '9') -> 'd' + inputChar (e.g. 'ddd' -> 'dd')
        chars[0] = orig == 'Đ' ? 'D' : 'd';
        result = new string(chars) + inputChar;
        return true;
    }

    private static bool TryApplyCircumflex(string word, char targetLower, char inputChar, out string result)
    {
        result = word;
        int plainBase = targetLower switch { 'a' => V_A, 'e' => V_E, _ => V_O };
        int circBase  = targetLower switch { 'a' => V_AA, 'e' => V_EE, _ => V_OO };

        char[] chars = word.ToCharArray();

        // Scan backward for matching plain or already-circumflexed vowel
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v)) continue;

            if (v.BaseIdx == plainBase)
            {
                chars[i] = MakeVowel(circBase, v.Tone, v.IsUpper);
                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }

            if (v.BaseIdx == circBase)
            {
                // Undo circumflex and append literal key (e.g. 'eee' -> 'ee', 'ooo' -> 'oo')
                chars[i] = MakeVowel(plainBase, v.Tone, v.IsUpper);
                result = new string(chars) + inputChar;
                return true;
            }
        }

        return false;
    }

    private static bool TryApplyVniCircumflex(string word, char inputChar, out string result)
    {
        result = word;
        char[] chars = word.ToCharArray();

        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v)) continue;

            int nextBase = v.BaseIdx switch
            {
                V_A => V_AA,
                V_E => V_EE,
                V_O => V_OO,
                V_AA => V_A,
                V_EE => V_E,
                V_OO => V_O,
                _ => -1
            };
            if (nextBase < 0) continue;

            bool isUndo = v.BaseIdx is V_AA or V_EE or V_OO;
            chars[i] = MakeVowel(nextBase, v.Tone, v.IsUpper);
            if (!isUndo) RebalanceToneInPlace(chars);
            result = isUndo ? new string(chars) + inputChar : new string(chars);
            return true;
        }
        return false;
    }

    private static bool TryApplyVniBreve(string word, char inputChar, out string result)
    {
        result = word;
        char[] chars = word.ToCharArray();

        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v)) continue;
            if (v.BaseIdx == V_A)
            {
                chars[i] = MakeVowel(V_AW, v.Tone, v.IsUpper);
                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }
            if (v.BaseIdx == V_AW)
            {
                chars[i] = MakeVowel(V_A, v.Tone, v.IsUpper);
                result = new string(chars) + inputChar;
                return true;
            }
        }
        return false;
    }

    private static bool TryApplyWModifier(string word, char inputChar, out string result, bool allowBreveA = true)
    {
        result = word;
        char[] chars = word.ToCharArray();

        // 1. Check compound 'uo' / 'ưo' / 'uơ' -> 'ươ' (with smart open-syllable handling for 'thuở'/'huơ')
        for (int i = 0; i < chars.Length - 1; i++)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v1)) continue;
            if (!CharToVowel.TryGetValue(chars[i + 1], out var v2)) continue;

            // Skip 'u' in 'qu' onset (e.g., 'quoc' should NOT become 'qươc'!)
            if (i > 0 && (chars[i - 1] is 'q' or 'Q') && (v1.BaseIdx is V_U or V_UW))
                continue;

            if ((v1.BaseIdx == V_U || v1.BaseIdx == V_UW) && (v2.BaseIdx == V_O || v2.BaseIdx == V_OW))
            {
                if (v1.BaseIdx == V_UW && v2.BaseIdx == V_OW)
                {
                    // Undo 'ươ' + 'w'/'7' -> 'uo' + key
                    chars[i] = MakeVowel(V_U, v1.Tone, v1.IsUpper);
                    chars[i + 1] = MakeVowel(V_O, v2.Tone, v2.IsUpper);
                    result = new string(chars) + inputChar;
                    return true;
                }

                bool hasFollowingChars = i + 2 < chars.Length;
                if (v1.BaseIdx == V_UW || v2.BaseIdx == V_OW || hasFollowingChars)
                {
                    // Either 'ưo' + w/7 ('duwow' / 'd9u7o7'), 'uơ' + w/7, or coda already present ('duocw', 'huouw') -> full 'ươ'
                    chars[i] = MakeVowel(V_UW, v1.Tone, v1.IsUpper);
                    chars[i + 1] = MakeVowel(V_OW, v2.Tone, v2.IsUpper);
                }
                else
                {
                    // Open syllable 'uo' + w/7 ('thuow' -> 'thuơ', 'duow' -> 'duơ'):
                    // stays 'uơ' for 'thuở'/'huơ', and auto-upgrades to 'ươ' as soon as a coda is typed ('duơ' + 'c' -> 'dươc')!
                    chars[i + 1] = MakeVowel(V_OW, v2.Tone, v2.IsUpper);
                }

                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }
        }

        // 2. Single vowel modification (scan backward: prioritize o/u/a -> ơ/ư/ă)
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v)) continue;

            // Don't horn 'u' in 'qu' when followed by another vowel (e.g. 'quaw' -> 'quă', NOT 'qưa'!)
            if (i > 0 && (chars[i - 1] is 'q' or 'Q') && v.BaseIdx == V_U && i + 1 < chars.Length && CharToVowel.ContainsKey(chars[i + 1]))
                continue;

            if (v.BaseIdx == V_O)
            {
                chars[i] = MakeVowel(V_OW, v.Tone, v.IsUpper);
                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }
            if (v.BaseIdx == V_U)
            {
                chars[i] = MakeVowel(V_UW, v.Tone, v.IsUpper);
                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }
            if (allowBreveA && v.BaseIdx == V_A)
            {
                // For 'ua' + 'w' -> 'ưa' (e.g., 'muaw' -> 'mưa', 'chuaw' -> 'chưa', 'suaw' -> 'sưa'!),
                // NOT 'uă'! Check if immediately preceded by non-qu 'u'
                if (i > 0 && CharToVowel.TryGetValue(chars[i - 1], out var prevV) && prevV.BaseIdx == V_U &&
                    !(i >= 2 && chars[i - 2] is 'q' or 'Q'))
                {
                    chars[i - 1] = MakeVowel(V_UW, prevV.Tone, prevV.IsUpper);
                    RebalanceToneInPlace(chars);
                    result = new string(chars);
                    return true;
                }

                chars[i] = MakeVowel(V_AW, v.Tone, v.IsUpper);
                RebalanceToneInPlace(chars);
                result = new string(chars);
                return true;
            }

            // Undo already horned/breved vowel (e.g. 'ư' + 'w' -> 'uw', 'ơ' + 'w' -> 'ow', 'ă' + 'w' -> 'aw')
            if (v.BaseIdx == V_OW)
            {
                chars[i] = MakeVowel(V_O, v.Tone, v.IsUpper);
                result = new string(chars) + inputChar;
                return true;
            }
            if (v.BaseIdx == V_UW)
            {
                // Standalone 'ư' + 'w' -> 'w' (matches UniKey so 'ww' -> 'w', 'wweb' -> 'web')
                if (allowBreveA && chars.Length == 1 && v.Tone == 0)
                {
                    result = v.IsUpper ? "W" : "w";
                    return true;
                }
                chars[i] = MakeVowel(V_U, v.Tone, v.IsUpper);
                result = new string(chars) + inputChar;
                return true;
            }
            if (allowBreveA && v.BaseIdx == V_AW)
            {
                chars[i] = MakeVowel(V_A, v.Tone, v.IsUpper);
                result = new string(chars) + inputChar;
                return true;
            }
        }

        return false;
    }

    private static bool TryApplyTone(string word, int newTone, char inputChar, out string result)
    {
        result = word;
        char[] chars = word.ToCharArray();

        int existingTone = ExtractAndClearTone(chars);
        int targetIdx = FindToneTargetVowelIndex(chars);
        if (targetIdx < 0) return false;

        if (newTone == 0)
        {
            // 'z' / '0' clears tone only if word actually had a tone
            if (existingTone == 0) return false;
            result = new string(chars);
            return true;
        }

        // Pressing the SAME tone key again undoes the tone & appends the literal key (e.g. 'pass' -> 'pas' -> 'pass'!)
        if (existingTone == newTone)
        {
            result = new string(chars) + inputChar;
            return true;
        }

        var v = CharToVowel[chars[targetIdx]];
        chars[targetIdx] = MakeVowel(v.BaseIdx, newTone, v.IsUpper);
        result = new string(chars);
        return true;
    }

    /// <summary>
    /// When appending a normal letter to an already-toned or 'ươ'-forming word:
    /// - Upgrades 'uơ' + coda or 'ưo' + coda -> 'ươ' + coda automatically (supports 'duowc', 'duwoc', 'nguowi', 'huowu', 'thuở').
    /// - Rebalances tone placement when a vowel or final consonant is added (e.g. 'hòa' + 'n' -> 'hoàn', 'tís' + 'e' -> 'tiế').
    /// </summary>
    private static bool TryAppendAndRebalance(string word, char inputChar, out string result)
    {
        result = word;
        char[] chars = (word + inputChar).ToCharArray();
        bool changed = false;

        // Auto-upgrade 'uơ' + coda or 'ưo' + coda -> 'ươ' + coda (e.g. 'duơ' + 'c' -> 'dươc', 'dưo' + 'c' -> 'dươc', 'nguơ' + 'i' -> 'ngươi')
        if (chars.Length >= 3)
        {
            char codaLower = char.ToLowerInvariant(inputChar);
            if (codaLower is 'c' or 'i' or 'm' or 'n' or 'p' or 't' or 'u')
            {
                int i1 = chars.Length - 3;
                int i2 = chars.Length - 2;
                bool isQu = i1 > 0 && (chars[i1 - 1] is 'q' or 'Q');
                if (!isQu &&
                    CharToVowel.TryGetValue(chars[i1], out var v1) &&
                    CharToVowel.TryGetValue(chars[i2], out var v2))
                {
                    if ((v1.BaseIdx == V_U && v2.BaseIdx == V_OW) ||
                        (v1.BaseIdx == V_UW && v2.BaseIdx == V_O))
                    {
                        chars[i1] = MakeVowel(V_UW, v1.Tone, v1.IsUpper);
                        chars[i2] = MakeVowel(V_OW, v2.Tone, v2.IsUpper);
                        RebalanceToneInPlace(chars);
                        changed = true;
                    }
                }
            }
        }

        // Rebalance tone if word already carries a tone and the ideal target vowel moved
        int prevToneIdx = -1;
        int prevTone = 0;
        for (int i = 0; i < chars.Length; i++)
        {
            if (CharToVowel.TryGetValue(chars[i], out var v) && v.Tone != 0)
            {
                prevToneIdx = i;
                prevTone = v.Tone;
                break;
            }
        }

        if (prevTone != 0)
        {
            RebalanceToneInPlace(chars);
            int newToneIdx = -1;
            for (int i = 0; i < chars.Length; i++)
            {
                if (CharToVowel.TryGetValue(chars[i], out var v) && v.Tone != 0)
                {
                    newToneIdx = i;
                    break;
                }
            }
            if (newToneIdx != prevToneIdx)
                changed = true;
        }

        if (changed)
        {
            result = new string(chars);
            return true;
        }

        return false;
    }

    private static int ExtractAndClearTone(char[] chars)
    {
        int foundTone = 0;
        for (int i = 0; i < chars.Length; i++)
        {
            if (CharToVowel.TryGetValue(chars[i], out var v) && v.Tone != 0)
            {
                foundTone = v.Tone;
                chars[i] = MakeVowel(v.BaseIdx, 0, v.IsUpper);
            }
        }
        return foundTone;
    }

    private static void RebalanceToneInPlace(char[] chars)
    {
        int tone = ExtractAndClearTone(chars);
        if (tone == 0) return;

        int targetIdx = FindToneTargetVowelIndex(chars);
        if (targetIdx >= 0)
        {
            var v = CharToVowel[chars[targetIdx]];
            chars[targetIdx] = MakeVowel(v.BaseIdx, tone, v.IsUpper);
        }
    }

    /// <summary>
    /// Computes the exact Vietnamese orthographic vowel index to place a tone mark on
    /// (handling 'qu-', 'gi-', modified vowels 'ê/ơ/â/ă/ô/ư', 'ươ', codas, and 'oa/oe/uy').
    /// </summary>
    private static int FindToneTargetVowelIndex(char[] chars)
    {
        Span<int> vowelIndices = stackalloc int[12];
        int count = 0;

        for (int i = 0; i < chars.Length && count < vowelIndices.Length; i++)
        {
            if (!CharToVowel.TryGetValue(chars[i], out var v)) continue;

            // Exclude onset 'u' in 'qu' + vowel (e.g. quá, quý, quyền)
            if (i > 0 && (chars[i - 1] is 'q' or 'Q') && v.BaseIdx == V_U &&
                i + 1 < chars.Length && CharToVowel.ContainsKey(chars[i + 1]))
            {
                continue;
            }

            // Exclude onset 'i' in 'gi' + vowel (e.g. già, giữa, giỏi, giết)
            if (i > 0 && (chars[i - 1] is 'g' or 'G') && v.BaseIdx == V_I &&
                i + 1 < chars.Length && CharToVowel.ContainsKey(chars[i + 1]))
            {
                continue;
            }

            vowelIndices[count++] = i;
        }

        if (count == 0) return -1;
        if (count == 1) return vowelIndices[0];

        // Rule 1: Modified vowels (ê, ơ, â, ă, ô, ư) take priority; for 'ươ' pick the 2nd ('ơ')
        int lastModified = -1;
        for (int k = 0; k < count; k++)
        {
            var v = CharToVowel[chars[vowelIndices[k]]];
            if (IsModifiedVowel(v.BaseIdx))
                lastModified = vowelIndices[k];
        }
        if (lastModified >= 0)
            return lastModified;

        // Rule 2: 3+ vowels -> middle vowel (e.g. xoài, khuỷu, khuỷa)
        if (count >= 3)
            return vowelIndices[1];

        // Rule 3: 2 plain vowels
        int idx0 = vowelIndices[0];
        int idx1 = vowelIndices[1];
        bool hasCoda = idx1 < chars.Length - 1;
        if (hasCoda)
            return idx1; // e.g. toán, hoàn, biên, tuần

        var v0 = CharToVowel[chars[idx0]];
        var v1 = CharToVowel[chars[idx1]];
        // Modern Vietnamese orthography: oa, oe, uy -> tone on 2nd vowel (hòa, khỏe, thúy/thuý)
        if ((v0.BaseIdx == V_O && (v1.BaseIdx == V_A || v1.BaseIdx == V_E)) ||
            (v0.BaseIdx == V_U && v1.BaseIdx == V_Y))
        {
            return idx1;
        }

        return idx0; // e.g. mái, báo, của, mũi, kìa, sao
    }
}
