using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.Users;
using System.Globalization;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Planner
{
    // <Planner Name NameWidth Archive Show OnTop Color><Category Id Name Color Width/><Ticket Id Name Category Color Start End AllDay TimeZone Creator Created Order Follows Done><Description/><Assignee User/><Attachment Kind Side Minutes/></Ticket><Archive><Ticket/></Archive></Planner>
    public static class PlannerXml
    {
        // the attributes read here; any other is kept as it came
        private static readonly string[] plannerAttributes = { "Name", "NameWidth", "Show", "OnTop", "Color" };
        private static readonly string[] categoryAttributes = { "Id", "Name", "Color", "Width" };
        private static readonly string[] ticketAttributes = { "Id", "Name", "Category", "Color", "Start", "End", "AllDay", "TimeZone", "Creator", "Created", "Order", "Follows" };

        private const string dayFormat = "yyyy-MM-dd";
        private const string timeFormat = "yyyy-MM-ddTHH:mm";

        public static PlannerDocument Load(string path, PasswordKey? key = null)
        {
            PlannerDocument document = Parse(EncryptedFile.LoadXml(path, LoadOptions.PreserveWhitespace, ref key).Root ?? throw new Exception($"Planner '{path}' is empty."));
            document.encryption = key;
            return document;
        }

        public static void Save(PlannerDocument document, string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            VaultFiles.SaveXml(new XDocument(new XDeclaration("1.0", "utf-8", null), ToXml(document)), path, document.encryption, null);
        }

        #region ---- read ----
        public static PlannerDocument Parse(XElement root)
        {
            PlannerDocument document = new PlannerDocument { name = (string?)root.Attribute("Name") };
            if (float.TryParse((string?)root.Attribute("NameWidth"), NumberStyles.Float, CultureInfo.InvariantCulture, out float nameWidth))
                document.nameWidth = nameWidth;
            document.list = new NoteListSettings
            {
                show = (string?)root.Attribute("Show"),
                onTop = (string?)root.Attribute("OnTop"),
                color = (string?)root.Attribute("Color")
            };
            bool hasArchiveTime = Named((string?)root.Attribute("Archive"), out document.archiveTime);
            KeepAttributes(root, plannerAttributes, hasArchiveTime ? "Archive" : null, document.extraAttributes);

            foreach (XElement element in root.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "Category":
                        PlannerCategory category = new PlannerCategory
                        {
                            id = Id(element, "Id") ?? Guid.NewGuid(),
                            name = (string?)element.Attribute("Name") ?? "",
                            colorHex = Color(element) ?? PlannerDocument.defaultColor,
                            width = float.TryParse((string?)element.Attribute("Width"), NumberStyles.Float, CultureInfo.InvariantCulture, out float width)
                                ? width : PlannerCategory.defaultWidth
                        };
                        KeepAttributes(element, categoryAttributes, null, category.extraAttributes);
                        document.categories.Add(category);
                        break;
                    case "Archive" when document.archiveRest == null:
                        ReadArchive(element, document);
                        break;
                    case "Ticket":
                        if (ReadTicket(element) is PlannerTicket ticket) document.tickets.Add(ticket);
                        else document.extra.Add(new XElement(element));
                        break;
                    default:
                        document.extra.Add(new XElement(element));
                        break;
                }
            }

            if (document.categories.Count == 0)
                document.categories.Add(new PlannerCategory { name = "General" });
            return document;
        }

        // The archive's tickets; whatever else it holds stays in archiveRest.
        private static void ReadArchive(XElement element, PlannerDocument document)
        {
            XElement rest = new XElement(element.Name, element.Attributes());
            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName == "Ticket" && ReadTicket(child) is PlannerTicket ticket)
                {
                    ticket.archived = true;
                    document.tickets.Add(ticket);
                }
                else rest.Add(new XElement(child));
            }
            document.archiveRest = rest;
        }

        // The archive time an attribute names; EndOfDay and false for anything else.
        private static bool Named(string? text, out ArchiveTime time)
        {
            time = text == nameof(ArchiveTime.Ticked) ? ArchiveTime.Ticked : ArchiveTime.EndOfDay;
            return text is nameof(ArchiveTime.Ticked) or nameof(ArchiveTime.EndOfDay);
        }

        // Copies the attributes that are neither known nor the one also read here.
        private static void KeepAttributes(XElement element, string[] known, string? alsoRead, List<XAttribute> kept)
        {
            foreach (XAttribute attribute in element.Attributes())
            {
                if (attribute.IsNamespaceDeclaration && attribute.Name.LocalName == "xmlns") continue;
                if (attribute.Name.Namespace == XNamespace.None
                    && (attribute.Name.LocalName == alsoRead || Array.IndexOf(known, attribute.Name.LocalName) >= 0)) continue;
                kept.Add(new XAttribute(attribute));
            }
        }

        // A start and an end, an end alone, or neither; false when what is there cannot be read.
        internal static bool ReadTime(XElement element, out TimeRange time)
        {
            time = default;
            bool allDay = (string?)element.Attribute("AllDay") == "true";
            string? timeZone = (string?)element.Attribute("TimeZone");
            bool hasStart = element.Attribute("Start") != null;
            if (!hasStart && element.Attribute("End") == null)
            {
                time = new TimeRange(default, default, false, timeZone, TimeShape.None);
                return true;
            }

            if (Time(element, "End") is not DateTime end) return false;
            if (!hasStart)
            {
                if (allDay && end < DateTime.MinValue.AddDays(1)) return false;
                time = TimeRange.Due(end, allDay, timeZone);
                return true;
            }

            if (Time(element, "Start") is not DateTime start) return false;
            time = new TimeRange(start, end < start ? start : end, allDay, timeZone);
            return true;
        }

        // Null when the ticket's time cannot be read.
        private static PlannerTicket? ReadTicket(XElement element)
        {
            if (!ReadTime(element, out TimeRange time)) return null;

            PlannerTicket ticket = new PlannerTicket
            {
                id = Id(element, "Id") ?? Guid.NewGuid(),
                name = (string?)element.Attribute("Name") ?? "",
                categoryId = Id(element, "Category") ?? Guid.Empty,
                colorHex = Color(element),
                time = time,
                creator = (string?)element.Attribute("Creator") is string creator ? User.Named(creator) : null,
                created = Time(element, "Created"),
                order = int.TryParse((string?)element.Attribute("Order"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int order) ? order : 0,
                follows = Id(element, "Follows"),
                done = Time(element, "Done")
            };
            KeepAttributes(element, ticketAttributes, ticket.done != null ? "Done" : null, ticket.extraAttributes);

            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName == "Description")
                    ticket.description = child.Value;
                else if (child.Name.LocalName == "Assignee" && (string?)child.Attribute("User") is string user && user.Length > 0)
                    ticket.assignees.Add(User.Named(user));
                else if (child.Name.LocalName == "Attachment" && ReadAttachment(child) is PlannerAttachment attachment)
                    ticket.attachments.Add(attachment);
                else ticket.extra.Add(new XElement(child));
            }
            return ticket;
        }

        // Null without a kind and a readable length.
        private static PlannerAttachment? ReadAttachment(XElement element)
        {
            if ((string?)element.Attribute("Kind") is not { Length: > 0 } kind) return null;
            if (!int.TryParse((string?)element.Attribute("Minutes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) || minutes <= 0) return null;
            return new PlannerAttachment(kind, (string?)element.Attribute("Side") != "After", TimeSpan.FromMinutes(minutes));
        }

        private static Guid? Id(XElement element, string attribute) =>
            Guid.TryParse((string?)element.Attribute(attribute), out Guid id) ? id : null;

        internal static DateTime? Time(XElement element, string attribute) =>
            DateTime.TryParse((string?)element.Attribute(attribute), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : null;

        // A colour as #RRGGBB or RRGGBB; anything else is dropped.
        private static string? Color(XElement element)
        {
            string? color = (string?)element.Attribute("Color");
            if (color == null) return null;
            string digits = color.StartsWith('#') ? color[1..] : color;
            return digits.Length == 6 && digits.All(char.IsAsciiHexDigit) ? color : null;
        }
        #endregion

        #region ---- write ----
        public static XElement ToXml(PlannerDocument document)
        {
            XElement root = new XElement("Planner");
            if (document.name != null) root.SetAttributeValue("Name", document.name);
            if (document.nameWidth != PlannerDocument.defaultNameWidth)
                root.SetAttributeValue("NameWidth", document.nameWidth.ToString(CultureInfo.InvariantCulture));
            if (document.archiveTime != ArchiveTime.EndOfDay) root.SetAttributeValue("Archive", document.archiveTime.ToString());
            root.SetAttributeValue("Show", document.list.show);
            root.SetAttributeValue("OnTop", document.list.onTop);
            root.SetAttributeValue("Color", document.list.color);
            WriteKept(root, document.extraAttributes);

            foreach (PlannerCategory category in document.categories)
            {
                XElement element = new XElement("Category",
                    new XAttribute("Id", category.id),
                    new XAttribute("Name", category.name),
                    new XAttribute("Color", category.colorHex));
                if (category.width != PlannerCategory.defaultWidth)
                    element.SetAttributeValue("Width", category.width.ToString(CultureInfo.InvariantCulture));
                WriteKept(element, category.extraAttributes);
                root.Add(element);
            }

            foreach (PlannerTicket ticket in document.tickets)
                if (!ticket.archived) root.Add(TicketElement(ticket));

            List<PlannerTicket> archived = document.DoneTickets(true);
            if (archived.Count > 0 || document.archiveRest != null)
            {
                XElement archive = document.archiveRest == null ? new XElement("Archive") : new XElement("Archive", document.archiveRest.Attributes());
                for (int i = archived.Count - 1; i >= 0; i--)
                    archive.Add(TicketElement(archived[i]));
                if (document.archiveRest != null) archive.Add(document.archiveRest.Elements());
                root.Add(archive);
            }

            root.Add(document.extra.Select(e => new XElement(e)));
            return root;
        }

        private static XElement TicketElement(PlannerTicket ticket)
        {
            XElement element = new XElement("Ticket",
                new XAttribute("Id", ticket.id),
                new XAttribute("Name", ticket.name),
                new XAttribute("Category", ticket.categoryId));
            element.SetAttributeValue("Color", ticket.colorHex);
            WriteTime(element, ticket.time);
            element.SetAttributeValue("Creator", ticket.creator?.name);
            element.SetAttributeValue("Created", ticket.created?.ToString("s", CultureInfo.InvariantCulture));
            if (ticket.order != 0) element.SetAttributeValue("Order", ticket.order.ToString(CultureInfo.InvariantCulture));
            element.SetAttributeValue("Follows", ticket.follows);
            element.SetAttributeValue("Done", ticket.done?.ToString("s", CultureInfo.InvariantCulture));
            WriteKept(element, ticket.extraAttributes);

            if (ticket.description.Length > 0) element.Add(new XElement("Description", ticket.description));
            foreach (User assignee in ticket.assignees)
                element.Add(new XElement("Assignee", new XAttribute("User", assignee.name)));
            foreach (PlannerAttachment attachment in ticket.attachments)
                element.Add(new XElement("Attachment",
                    new XAttribute("Kind", attachment.kind),
                    new XAttribute("Side", attachment.before ? "Before" : "After"),
                    new XAttribute("Minutes", ((int)attachment.duration.TotalMinutes).ToString(CultureInfo.InvariantCulture))));
            foreach (XElement kept in ticket.extra) element.Add(new XElement(kept));
            return element;
        }

        internal static void WriteTime(XElement element, in TimeRange time)
        {
            string format = time.allDay ? dayFormat : timeFormat;
            if (time.shape == TimeShape.Range) element.SetAttributeValue("Start", time.start.ToString(format, CultureInfo.InvariantCulture));
            if (time.shape != TimeShape.None) element.SetAttributeValue("End", time.end.ToString(format, CultureInfo.InvariantCulture));
            if (time.shape != TimeShape.None && time.allDay) element.SetAttributeValue("AllDay", "true");
            element.SetAttributeValue("TimeZone", time.timeZone);
        }

        // Adds the kept attributes the element does not have by now.
        private static void WriteKept(XElement element, List<XAttribute> kept)
        {
            for (int i = 0; i < kept.Count; i++)
                if (element.Attribute(kept[i].Name) == null) element.Add(new XAttribute(kept[i]));
        }
        #endregion
    }
}
