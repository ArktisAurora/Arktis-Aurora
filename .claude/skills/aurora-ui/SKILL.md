---
name: aurora-ui
description: Build UI in Aurora — screens, panels, windows, rows, buttons, lists, new controls and containers, for the engine, Thorium or Carbon — in the `*.ui.axml` format, with C# for behaviour only. Load before adding or changing anything the user sees, before writing or editing a `*.ui.axml`, before creating a class that derives from `Control` or `ContainerControl`, and whenever C# is about to set a size, colour, font size, padding or text on a control.
---

# Building UI in Aurora

Every rule here is hard. Where a rule has a boundary, the rule states it. Existing controls that break a rule
are no example to follow, and they change only when asked. C# written for UI follows `aurora-code` as well. The
reasons are in `Internal/DOCUMENTATION/ClaudeMemory/Decisions/ui-control-rules.md`.

## Rules
1. C# holds behaviour only. What is on screen is written in a `*.ui.axml`.
2. A layout no container can do gets a new container, used from XML. It takes any children and knows nothing of the screen it is for.
3. Every value sits on the element it describes. A label's size, colour and font size are on the `<Label>`.
4. A parent changes a child's position and scale, nothing else. It has no field, property, constructor argument or XML attribute for how a child looks.
5. No `const` in a control. A container takes its numbers from its children's attributes, or from layout attributes of its own such as `Spacing`. A static class may keep the names it looks controls up by as constants.
6. Rows from data are a `<Template>` inside the container, filled with `Fill`. They are not built in C#, and there is no file per row.
7. An item carries data: text, bools for `When`, and names the app already defines, such as a palette role or an icon name. Never a size, a font size or a hex colour, unless the user set it and it is stored in their file.
8. A state that changes how a row is built is another `<Template When="…">`.
9. Motion is a clip or a binding in `*.anim.axml`, named from XML with `Clip`, `HoverClip`, `PressClip` or `StateBinding`.
10. Changing text outside a list is set by the code that owns the data, on the child found by its `Name`.
11. A pane or window the app opens is its own `*.ui.axml`, registered in the app's `*.assets.axml` and built with `Control.ParseXML`.
12. Look up every attribute in the generated schemas. A misspelled one is dropped without an error.
13. Scaling a box leaves its text as it was. Set `FontSize` on the text too.
14. A control made of parts, such as `<Dropdown>`, has them written once, in `AuroraEngine/Data/XML/Documents/UI/Controls.ui.axml`. They are not built in its C#, nor written again where it is used.

`examples.md` beside this file has a right/wrong pair for rules 1–10. Read it before writing the first element.

## Planning budget
Reading for a UI plan stays under about 60k tokens, roughly 150 KB of output. At the limit, stop reading and write the plan, naming what is still unknown.
- The design is one file in `Internal/DOCUMENTATION/Spec/Design/screens/`. Never open the canvas artifact. In a file over 12 KB, grep for the part and `sed` that.
- Design pages, specs, plans and decision notes: `grep -n '^#'`, then `sed` only the sections the change touches.
- The `ui-orientation.md` entry comes before any source file. Source is read by region, never with `cat`.
- One command prints one file or one answer. Output over 12,000 characters is cut off; narrow the command, do not page through the rest.
- No test files and no `aurora-test/writing.md` until the plan is approved.

## Order of work
1. Read what the screen has to look like: its file in `screens/`, and the sections that apply of its page under `Internal/DOCUMENTATION/Spec/Design/` and of `visual-design-language.md` there. With no page for it, the plan says what it looks like. What the design language asks for and the engine cannot do yet goes in the plan too.
2. Pick the elements: `grep -n` the need in `Internal/DOCUMENTATION/ClaudeMemory/Context/ui-orientation.md`. Each entry gives the element's XML name.
3. Write the XML, down to the last size and colour.
4. Write the C#: actions, the item structs, the `Fill` calls, the text that changes.
5. Look at it with a throwaway golden (`aurora-test`, `writing.md`) before saying it is done.

## Finding an attribute
Two generated files, in any app's `Data/XML/Schemas/`. Grep them, never read or edit them.

```bash
grep -n 'attributeGroup name="Control.Attributes"' -A60 Thorium/Data/XML/Schemas/EntityRegistryTypeSchema.xsd   # every element takes these
grep -n 'attributeGroup name="Label.Attributes"' -A12 Thorium/Data/XML/Schemas/UITypeSchema.xsd                # an element's own; follow its ref= for what it inherits
```

- `Name` is in the `Entity.Attributes` group of the first file.
- An element with no attributes of its own, such as `<Panel>` or `<Container>`, has no group and takes the shared ones.
- Palette roles are the `PaletteRole` type in the second file. Icon names are the files in `AuroraEngine/Data/Icons/default/svg`, without the ending.
- A wrong action name, and a wrong name inside `Bind` or `When`, does throw. A new action or element is in the schemas after the app has run once.

