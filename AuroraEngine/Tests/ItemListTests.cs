using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using System.Xml.Linq;

namespace ArctisAurora.Tests
{
    internal static class ItemListTests
    {
        private readonly struct Row : IListItem
        {
            public readonly string id;
            public readonly string title;
            public readonly PaletteRole colour;
            public readonly bool isOpen;

            public object Key => id;

            public Row(string id, string title, PaletteRole colour = PaletteRole.Ink, bool isOpen = false)
            {
                this.id = id;
                this.title = title;
                this.colour = colour;
                this.isOpen = isOpen;
            }
        }

        [A_XSDActionDependency("ItemList.FillsTheRightChild", "Test")]
        private static IEnumerator<int> FillsTheRightChild(TestContext t)
        {
            StackPanelControl list = List("""
                <Template>
                    <Button Height="30" CornerRadius="4" Padding="1,2,3,4" Role="Chrome" onRelease="TestAction">
                        <StackPanel Orientation="Horizontal" Spacing="6">
                            <Icon Width="12" Height="12" Icon="page" Bind="Role=colour"/>
                            <Label FontSize="13" Bind="Text=title"/>
                        </StackPanel>
                    </Button>
                </Template>
                """);
            list.Fill<Row>([new Row("a", "First", PaletteRole.Doc), new Row("b", "Second", PaletteRole.Sheet)]);
            t.Show(list);
            yield return 2;

            t.Check(list.children.Count == 2, "two items make two children");
            ButtonControl button = (ButtonControl)list.children[1];
            StackPanelControl parts = (StackPanelControl)button.children[0];
            IconControl icon = (IconControl)parts.children[0];
            LabelControl label = (LabelControl)parts.children[1];
            t.Check(button.preferredHeight == 30f && button.padding.left == 4f && button.padding.top == 1f, "the button has the size and padding written on it");
            t.Check(button.role == PaletteRole.Chrome && button.onRelease != null, "the button has the role and the action written on it");
            t.Check(parts.orientation == StackPanelControl.Orientation.Horizontal && parts.Spacing == 6f, "the stack has the direction and spacing written on it");
            t.Check(icon.preferredWidth == 12f && icon.iconName == "page" && icon.role == PaletteRole.Sheet, "the icon has its own size and its item's colour");
            t.Check(label.fontSize == 13 && label.text == "Second", "the label has its own size and its item's title");
            t.Check(TextOf(list, 0) == "First", "the first item's title is on the first child");
            t.Check(button.arrangedRect.y == list.arrangedRect.y + 30f, "the second item sits under the first");
        }

        [A_XSDActionDependency("ItemList.KeepsWhatStays", "Test")]
        private static IEnumerator<int> KeepsWhatStays(TestContext t)
        {
            StackPanelControl list = List("""
                <Label Text="Heading"/>
                <Template><Panel Height="20"><Label Bind="Text=title"/></Panel></Template>
                """);
            list.Fill<Row>([new Row("a", "A"), new Row("b", "B"), new Row("c", "C")]);
            t.Show(list);
            yield return 2;

            Control a = (Control)list.children[1];
            Control b = (Control)list.children[2];
            Control c = (Control)list.children[3];
            list.Fill<Row>([new Row("a", "A"), new Row("b", "B"), new Row("c", "C")]);
            t.Check(!list.isMeasureDirty && !list.isArrangeDirty, "the same items again lay nothing out");

            list.Fill<Row>([new Row("a", "A"), new Row("b", "B2"), new Row("c", "C")]);
            t.Check(ReferenceEquals(list.children[2], b) && TextOf(list, 2) == "B2", "a changed item keeps its control and shows the new value");
            t.Check(b.isMeasureDirty && !a.isMeasureDirty && !c.isMeasureDirty, "only the changed item is measured again");
            yield return 2;

            list.AddChild(new LabelControl { text = "Footer" });
            list.Fill<Row>([new Row("c", "C"), new Row("d", "D"), new Row("a", "A")]);
            yield return 2;
            t.Check(list.children.Count == 5, "a removed item's control is gone");
            t.Check(TextOf(list, 0) == "Heading" && TextOf(list, 1) == "Footer", "the container's other children stay ahead of the items");
            t.Check(ReferenceEquals(list.children[2], c) && ReferenceEquals(list.children[4], a), "items that moved keep their controls");
            t.Check(TextOf(list, 3) == "D", "a new item sits where the list puts it");
            t.Check(c.arrangedRect.y < a.arrangedRect.y && b.destroyed, "the screen follows the new order");

            list.Fill<Row>([]);
            yield return 2;
            t.Check(list.children.Count == 2, "no items leaves only the other children");
        }

        [A_XSDActionDependency("ItemList.WhenPicksTemplate", "Test")]
        private static IEnumerator<int> WhenPicksTemplate(TestContext t)
        {
            StackPanelControl list = List("""
                <Template When="isOpen"><Label FontSize="20" Bind="Text=title"/></Template>
                <Template><Label FontSize="10" Bind="Text=title"/></Template>
                """);
            list.Fill<Row>([new Row("a", "A"), new Row("b", "B", isOpen: true)]);
            t.Show(list);
            yield return 2;
            t.Check(SizeOf(list, 0) == 10 && SizeOf(list, 1) == 20, "each item has the template that takes it");

            Control b = (Control)list.children[1];
            list.Fill<Row>([new Row("a", "A", isOpen: true), new Row("b", "B", isOpen: true)]);
            yield return 2;
            t.Check(SizeOf(list, 0) == 20 && TextOf(list, 0) == "A", "an item whose state changed takes its other template in place");
            t.Check(ReferenceEquals(list.children[1], b), "the item whose state did not change keeps its control");
        }

