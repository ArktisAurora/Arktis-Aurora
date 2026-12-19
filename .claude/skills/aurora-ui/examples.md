# Right and wrong

## A button with text — rules 1, 3, 4, 5, 9

```csharp
// WRONG - the button holds its label's values, and the look is in C#
[A_XSDType("SaveButton", "UI")]
public sealed class SaveButtonControl : ButtonControl
{
    private const float TextSize = 13f;
    private const float IconSide = 14f;

    [A_XSDElementProperty("TextColorHex", "UI")]
    public string textColorHex = "#23221E";

    public SaveButtonControl()
    {
        AddChild(new LabelControl { text = "Save", fontSize = TextSize, colorHex = textColorHex });
    }
}
```

```xml
<!-- RIGHT - no class; each value is on its own element -->
<Button Height="28" Padding="0,12,0,12" CornerRadius="4" Role="Field" EdgeRole="Accent" StateBinding="chrome-press" onRelease="Settings.Save">
	<StackPanel Orientation="Horizontal" Spacing="6">
		<Icon Width="14" Height="14" VerticalAlignment="Center" Icon="page" Role="Doc"/>
		<Label Text="Save" FontSize="13"/>
	</StackPanel>
</Button>
```

## A list from data — rules 6, 7, 8

```csharp
// WRONG - the row is built in C#, and the item carries looks
foreach (RecentFile file in files)
{
    ButtonControl row = new ButtonControl { preferredHeight = 28f, colorHex = file.rowColorHex };
    row.AddChild(new LabelControl { text = file.name, fontSize = file.isMissing ? 12 : 13 });
    rows.AddChild(row);
}
```

```xml
<!-- RIGHT -->
<Scrollable HeightStar="1" ScrollDirection="Vertical">
	<StackPanel Name="RecentRows" Orientation="Vertical" Spacing="2">
		<Template When="isMissing">
			<Panel Height="28" Padding="0,8,0,8">
				<StackPanel Orientation="Horizontal" Spacing="8" HorizontalPos="0">
					<Icon Width="16" Height="16" VerticalAlignment="Center" Icon="page-dashed" Role="MutedInk"/>
					<Label FontSize="13" Role="MutedInk" Bind="Text=name"/>
				</StackPanel>
			</Panel>
		</Template>
		<Template>
			<Button Height="28" Padding="0,8,0,8" CornerRadius="4" Role="Field" onRelease="Recent.Open">
				<StackPanel Orientation="Horizontal" Spacing="8" HorizontalPos="0">
					<Icon Width="16" Height="16" VerticalAlignment="Center" Bind="Icon=icon, Role=colour"/>
					<Label FontSize="13" Bind="Text=name"/>
				</StackPanel>
			</Button>
		</Template>
	</StackPanel>
</Scrollable>
```

```csharp
// One document in the recent list.
public readonly struct RecentItem : IListItem
{
    public readonly string path;
    public readonly string name;
    public readonly string icon;
    public readonly PaletteRole colour;
    public readonly bool isMissing;

    public object Key => path;

    public RecentItem(string path, string icon, PaletteRole colour)
    {
        this.path = path;
        name = Path.GetFileNameWithoutExtension(path);
        this.icon = icon;
        this.colour = colour;
        isMissing = !File.Exists(path);
    }
}

// once, when the document is built
Control root = Control.ParseXML("recent");
rows = (ContainerControl)root.FindByName("RecentRows");

// on every change, with the whole list
rows.Fill<RecentItem>(items);

[A_XSDActionDependency("Recent.Open", "UI", "Opens the document of the clicked row")]
public static void OpenRecent()
{
    if (ItemList.TryItem(UIEngine.pressTarget, out RecentItem item)) Open(item.path);
}
```

## A layout no container can do — rules 2, 4, 5

```csharp
// WRONG - made for one screen, sizes and colours its children, holds their numbers
public sealed class AssigneeStackControl : ContainerControl
{
    private const float AvatarSide = 24f;
    private const float Overlap = 8f;

    public void SetAssignees(string[] initials)
    {
        foreach (string name in initials) AddChild(new PanelControl { preferredWidth = AvatarSide, colorHex = "#E3E1D9" });
    }
}
```

```csharp
// RIGHT - arranges any children by one layout attribute
// Children on top of each other, each a step further right than the one before it.
[A_XSDType("Overlap", "UI")]
public sealed class OverlapControl : ContainerControl
{
    [A_XSDElementProperty("Step", "UI", "How far right of the one before it each child starts, in pixels.")]
    public float Step
    {
        get => field;
        set
        {
            field = value;
            InvalidateLayout();
        }
    }

    protected override Vector2 MeasureCore(Vector2 availableSize)
    {
        Vector2 size = Vector2.Zero;
        float left = 0f;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not Control { hidden: false } child) continue;

            Vector2 box = child.Measure(availableSize);
            size.X = MathF.Max(size.X, left + box.X + child.margin.totalHorizontal);
            size.Y = MathF.Max(size.Y, box.Y + child.margin.totalVertical);
            left += Step;
        }

        arrange.desired = size;
        SetFlag(ArrangeFlags.MeasureDirty, false);
        return size;
    }

    protected override void ArrangeCore(LayoutRect finalRect)
    {
        WriteArranged(finalRect);
        float left = finalRect.x;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not Control { hidden: false } child) continue;

            Vector2 box = child.DesiredSize;
            child.Arrange(new LayoutRect(left + child.margin.left, finalRect.y + child.margin.top, box.X, box.Y));
            left += Step;
        }
        SetFlag(ArrangeFlags.ArrangeDirty, false);
    }
}
```

```xml
<Overlap Name="Assignees" Step="16" HorizontalAlignment="Left">
	<Template>
		<Panel Width="24" Height="24" CornerRadius="12" EdgeThickness="1,1,1,1" EdgeRole="Ground" Bind="Role=colour">
			<Label FontSize="10" Bind="Text=initials"/>
		</Panel>
	</Template>
</Overlap>
```

## Text that changes — rule 10

```csharp
// WRONG - the bar passes its label's text through
public string StatusText { set => status.text = value; }
```

```xml
<!-- RIGHT -->
<Label Name="WordCount" FontSize="11" Role="MutedInk"/>
```

```csharp
((LabelControl)root.FindByName("WordCount")).text = $"{words} words";
```
