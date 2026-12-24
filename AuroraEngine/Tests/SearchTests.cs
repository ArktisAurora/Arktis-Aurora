using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.Testing;
using System.Text;

namespace ArctisAurora.Tests
{
    internal static class SearchTests
    {
        private const int readTicks = 400;

        [A_XSDActionDependency("Search.NameOrder", "Test")]
        private static IEnumerator<int> NameOrder(TestContext t)
        {
            string folder = TempFolder("cafe.md", "Caf\u00e9.md", "caf\u00e9s.md", Path.Combine("sub", "caf\u00e9.md"), "my caf\u00e9.md", "tea.md");
            using NameIndex names = new NameIndex(folder, Path.GetFileNameWithoutExtension);
            names.Refresh();
            for (int i = 0; i < readTicks && Found(names, "tea") != "tea"; i++) yield return 1;

            string found = Found(names, "caf\u00e9");
            t.Check(found == "caf\u00e9|my caf\u00e9|caf\u00e9s|Caf\u00e9|cafe", $"as typed first, whole words before parts, then case, then accents: {found}");
            t.Check(Found(names, "CAFE").Split('|').Length == 5, "a query without accents finds the accented names");
            t.Check(Found(names, "caff") == "" && Found(names, "") == "", "a misspelt or empty query finds nothing");
            t.Check(TextFolder.Fold("\ufb01le \u0160akotis") == "file sakotis", "joined letters and accented capitals fold");
            t.Check(TextFolder.Fold("a\ud800b\u00e9") == "a\ud800be", "half of a pair is kept and the rest still folds");
            Directory.Delete(folder, true);
        }

        [A_XSDActionDependency("Search.Folding", "Test")]
        private static IEnumerator<int> Folding(TestContext t)
        {
            const string cafes = "caf\u00e9 Caf\u00e9 CAF\u00c9 cafe cafe\u0301";
            t.Check(Hits("cafe", cafes) == "caf\u00e9|Caf\u00e9|CAF\u00c9|cafe|cafe\u0301", $"a word finds its cases and accents, however they are written: {Hits("cafe", cafes)}");
            t.Check(Hits("caf\u00e9", cafes) == Hits("cafe", cafes), "and is found from an accented one");
            t.Check(Hits("sakotis", "\u0161akotis") == "\u0161akotis" && Hits("\u0438", "\u0439") == "\u0439", "letters a language counts as its own are variants too");
            t.Check(Hits("file", "\ufb01le") == "\ufb01le" && Hits("\ufb01le", "file") == "file", "a joined letter and its letters find each other");
            t.Check(Hits("i", "o\ufb01o") == "\ufb01", "a part of a joined letter takes the whole of it");
            t.Check(Hits("strasse", "Stra\u00dfe") == "Stra\u00dfe" && Hits("\u03c3\u03bf\u03c6\u03bf\u03c3", "\u03c3\u03bf\u03c6\u03cc\u03c2") == "\u03c3\u03bf\u03c6\u03cc\u03c2", "sharp s and the last sigma fold");
            t.Check(Hits("istanbul", "\u0130stanbul") == "\u0130stanbul", "a dotted capital I finds its small one");
            t.Check(Hits("hyphenated", "hyphen\u00adated") == "hyphen\u00adated", "a break that is not shown does not split a word");
            t.Check(Hits("a", "b\ufffca\ufffc") == "a" && Hits("b.a", "b\ufffca", isPattern: true) == "", "a picture is no text and stops a pattern");
            t.Check(Hits("aa", "aaaaa") == "aa|aa", "hits do not overlap");
            t.Check(Hits("", "abc") == "" && Hits("\u0301", "abc") == "", "a query with nothing left finds nothing");
            yield break;
        }

        [A_XSDActionDependency("Search.Switches", "Test")]
        private static IEnumerator<int> Switches(TestContext t)
        {
            const string text = "Caf\u00e9 caf\u00e9 cafe CAFE cafe\u0301 cafeteria";
            t.Check(Hits("Caf\u00e9", text, matchesAccents: true) == "Caf\u00e9|caf\u00e9|cafe\u0301", $"Match accents keeps accents apart and not cases: {Hits("Caf\u00e9", text, matchesAccents: true)}");
            t.Check(Hits("cafe", text, matchesAccents: true) == "cafe|CAFE|cafe", $"an accent written apart is not left behind: {Hits("cafe", text, matchesAccents: true)}");
            t.Check(Hits("cafe", text, matchesCase: true) == "caf\u00e9|cafe|cafe\u0301|cafe", $"Match case keeps cases apart and not accents: {Hits("cafe", text, matchesCase: true)}");
            t.Check(Hits("cafe", text, matchesCase: true, matchesAccents: true) == "cafe|cafe", "both keep both");
            t.Check(Hits("cafe", text, wholeWord: true) == "Caf\u00e9|caf\u00e9|cafe|CAFE|cafe\u0301", $"Whole word leaves longer words out: {Hits("cafe", text, wholeWord: true)}");
            t.Check(Hits("a.c", "a.c abc") == "a.c", "a point is a point until the query is a pattern");
            yield break;
        }