        [A_XSDActionDependency("ItemList.ClickFindsItem", "Test")]
        private static IEnumerator<int> ClickFindsItem(TestContext t)
        {
            StackPanelControl list = List("""<Template><Button Width="80" Height="20"><Label Bind="Text=title"/></Button></Template>""");
            list.Fill<Row>([new Row("a", "A"), new Row("b", "B")]);
            t.Show(list);
            yield return 2;

            string picked = "";
            ((ButtonControl)list.children[1]).RegisterOnRelease(_ =>
            {
                if (ItemList.TryItem(UIEngine.pressTarget, out Row row)) picked = row.id;
                return true;
            });
            yield return t.Click((Control)list.children[1]);
            t.Check(picked == "b", "a click on the second item finds the second item");
            t.Check(!ItemList.TryItem(list, out Row _), "the container itself is no item");
        }

        [A_XSDActionDependency("ItemList.WrongNamesThrow", "Test")]
        private static IEnumerator<int> WrongNamesThrow(TestContext t)
        {
            t.Check(Thrown(() => List("""<Template><Label Bind="Txt=title"/></Template>""")).Contains("'Txt'"), "an attribute the element does not have is named");
            t.Check(Thrown(() => List("""<Template><Label Bind="Text=titel"/></Template>""").Fill<Row>([new Row("a", "A")])).Contains("'titel'"), "a member the item does not have is named");
            t.Check(Thrown(() => List("""<Template><Label Bind="FontSize=title"/></Template>""").Fill<Row>([new Row("a", "A")])).Contains("Row.title"), "a member of the wrong type is named");
            t.Check(Thrown(() => List("""<Template When="title"><Label/></Template>""").Fill<Row>([new Row("a", "A")])).Contains("not a bool"), "When takes a bool");
            t.Check(Thrown(() => List("""<Template When="isOpen"><Label/></Template>""").Fill<Row>([new Row("a", "A")])).Contains("'a'"), "an item no template takes is named");
            t.Check(Thrown(() => List("""<Label Bind="Text=title"/>""")).Contains("outside a <Template>"), "Bind outside a template says so");
            t.Check(Thrown(() => List("""<Panel><Template><Label/></Template></Panel>""")).Contains("cannot hold a <Template>"), "a panel cannot hold a template");
            t.Check(Thrown(() => List("").Fill<Row>([new Row("a", "A")])).Contains("no <Template>"), "a container without a template says so");

            StackPanelControl list = List("""<Template><Label Bind="Text=title"/></Template>""");
            list.Fill<Row>([new Row("a", "A")]);
            t.Check(Thrown(() => list.Fill<Row>([new Row("b", "B"), new Row("b", "B")])).Contains("b"), "two items with one key are refused");
            t.Check(list.children.Count == 1 && TextOf(list, 0) == "A", "a refused Fill leaves the list as it was");
            yield return 1;
        }

        [A_XSDActionDependency("ItemList.PartsAreReused", "Test")]
        private static IEnumerator<int> PartsAreReused(TestContext t)
        {
            PartsControl parts = (PartsControl)Control.Parse(XElement.Parse("""
                <Parts Name="Marks">
                    <Template When="isOpen"><Panel Width="10" Height="20"/></Template>
                    <Template><Label FontSize="12" Bind="Text=title"/></Template>
                </Parts>
                """));
            t.Show(parts);
            yield return 1;

            LayoutRect whole = new LayoutRect(0f, 0f, 200f, 100f);
            LayoutRect place = new LayoutRect(5f, 5f, 50f, 20f);
            Control panel = parts.Next(new Row("a", "A", isOpen: true));
            Control first = parts.Next(new Row("b", "B"));
            Control second = parts.Next(new Row("c", "C"));
            panel.Arrange(place);
            first.Arrange(place);
            second.Arrange(place);
            parts.Settle(whole);
            t.Check(panel is PanelControl && first is LabelControl { text: "B" } && second is LabelControl { text: "C" }, "each item gets a part of the template that takes it");

            Control again = parts.Next(new Row("d", "D"));
            again.Arrange(place);
            parts.Settle(whole);
            t.Check(ReferenceEquals(again, first) && first is LabelControl { text: "D" }, "the next pass takes the same part and fills it again");
            t.Check(parts.children.Count == 3, $"no part is made while one is free: {parts.children.Count}");
            t.Check(first.arrangedRect.width == place.width && second.arrangedRect.width == 0f && panel.arrangedRect.width == 0f, "a part the pass did not take is hidden");

            parts.ScaleBy(2f);
            Control scaled = parts.Next(new Row("e", "E", isOpen: true));
            Control made = parts.Next(new Row("f", "F", isOpen: true));
            parts.Settle(whole);
            t.Check(ReferenceEquals(scaled, panel) && scaled.preferredWidth == 20f, "scaling reaches the parts there are");
            t.Check(!ReferenceEquals(made, panel) && made.preferredWidth == 20f, "and one made afterwards");
            t.Check(Thrown(() => parts.Next(new ColorPart("#000000"))).Contains("isOpen"), "an item without the member When names says so");
        }

        private static StackPanelControl List(string inside) =>
            (StackPanelControl)Control.Parse(XElement.Parse($"<StackPanel Name=\"Rows\" Orientation=\"Vertical\" Width=\"200\">{inside}</StackPanel>"));

        private static string TextOf(StackPanelControl list, int child)
        {
            Control control = (Control)list.children[child];
            while (control is not LabelControl) control = (Control)control.children[^1];
            return ((LabelControl)control).text;
        }

        private static float SizeOf(StackPanelControl list, int child) => ((LabelControl)list.children[child]).fontSize;

        private static string Thrown(Action act)
        {
            try
            {
                act();
                return "";
            }
            catch (Exception e)
            {
                return (e.InnerException ?? e).Message;
            }
        }
    }
}
