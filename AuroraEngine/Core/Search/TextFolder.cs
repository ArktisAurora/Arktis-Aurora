using ArctisAurora.Core.UI.Text;
using System.Globalization;
using System.Text;

namespace ArctisAurora.Core.Search
{
    // Text as it is compared, and which shown character each of its own comes from.
    public readonly struct FoldedText
    {
        public readonly string text;

        // by folded character; null when the two run in step
        private readonly int[]? shownAt;
        private readonly int shownLength;

        internal FoldedText(string text, int[]? shownAt, int shownLength)
        {
            this.text = text;
            this.shownAt = shownAt;
            this.shownLength = shownLength;
        }

        // Where a range of folded characters starts among the shown ones.
        public int ShownStart(int from) => shownAt == null ? from : from < text.Length ? shownAt[from] : shownLength;

        // Where a range that is not empty ends, with the whole of its last shown character.
        public int ShownEnd(int to)
        {
            if (shownAt == null) return to;

            int last = shownAt[to - 1];
            while (to < text.Length && shownAt[to] == last) to++;
            return to < text.Length ? shownAt[to] : shownLength;
        }
    }

    // Folds text so a word's variants compare as equal.
    public static class TextFolder
    {
        // stands for a picture, a formula or an embed in a block's text
        private const char objectChar = '\uFFFC';

        // the first of the marks that join the letter before them
        private const char firstMark = '\u0300';

        // the folded form of each character asked for so far, by whether case and accents are kept
        private static readonly string?[]?[] known = new string?[]?[4];

        // Without case, accents or joined letters.
        public static string Fold(string text) => Fold(text, false, false).text;

        // Characters that only allow a line break are dropped, and what is not text becomes a line end.
        public static FoldedText Fold(string shown, bool keepsCase, bool keepsAccents)
        {
            if (Ascii.IsValid(shown)) return new FoldedText(keepsCase ? shown : shown.ToLowerInvariant(), null, shown.Length);

            StringBuilder text = new StringBuilder(shown.Length + 16);
            int[] shownAt = new int[shown.Length + 16];
            bool isInStep = true;
            for (int i = 0; i < shown.Length;)
            {
                char c = shown[i];
                int from = text.Length;
                int end = CharacterEnd(shown, i);
                if (c < 0x80 && end == i + 1) text.Append(keepsCase ? c : char.ToLowerInvariant(c));
                else if (c == objectChar) text.Append('\n');
                else if (c != TextMeasurer.SoftHyphen && !TextMeasurer.IsZeroWidthBreak(c)) text.Append(Folded(shown, i, end, keepsCase, keepsAccents));

                if (text.Length > shownAt.Length) Array.Resize(ref shownAt, text.Length * 2);
                for (int k = from; k < text.Length; k++) shownAt[k] = i;
                isInStep &= end == i + 1 && text.Length == end;
                i = end;
            }
            return new FoldedText(text.ToString(), isInStep ? null : shownAt, shown.Length);
        }

        // Where the character at an index ends, the marks written after it included.
        private static int CharacterEnd(string text, int at)
        {
            int end = at + 1;
            if (char.IsHighSurrogate(text[at]) && end < text.Length && char.IsLowSurrogate(text[end])) end++;
            while (end < text.Length && text[end] >= firstMark && IsMark(text[end])) end++;
            return end;
        }

        internal static bool IsMark(char c) => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

        private static string Folded(string shown, int from, int to, bool keepsCase, bool keepsAccents)
        {
            if (to > from + 1) return FoldedCharacter(shown.Substring(from, to - from), keepsCase, keepsAccents);

            string?[] forms = known[(keepsCase ? 1 : 0) + (keepsAccents ? 2 : 0)] ??= new string?[char.MaxValue + 1];
            return forms[shown[from]] ??= FoldedCharacter(shown[from].ToString(), keepsCase, keepsAccents);
        }

        private static string FoldedCharacter(string character, bool keepsCase, bool keepsAccents)
        {
            // half of a pair and the two codes that are no characters fold to themselves
            char first = character[0];
            if (first >= '\uFFFE' || char.IsSurrogate(first) && (character.Length == 1 || !char.IsSurrogatePair(first, character[1]))) return character;

            string split = character.Normalize(keepsAccents ? NormalizationForm.FormKC : NormalizationForm.FormKD);
            StringBuilder folded = new StringBuilder(split.Length + 1);
            for (int i = 0; i < split.Length; i++)
            {
                char c = split[i];
                if (!keepsAccents && IsMark(c)) continue;

                if (keepsCase) folded.Append(c);
                else if (c is '\u00DF' or '\u1E9E') folded.Append("ss");
                else if (c == '\u03C2') folded.Append('\u03C3');
                else folded.Append(c);
            }
            return keepsCase ? folded.ToString() : folded.ToString().ToLowerInvariant();
        }
    }
}