        [A_XSDActionDependency("Search.Patterns", "Test")]
        private static IEnumerator<int> Patterns(TestContext t)
        {
            t.Check(Hits("a.c", "a.c abc", isPattern: true) == "a.c|abc", "then it is any character");
            t.Check(Hits("caf[e\u00e9]s?", "Caf\u00e9s cafe", isPattern: true) == "Caf\u00e9s|cafe", "a pattern finds variants too");
            t.Check(Hits("CAFE", "cafe CAFE", matchesCase: true, isPattern: true) == "CAFE", "and minds case when asked");
            t.Check(Hits("x*", "axxa", isPattern: true) == "xx", "one that matches nothing between letters gives no hit there");
            t.Check(new TextQuery("caf(\u00e9|e", isPattern: true).problem == "a ( is never closed", $"what is wrong is named: {new TextQuery("caf(\u00e9|e", isPattern: true).problem}");
            t.Check(new TextQuery("[a", isPattern: true).problem != null && Hits("[a", "[a", isPattern: true) == "" && Hits("[a", "[a") == "[a", "a pattern that cannot be read finds nothing; as text it is found");

            t.Check(Replaced(@"(\w+) (\w+)", "Caf\u00e9 Vero", "$2 $1") == "Vero Caf\u00e9", $"groups are filled with the text as shown: {Replaced(@"(\w+) (\w+)", "Caf\u00e9 Vero", "$2 $1")}");
            t.Check(Replaced(@"(?<day>\d+)/(\d+)", "1/2 3/4", "${day}.$$") == "1.$ 3.$", "by name and number, with $$ for a dollar");
            t.Check(Replaced("b", "abc", "[$&$9]") == "a[b$9]c", "a group it does not have stays as written");
            t.Check(Replaced("b", "abcb", "$1", false) == "a$1c$1", "a plain query's replacement is taken as it is");
            yield break;
        }

        [A_XSDActionDependency("Search.KeepsShown", "Test")]
        private static IEnumerator<int> KeepsShown(TestContext t)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < 600; i++) text.Append("one two three ");
            FindPiece[] pieces = { new FindPiece(text.ToString(), text, 0, 0), new FindPiece("two threes", text, 0, 1) };
            string[] queries = { "one", "two", "three", "e t", "two t" };
            DocumentScan scan = new DocumentScan();
            FindResult? shown = null;
            for (int i = 0; i < 40; i++)
            {
                FindHit[] before = shown == null ? Array.Empty<FindHit>() : shown.hits.ToArray();

                // the first answer comes too late to be shown, and its array is taken again
                TextQuery late = new TextQuery(queries[(i + 2) % queries.Length]);
                scan.Run(scan.Ask(), pieces, 0, late, shown);
                TextQuery query = new TextQuery(queries[i % queries.Length]);
                FindResult found = scan.Run(scan.Ask(), pieces, 0, query, shown)!;
                bool isKept = shown == null || Same(shown.hits, before);

                // from here found is the one on show
                FindResult again = scan.Run(scan.Ask(), pieces, 0, query, found)!;
                List<FindHit> wanted = new List<FindHit>();
                for (int p = 0; p < pieces.Length; p++) query.Find(query.Fold(pieces[p].text), p, wanted);
                if (!isKept || !Same(found.hits, wanted.ToArray()) || !Same(again.hits, wanted.ToArray()))
                {
                    t.Check(false, $"search {i}: shown kept {isKept}, {found.hits.Length} and {again.hits.Length} of {wanted.Count} hits");
                    yield break;
                }
                shown = again;
            }
            t.Check(true, "searches leave the hits on show alone and find what a fresh one does");
        }

