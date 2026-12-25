using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI.Search;
using System.Text;

namespace ArctisAurora.Tests
{
    // The search index of a vault on disk, without a window.
    internal static class VaultIndexTests
    {
        private const int waitTicks = 2000;

        private static string folder = "";
        private static string vault = "";
        private static string? savedKeys;
        private static int savedRest;

        #region ---- fixture ----
        private static void Begin()
        {
            folder = Path.Combine(Path.GetFullPath(Path.GetTempPath()), $"aurora-index-{Guid.NewGuid():N}");
            vault = Path.Combine(folder, "Vault");
            Directory.CreateDirectory(vault);
            savedKeys = VaultIndex.keyFolder;
            savedRest = VaultIndex.restMs;
            VaultIndex.keyFolder = Path.Combine(folder, "Keys");
            VaultIndex.restMs = 30;
        }

        private static IEnumerable<int> End()
        {
            VaultIndex.Close(vault);
            VaultIndex.keyFolder = savedKeys;
            VaultIndex.restMs = savedRest;
            for (int i = 0; i < waitTicks && Directory.Exists(folder); i++)
            {
                try
                {
                    Directory.Delete(folder, true);
                }
                catch (IOException) { }
                yield return 2;
            }
        }

        private static void Put(string name, string text)
        {
            string path = Path.Combine(vault, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        private static VaultIndex Open() => VaultIndex.Open(vault, Path.GetFileNameWithoutExtension);

        private static IEnumerable<int> Current(TestContext t, VaultIndex index)
        {
            for (int i = 0; i < waitTicks && !index.isCurrent; i++) yield return 1;
            t.Check(index.isCurrent, "the index is up to date");
        }

        // Waits until the worker let the file go.
        private static IEnumerable<int> Closed(string path)
        {
            VaultIndex.Close(vault);
            for (int i = 0; i < waitTicks; i++)
            {
                bool isFree = true;
                try
                {
                    using FileStream file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    isFree = false;
                }
                if (isFree) yield break;
                yield return 1;
            }
        }

        private static string IndexPath() => Path.Combine(vault, VaultLock.folderName, "Search." + IndexKey.Owner() + ".index");

        private static VaultResult Search(VaultIndex index, TextQuery query)
        {
            VaultScan scan = new VaultScan();
            VaultResult? last = null;
            scan.Run(scan.Ask(), query, new SearchVault[] { new SearchVault(index.root, "Vault", false, index) }, Array.Empty<OpenText>(), result => last = result);
            return last!;
        }

        // Each hit's file and what was hit, in the order found.
        private static string Found(VaultIndex index, string text, bool isPattern = false)
        {
            StringBuilder found = new StringBuilder();
            VaultHit[] hits = Search(index, new TextQuery(text, isPattern: isPattern)).hits;
            for (int i = 0; i < hits.Length; i++)
                found.Append(i > 0 ? "|" : "").Append(Path.GetFileName(hits[i].path)).Append(':').Append(hits[i].line.AsSpan(hits[i].lineStart, hits[i].length));
            return found.ToString();
        }
        #endregion

        // Search D1, D6: written sealed, and read back without reading the vault again.
        [A_XSDActionDependency("VaultIndex.Reopens", "Test")]
        private static IEnumerator<int> Reopens(TestContext t)
        {
            if (!IndexKey.CanKeep)
            {
                t.Check(true, "nowhere to keep a key here");
                yield break;
            }
            Begin();
            Put("one.md", "The **river** runs past the harbour.");
            Put(Path.Combine("sub", "two.md"), "Nothing here.");
            Put("three.txt", "A riverbank.");
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;
            t.Check(Found(index, "river") == "one.md:river|three.txt:river", $"words are found, whole ones first: {Found(index, "river")}");
            t.Check(Found(index, "**river") == "", "and markup is not");
            t.Check(index.reads == 3, $"three files were read: {index.reads}");

            foreach (int n in Closed(IndexPath())) yield return n;
            byte[] bytes = File.ReadAllBytes(IndexPath());
            t.Check(bytes.AsSpan().IndexOf("river"u8) < 0 && bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("river")) < 0 && bytes.AsSpan().IndexOf("one.md"u8) < 0, "no word or name can be read in the index file");
            t.Check(File.ReadAllText(Path.Combine(vault, VaultLock.folderName, ".gitignore")).Contains("Search.*.index"), "git is told to leave it out");

            Put(Path.Combine("sub", "two.md"), "Now the river is here as well.");
            File.Delete(Path.Combine(vault, "three.txt"));
            index = Open();
            foreach (int n in Current(t, index)) yield return n;
            t.Check(index.reads == 1, $"only the changed file is read again: {index.reads}");
            t.Check(Found(index, "river") == "one.md:river|two.md:river", $"and the one that is gone is gone: {Found(index, "river")}");
            foreach (int n in End()) yield return n;
        }

        // A page that fails its seal and a key that is gone: built again.
        [A_XSDActionDependency("VaultIndex.Mends", "Test")]
        private static IEnumerator<int> Mends(TestContext t)
        {
            if (!IndexKey.CanKeep)
            {
                t.Check(true, "nowhere to keep a key here");
                yield break;
            }
            Begin();
            Put("one.md", "The river.");
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;
            foreach (int n in Closed(IndexPath())) yield return n;

            using (FileStream file = new FileStream(IndexPath(), FileMode.Open, FileAccess.ReadWrite))
            {
                // the first page after the root of the empty index: the segment
                file.Position = 64 + 65564 + 100;
                int old = file.ReadByte();
                file.Position--;
                file.WriteByte((byte)(old ^ 0xFF));
            }
            index = Open();
            foreach (int n in Current(t, index)) yield return n;
            t.Check(index.reads == 1 && Found(index, "river") == "one.md:river", $"a damaged index is built again: {index.reads}, {Found(index, "river")}");
            foreach (int n in Closed(IndexPath())) yield return n;

            Directory.Delete(VaultIndex.keyFolder!, true);
            index = Open();
            foreach (int n in Current(t, index)) yield return n;
            t.Check(index.reads == 1 && Found(index, "river") == "one.md:river", "and so is one whose key is gone");
            foreach (int n in End()) yield return n;
        }

        // Search D2: nothing under a password or a lock.
        [A_XSDActionDependency("VaultIndex.SkipsLocked", "Test")]
        private static IEnumerator<int> SkipsLocked(TestContext t)
        {
            Begin();
            Put("open.md", "The river.");
            Put("river.axml", "<Document><Block><Run Text=\"The river\"/></Block></Document>");
            using (PasswordKey key = PasswordKey.Derive("pw", 1024, 1, 1, new byte[16]))
                EncryptedFile.Write(Path.Combine(vault, "river.axml"), key, File.ReadAllBytes(Path.Combine(vault, "river.axml")));
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;
            t.Check(Found(index, "river") == "open.md:river", $"neither the text nor the name of a file with a password: {Found(index, "river")}");

            using (PasswordKey key = PasswordKey.Derive("pw", 1024, 1, 1, new byte[16])) VaultLock.Create(vault, key, VaultLock.NewRecovery());
            for (int i = 0; i < waitTicks && File.Exists(IndexPath()); i++) yield return 1;
            t.Check(VaultIndex.Find(vault) == null && !File.Exists(IndexPath()), "locking the vault deletes its index");
            for (int i = 0; i < waitTicks && VaultLock.isConverting; i++) yield return 1;
            VaultLock.Close(vault);
            foreach (int n in End()) yield return n;
        }

        // Many changes, one after another, put together and written anew; what is found stays what is on disk.
        [A_XSDActionDependency("VaultIndex.Tidies", "Test")]
        private static IEnumerator<int> Tidies(TestContext t)
        {
            Begin();
            for (int i = 0; i < 40; i++) Put($"note{i:00}.md", $"river number {i} apple{i % 5}");
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;

            for (int round = 0; round < 24; round++)
            {
                Put($"note{round:00}.md", $"changed in round {round} harbour");
                if (round % 3 == 0) File.Delete(Path.Combine(vault, $"note{39 - round / 3:00}.md"));
                for (int i = 0; i < waitTicks && Search(index, new TextQuery($"round {round} harbour")).total != 1; i++) yield return 1;
                foreach (int n in Current(t, index)) yield return n;
            }
            t.Check(index.view!.segments.Length <= 10, $"small segments were put together: {index.view!.segments.Length}");
            VaultResult rivers = Search(index, new TextQuery("river number"));
            t.Check(rivers.total == 8 && rivers.fileCount == 8, $"8 untouched notes are left: {rivers.total} in {rivers.fileCount}");
            t.Check(Search(index, new TextQuery("harbour")).total == 24, "and every change is found once");
            foreach (int n in End()) yield return n;
        }

        // Search F2 over the index: the sequences a query is narrowed by never lose a hit a plain look finds.
        [A_XSDActionDependency("VaultIndex.Narrows", "Test")]
        private static IEnumerator<int> Narrows(TestContext t)
        {
            Begin();
            string[] texts = { "abc abcd ABCE", "caf\u00e9 cafes CAFE", "a.b.c (abc)", "color colour", "x1234y 99-88", "\ufb01le file", "aabbcc abbc abc", "tab\tand | pipe" };
            for (int i = 0; i < texts.Length; i++) Put($"t{i}.txt", texts[i]);
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;

            string[] patterns = { "abcd?e?", "colou?r", "caf(e|es)", "a\\.b\\.c", "\\d{4}y", "ab{2}c", "[a-c]+bc", "file", "(?i)CAFE", "abc|cafes", "abcd*", "pipe$", "\\(abc\\)", "99-8+" };
            foreach (string pattern in patterns)
            {
                TextQuery query = new TextQuery(pattern, isPattern: true);
                int plain = 0;
                foreach (string text in texts)
                {
                    List<FindHit> hits = new List<FindHit>();
                    FoldedText folded = query.Fold(text);
                    query.Find(in folded, 0, hits);
                    plain += hits.Count;
                }
                int found = Search(index, query).total;
                t.Check(query.problem == null && plain > 0 && found == plain, $"'{pattern}' finds {found} of {plain}");
            }
            t.Check(new TextQuery("colou?r", isPattern: true).Sequences().Length == 2, "a pattern is narrowed by what it must hold");
            t.Check(new TextQuery("abc|cafes", isPattern: true).Sequences().Length == 0, "and a choice by nothing");
            foreach (int n in End()) yield return n;
        }

        // Search F12.
        [A_XSDActionDependency("VaultIndex.Ranks", "Test")]
        private static IEnumerator<int> Ranks(TestContext t)
        {
            Begin();
            Put("a.md", "cafe\n\nCaf\u00e9\n\ncaf\u00e9s\n\ncaf\u00e9");
            Put("caf\u00e9.md", "tea");
            Put("b.md", "# caf\u00e9\n\ntext");
            Put(Path.Combine("caf\u00e9 house", "c.md"), "nothing");
            VaultIndex index = Open();
            foreach (int n in Current(t, index)) yield return n;

            string found = Found(index, "caf\u00e9");
            t.Check(found == "b.md:caf\u00e9|caf\u00e9 house:caf\u00e9|caf\u00e9.md:caf\u00e9|a.md:caf\u00e9|a.md:caf\u00e9|a.md:Caf\u00e9|a.md:cafe", $"spelling, then whole words, then names and headings: {found}");
            t.Check(Search(index, new TextQuery("cafr")).total == 0, "a misspelling finds nothing");
            foreach (int n in End()) yield return n;
        }
    }
}
