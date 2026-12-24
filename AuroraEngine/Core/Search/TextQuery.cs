using System.Text;
using System.Text.RegularExpressions;

namespace ArctisAurora.Core.Search
{
    // One place a query was found: the piece it is in and the shown characters it covers.
    public readonly struct FindHit
    {
        public readonly int piece;
        public readonly int start;
        public readonly int length;

        public int End => start + length;

        public FindHit(int piece, int start, int length)
        {
            this.piece = piece;
            this.start = start;
            this.length = length;
        }
    }

    // What is looked for, and how: the text typed and the four switches beside it.
    public sealed class TextQuery
    {
        // the fewest folded characters a document is looked through for
        public const int shortest = 3;

        // the longest a pattern may work on one piece of text
        private static readonly TimeSpan patternTime = TimeSpan.FromMilliseconds(500);

        public readonly string text;
        public readonly bool matchesCase;
        public readonly bool matchesAccents;
        public readonly bool wholeWord;
        public readonly bool isPattern;

        // why the pattern cannot be read; null for one that can
        public readonly string? problem;

        private readonly string needle = "";
        private readonly Regex? pattern;

        public bool IsEmpty => needle.Length == 0;

        public bool IsTooShort => needle.Length < shortest;

        // a pattern sees the text's case, and leaves it out itself
        internal bool KeepsCase => matchesCase || isPattern;

        public TextQuery(string text, bool matchesCase = false, bool matchesAccents = false, bool wholeWord = false, bool isPattern = false)
        {
            this.text = text;
            this.matchesCase = matchesCase;
            this.matchesAccents = matchesAccents;
            this.wholeWord = wholeWord;
            this.isPattern = isPattern;
            needle = Fold(text).text;
            if (!isPattern || needle.Length == 0) return;

            try
            {
                pattern = new Regex(needle, (matchesCase ? 0 : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant | RegexOptions.Multiline, patternTime);
            }
            catch (RegexParseException e)
            {
                problem = Describe(e.Error);
            }
        }

        public FoldedText Fold(string shown) => TextFolder.Fold(shown, KeepsCase, matchesAccents);

        #region ---- finding ----
        // Adds every place a piece of text holds the query, first to last. A pattern that takes too long throws.
        public void Find(in FoldedText folded, int piece, List<FindHit> hits)
        {
            if (problem != null || IsEmpty) return;

            string text = folded.text;
            if (pattern != null)
            {
                for (Match match = pattern.Match(text); match.Success; match = match.NextMatch())
                    if (match.Length > 0 && DoesCount(text, match.Index, match.Index + match.Length))
                        Add(in folded, piece, match.Index, match.Index + match.Length, hits);
                return;
            }

            int at = text.IndexOf(needle, StringComparison.Ordinal);
            while (at >= 0)
            {
                int end = at + needle.Length;
                bool counts = DoesCount(text, at, end);
                if (counts) Add(in folded, piece, at, end, hits);
                at = text.IndexOf(needle, counts ? end : at + 1, StringComparison.Ordinal);
            }
        }

        // Two hits inside one shown character, such as a joined letter, are one.
        private static void Add(in FoldedText folded, int piece, int from, int to, List<FindHit> hits)
        {
            int start = folded.ShownStart(from);
            if (hits.Count > 0 && hits[^1].piece == piece && start < hits[^1].End) return;

            hits.Add(new FindHit(piece, start, folded.ShownEnd(to) - start));
        }

        // Not one that leaves an accent behind, nor part of a word when whole words are asked for.
        private bool DoesCount(string text, int from, int to)
        {
            if (to < text.Length && TextFolder.IsMark(text[to])) return false;
            return !wholeWord || IsWholeWord(text, from, to);
        }

        internal static bool IsWholeWord(string text, int from, int to) =>
            (from == 0 || !char.IsLetterOrDigit(text[from - 1])) && (to == text.Length || !char.IsLetterOrDigit(text[to]));
        #endregion

        #region ---- replacing ----
        // What each hit of one piece becomes: the replacement, with what a pattern's groups caught filled in.
        public string[] Replacements(string shown, ReadOnlySpan<FindHit> hits, string replacement)
        {
            string[] filled = new string[hits.Length];
            if (pattern == null || !replacement.Contains('$'))
            {
                Array.Fill(filled, replacement);
                return filled;
            }

            FoldedText folded = Fold(shown);
            Match match = pattern.Match(folded.text);
            for (int i = 0; i < hits.Length; i++)
            {
                while (match.Success && (match.Length == 0 || folded.ShownStart(match.Index) < hits[i].start)) match = match.NextMatch();
                filled[i] = match.Success ? Fill(replacement, match, shown, in folded) : replacement;
            }
            return filled;
        }

        // $1 and ${name} are what a group caught, $0 and $& the whole hit, $$ a dollar sign.
        private static string Fill(string replacement, Match match, string shown, in FoldedText folded)
        {
            StringBuilder text = new StringBuilder(replacement.Length);
            for (int i = 0; i < replacement.Length; i++)
            {
                char next = i + 1 < replacement.Length ? replacement[i + 1] : '\0';
                if (replacement[i] != '$' || next == '\0')
                {
                    text.Append(replacement[i]);
                    continue;
                }

                if (next == '$')
                {
                    text.Append('$');
                    i++;
                }
                else if (next == '&')
                {
                    text.Append(Caught(match, shown, in folded));
                    i++;
                }
                else if (next == '{' && replacement.IndexOf('}', i) is int close && close > 0 && match.Groups.ContainsKey(replacement[(i + 2)..close]))
                {
                    text.Append(Caught(match.Groups[replacement[(i + 2)..close]], shown, in folded));
                    i = close;
                }
                else if (char.IsAsciiDigit(next))
                {
                    int end = i + 2;
                    while (end < replacement.Length && char.IsAsciiDigit(replacement[end]) && match.Groups.ContainsKey(replacement[(i + 1)..(end + 1)])) end++;
                    string name = replacement[(i + 1)..end];
                    if (match.Groups.ContainsKey(name)) text.Append(Caught(match.Groups[name], shown, in folded));
                    else text.Append('$').Append(name);
                    i = end - 1;
                }
                else text.Append('$');
            }
            return text.ToString();
        }

        private static ReadOnlySpan<char> Caught(Group group, string shown, in FoldedText folded)
        {
            if (!group.Success || group.Length == 0) return default;

            int start = folded.ShownStart(group.Index);
            return shown.AsSpan(start, folded.ShownEnd(group.Index + group.Length) - start);
        }
        #endregion

        private static string Describe(RegexParseError error) => error switch
        {
            RegexParseError.InsufficientClosingParentheses => "a ( is never closed",
            RegexParseError.InsufficientOpeningParentheses => "a ) closes nothing",
            RegexParseError.UnterminatedBracket => "a [ is never closed",
            RegexParseError.QuantifierAfterNothing => "a *, + or ? stands after nothing",
            RegexParseError.NestedQuantifiersNotParenthesized => "two of *, + and ? stand together",
            RegexParseError.UnescapedEndingBackslash => "it ends in a \\",
            RegexParseError.ReversedCharacterRange or RegexParseError.ReversedQuantifierRange => "a range runs backwards",
            RegexParseError.UndefinedNumberedReference or RegexParseError.UndefinedNamedReference => "it names a group it does not have",
            _ => "it cannot be read"
        };
    }
}