        private static bool Same(ReadOnlySpan<FindHit> a, ReadOnlySpan<FindHit> b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].piece != b[i].piece || a[i].start != b[i].start || a[i].length != b[i].length) return false;
            return true;
        }

        private static string Hits(string query, string text, bool matchesCase = false, bool matchesAccents = false, bool wholeWord = false, bool isPattern = false)
        {
            TextQuery asked = new TextQuery(query, matchesCase, matchesAccents, wholeWord, isPattern);
            List<FindHit> hits = new List<FindHit>();
            asked.Find(asked.Fold(text), 0, hits);
            StringBuilder found = new StringBuilder();
            for (int i = 0; i < hits.Count; i++) found.Append(i > 0 ? "|" : "").Append(text, hits[i].start, hits[i].length);
            return found.ToString();
        }

        private static string Replaced(string query, string text, string replacement, bool isPattern = true)
        {
            TextQuery asked = new TextQuery(query, isPattern: isPattern);
            List<FindHit> hits = new List<FindHit>();
            asked.Find(asked.Fold(text), 0, hits);
            int[] every = new int[hits.Count];
            for (int i = 0; i < every.Length; i++) every[i] = i;
            return new FindResult(asked, 0, new FindPiece[] { new FindPiece(text, text, 0, 0) }, hits.ToArray(), hits.Count).Replaced(every, replacement);
        }

        [A_XSDActionDependency("Search.NamesFollowDisk", "Test")]
        private static IEnumerator<int> NamesFollowDisk(TestContext t)
        {
            string folder = TempFolder("one.md", Path.Combine("sub", "two.md"), Path.Combine(".hidden", "three.md"));
            using NameIndex names = new NameIndex(folder, Path.GetFileNameWithoutExtension);
            names.Refresh();
            for (int i = 0; i < readTicks && Found(names, "two") != "two"; i++) yield return 1;
            t.Check(Found(names, "sub") == "sub", "a folder is found by its name");
            t.Check(Found(names, "three") == "" && Found(names, "hidden") == "", "a folder starting with a dot is not, nor what is in it");

            File.WriteAllText(Path.Combine(folder, "four.md"), "");
            File.Move(Path.Combine(folder, "one.md"), Path.Combine(folder, "first.md"));
            for (int i = 0; i < readTicks && (Found(names, "four") == "" || Found(names, "first") == ""); i++)
            {
                names.Refresh();
                yield return 1;
            }
            t.Check(Found(names, "four") == "four", "a new file is found");
            t.Check(Found(names, "first") == "first" && Found(names, "one") == "", "a renamed one is found by its new name only");
            Directory.Delete(folder, true);
        }

        [A_XSDActionDependency("Search.NamesDotRename", "Test")]
        private static IEnumerator<int> NamesDotRename(TestContext t)
        {
            string folder = TempFolder(Path.Combine("Drafts", "one.md"));
            using NameIndex names = new NameIndex(folder, Path.GetFileNameWithoutExtension);
            names.Refresh();
            for (int i = 0; i < readTicks && Found(names, "one") != "one"; i++) yield return 1;
            t.Check(Found(names, "one") == "one", "a file in a folder is found");

            Directory.Move(Path.Combine(folder, "Drafts"), Path.Combine(folder, ".Drafts"));
            for (int i = 0; i < readTicks && Found(names, "one") != ""; i++)
            {
                names.Refresh();
                yield return 1;
            }
            t.Check(Found(names, "one") == "" && Found(names, "Drafts") == "", "and not once the folder's name starts with a dot");
            Directory.Delete(folder, true);
        }

        [A_XSDActionDependency("Search.NamesReadAgain", "Test")]
        private static IEnumerator<int> NamesReadAgain(TestContext t)
        {
            string folder = TempFolder("one.md");
            bool isBroken = true;
            using NameIndex names = new NameIndex(folder, path => isBroken ? throw new IOException("unreachable") : Path.GetFileNameWithoutExtension(path));
            names.Refresh();
            yield return 60;
            t.Check(Found(names, "one") == "", "nothing is found while the folder cannot be read");

            isBroken = false;
            for (int i = 0; i < readTicks && Found(names, "one") == ""; i++)
            {
                names.Refresh();
                yield return 1;
            }
            t.Check(Found(names, "one") == "one", "and the names are read again once it can");
            Directory.Delete(folder, true);
        }

        private static string Found(NameIndex names, string query)
        {
            NameHit[] best = new NameHit[8];
            int count = 0;
            names.Find(query, new HashSet<string>(), best, ref count);
            StringBuilder found = new StringBuilder();
            for (int i = 0; i < count; i++) found.Append(i > 0 ? "|" : "").Append(best[i].name);
            return found.ToString();
        }

        private static string TempFolder(params string[] files)
        {
            string folder = Path.Combine(Path.GetFullPath(Path.GetTempPath()), $"aurora-names-{Guid.NewGuid():N}");
            foreach (string file in files)
            {
                string path = Path.Combine(folder, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "");
            }
            return folder;
        }
    }
}
