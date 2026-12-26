using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Sheets;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Notes
{
    // Note links follow a note renamed on disk and a heading whose text changed: in open notes and in the files.
    public static class NoteLinks
    {
        // How the host lists the notes in the vault of a note.
        public static Func<string?, IEnumerable<string>>? vaultNotes;

        // a note link in a file: a <Run> tag carrying Link, its Link and Text attributes, and [[target|alias]] outside ![[
        private static readonly Regex xmlRun = new Regex(@"<Run\b[^>]*\sLink=""[^""]*""[^>]*>");
        private static readonly Regex xmlAttribute = new Regex(@"(\s(Link|Text)="")([^""]*)("")");
        private static readonly Regex mdLink = new Regex(@"(?<!!)\[\[([^\[\]|]+)((?:\|[^\[\]]*)?)\]\]");

        // a picture in a file: a <Run> tag's Image, and in Markdown ![](path) or an <img> tag's src
        private static readonly Regex xmlPicture = new Regex(@"(<Run\b[^>]*?\sImage="")([^""]*)("")");
        private static readonly Regex mdPicture = new Regex(@"(!\[[^\[\]]*\]\()(<[^<>]*>|[^()\s]*)(\))");
        private static readonly Regex htmlPicture = new Regex(@"(<img\b[^>]*?\ssrc="")([^""]*)("")", RegexOptions.IgnoreCase);

        // Links naming the note by its old name or path name it by its new one. A moved file's links take what follow
        // answers for a file and a name part written in it instead.
        public static void Renamed(string oldPath, string newPath, IEnumerable<string> notes, Func<string, string, string?>? follow = null)
        {
            string oldFull = Path.GetFullPath(oldPath).Replace('\\', '/');
            string newName = Path.GetFileNameWithoutExtension(newPath);

            Rewrite(notes, "Update links in", (note, target) =>
            {
                int hash = target.IndexOf('#');
                string name = hash < 0 ? target : target[..hash];
                if (name.Trim().Length == 0) return null;
                if (follow != null) return follow(note, name) is string followed ? followed + (hash < 0 ? string.Empty : target[hash..]) : null;
                if (!Names(name, oldFull)) return null;

                int slash = name.LastIndexOf('/');
                return (slash < 0 ? newName : name[..(slash + 1)] + newName) + (hash < 0 ? string.Empty : target[hash..]);
            });
        }

        // Links to a heading of the note follow its new text.
        public static void HeadingRenamed(string notePath, string oldHeading, string newHeading)
        {
            if (vaultNotes == null) return;

            string full = Path.GetFullPath(notePath).Replace('\\', '/');
            string wanted = oldHeading.Trim();

            Rewrite(vaultNotes(notePath), "Update links in", (note, target) =>
            {
                int hash = target.IndexOf('#');
                if (hash < 0 || !target[(hash + 1)..].Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase)) return null;

                string name = target[..hash];
                bool here = name.Trim().Length == 0
                    ? string.Equals(Path.GetFullPath(note).Replace('\\', '/'), full, StringComparison.OrdinalIgnoreCase)
                    : Names(name, full);
                return here ? name + "#" + newHeading.Trim() : null;
            });
        }

        // Points a note's pictures, written from the folder it was in, at the same files from the folder it is in now.
        public static void MovePictures(string note, string oldFolder)
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(note))!;
            if (TabViewControl.FindOpenDocument(note, out _) is TabItemControl item
                && TabViewControl.EditorOf(item)?.session?.document.encryption is PasswordKey key)
            {
                if (EncryptedFile.TryRead(note, key, out byte[] plain) && SheetLinks.Rewritten(plain, false, Moved) is byte[] changed)
                    EncryptedFile.Write(note, key, changed);
                return;
            }
            SheetLinks.RewriteFile(note, "Update pictures in", Moved);

            string? Moved(string text, bool markdown)
            {
                string moved = markdown
                    ? htmlPicture.Replace(mdPicture.Replace(text, match => MovedMarkdown(match, oldFolder, folder)), match => MovedMarkdown(match, oldFolder, folder))
                    : xmlPicture.Replace(text, match =>
                    {
                        string source = XElement.Parse($"<a v=\"{match.Groups[2].Value}\"/>").Attribute("v")!.Value;
                        return match.Groups[1].Value + SheetLinks.Escaped(MovedPicture(source, oldFolder, folder)) + match.Groups[3].Value;
                    });
                return moved == text ? null : moved;
            }
        }

        private static string MovedMarkdown(Match match, string from, string to)
        {
            string written = match.Groups[2].Value;
            bool isBracketed = written.StartsWith('<');
            string source = isBracketed ? written[1..^1] : Uri.UnescapeDataString(written);
            string moved = MovedPicture(source, from, to);
            if (moved == source) return match.Value;

            moved = isBracketed ? "<" + moved + ">"
                : moved.Replace("%", "%25").Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29");
            return match.Groups[1].Value + moved + match.Groups[3].Value;
        }

        // A web or absolute path stays as it is.
        private static string MovedPicture(string source, string from, string to) =>
            source.Length == 0 || source.Contains("://") || source.StartsWith("data:") || Path.IsPathRooted(source) ? source
                : Path.GetRelativePath(to, Path.GetFullPath(Path.Combine(from, source))).Replace('\\', '/');

        // Whether a link's name part points at the note at full: its bare name, or a path ending with or without the extension.
        public static bool Names(string name, string full)
        {
            string n = name.Trim().Replace('\\', '/');
            string bare = full[..^Path.GetExtension(full).Length];
            return bare.EndsWith("/" + n, StringComparison.OrdinalIgnoreCase) || full.EndsWith("/" + n, StringComparison.OrdinalIgnoreCase);
        }

        private static void Rewrite(IEnumerable<string> notes, string prompt, Func<string, string, string?> rename)
        {
            foreach (string note in notes)
            {
                Func<string, string?> inNote = target => rename(note, target);
                if (TabViewControl.FindOpenDocument(note, out _) is TabItemControl item)
                    TabViewControl.EditorOf(item)?.RenameNoteLinks(inNote);
                SheetLinks.RewriteFile(note, prompt, (text, markdown) => RenamedText(text, markdown, inNote));
            }
        }

        // A note's text with its links renamed, and a run's text where it showed the old target; null when nothing changed.
        private static string? RenamedText(string text, bool markdown, Func<string, string?> rename)
        {
            bool any = false;
            string rewritten = markdown
                ? mdLink.Replace(text, match =>
                {
                    if (rename(match.Groups[1].Value) is not string renamed) return match.Value;
                    any = true;
                    return "[[" + renamed + match.Groups[2].Value + "]]";
                })
                : xmlRun.Replace(text, run =>
                {
                    string? link = null, shown = null;
                    foreach (Match attribute in xmlAttribute.Matches(run.Value))
                    {
                        string value = XElement.Parse($"<a v=\"{attribute.Groups[3].Value}\"/>").Attribute("v")!.Value;
                        if (attribute.Groups[2].Value == "Link") link = value;
                        else shown = value;
                    }
                    if (link == null || rename(link) is not string renamed) return run.Value;

                    any = true;
                    return xmlAttribute.Replace(run.Value, attribute =>
                        attribute.Groups[2].Value == "Link" || shown == link
                            ? attribute.Groups[1].Value + SheetLinks.Escaped(renamed) + attribute.Groups[4].Value
                            : attribute.Value);
                });
            return any ? rewritten : null;
        }
    }
}