## Where a child sits
- `Padding` and `Margin` are `top,right,bottom,left`, or `horizontal,vertical`, or one number for all sides.
- `Width` and `Height` on a `<StackPanel>`, `<WrapPanel>` or `<Dock>` are the least it takes; it grows with its children. On a `<Button>` or `<Panel>` they are exact, and what does not fit is cut off.
- Along a stack, children with `WidthStar` or `HeightStar` share the space the others leave. `WidthStar="1"` on one child puts the ones after it at the right end.
- Across a stack, a child with no size of its own fills it. One with a size sits at the left or top, unless `HorizontalAlignment` or `VerticalAlignment` says otherwise.
- In a box with one child, such as `<Button>` or `<Panel>`, the child takes the size it asks for and is never stretched. `HorizontalPos` and `VerticalPos` place it: 0 is the start, 0.5 the middle and the default, 1 the end.
- A label's text sits at the top left of its box. With a `Width` or `Height` on the label it is centred on that axis, and `HorizontalPos` or `VerticalPos` on the label moves it.
- A row of fixed height with its content in the middle: the height goes on a `<Button>` or `<Panel>`, the stack inside has none, and an icon in it has `VerticalAlignment="Center"`.
- Space at the sides of a child in a vertical stack is `Padding` on the child, not `Margin`.
- Things on top of one another go in an `<Overlay>`. A child with `HorizontalAlignment="Stretch"` or `VerticalAlignment="Stretch"` fills it on that axis; any other keeps its size and sits at its `HorizontalPos` and `VerticalPos`.
- An `<Icon>`'s `Width` and `Height` are the drawing. The box it takes up is 76/62 of that: 14 takes 17.16.
- A box under 12 px wide or high is drawn, but what is in it is not.

## A list from data
- The container is a `<StackPanel>`, `<WrapPanel>`, `<Container>` or one of your own that keeps `AddChild` as it is. For a list that scrolls, put it inside a `<Scrollable>`.
- `<Template>` holds one root element. `Bind="Attribute=member, Attribute=member"` goes on the element that shows the value; the member's type is the attribute's type, nothing is converted.
- Templates are tried in the order written, so the one without `When` goes last.
- The item is a `readonly struct` that implements `IListItem`. `Key` is what stays the same when the item changes: a path, an id. No two items in a list have the same one.
- `Fill` takes the whole list every time. Call it again after any change; never add or remove rows yourself.
- A click finds its item with `ItemList.TryItem(UIEngine.pressTarget, out RowItem item)`. That works from a button inside the row too, and the row's own action does not run then.
- An action that fills the list it was clicked in does it through `Engine.Post`, and so does a callback from another thread.

## A canvas
- A control that works out where each thing goes, such as a chart or a sheet, has one `<Parts>` per kind of thing it draws. A later one is drawn over an earlier.
- `<Parts>` holds `<Template>`s like a list's. The control takes a part with `Next(item)`, or `Next()` when nothing is bound, places it with `Arrange`, and calls `Settle(rect)` once per `ArrangeCore`. What was not taken is hidden and used again later.
- Its measures (a row's height, a line's width, how near a press counts) are XML attributes of the control.
- A size that comes from the user's file, such as a column's width, is bound like any other value. A colour of theirs is bound to `ColorHex`, over a `ColorHex` written on the element.

## A new container
- Only when the containers there are cannot do it together, one inside another.
- It goes in `AuroraEngine/Core/UI/Containers` if another app could use it, otherwise in the app's `Editor/CustomControls`.
- It derives from `ContainerControl`, carries `[A_XSDType("Name", "UI")]`, and overrides `MeasureCore` and `ArrangeCore`.
- Its XML attributes describe the arrangement: a gap, a step, a direction, a limit.
- It reads each child's `DesiredSize` and `margin`, and skips a `hidden` child.

## A control made of parts
- Its element in `Controls.ui.axml` holds its own attributes and its parts. An attribute written where the control is used replaces the one there.
- Its constructor calls `ControlParts.Build(this)`, then finds the parts it works with by name. The names start with the control's: `Dropdown.Caption`.
- Parts that repeat with the data are `<Template>`s in that element, as in `<Switch>`.
- `<Slider>` is not in the file: its track and thumb are the children written in it, the thumb last.

## A new document
- `<App>/Data/XML/Documents/UI/<Name>.ui.axml`, and one line in `<App>/Data/XML/Assets/<App>Assets.assets.axml`:
  `<Asset Type="UIDocumentAsset" Name="name" Source="XML/Documents/UI/Name.ui.axml"/>`
- A window's root element is `<WindowRoot>`. A pane's is whatever control the pane is, with its size on it, and the code that opens the pane adds it to its host.
- Code finds a child from the root `Control.ParseXML` returned, or from a window's `ui.uiRoot`. A pane that can be open in several windows is looked for in each of `Engine.windows`.

## Before calling it done
- Every attribute written was found in a schema (rule 12).
- The C# in the diff sets no size, colour, font size, padding, margin, corner or alpha on a control.
- No class in the diff derives from `Control` and holds a `const` or a value meant for a child.
- A picture of it was looked at.
