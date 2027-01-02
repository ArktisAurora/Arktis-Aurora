---
paths:
  - "**/*Input*.cs"
  - "**/KeyWalker.cs"
  - "**/KeyCaptureControl.cs"
  - "**/Documents/Inputs/**"
---

# Input System — Key Facts

- `InputHandler` is a singleton (`InputHandler.instance`) set up by the pre-renderer bootstrap
  step `InputHandler.LoadInputs` — this is also where `Engine.inputHandler` is assigned,
  so it is never null by the time `Init()` runs
- **Keybinds are XML-driven** — loaded from all `*.axml` files in `Paths.XMLDOCUMENTS_INPUTS`;
  actions are resolved by scanning `[A_XSDActionDependency]` methods across all assemblies
  via reflection and bound as `Action` delegates
- **Keybind groups** — XML files map to named groups, held by the handler's `gestureMatcher`; swap active
  group with `SetActiveKeybindGroup(string)` e.g. per game mode or editor context
- **One ingress for every OS** — a platform backend posts `RawInputEvent`s (Key, Button,
  PointerMove, Scroll, ScrollContact, Text) to `InputHandler.Post`; `Drain()` runs first in
  `ActivateKeybinds()` and applies them in arrival order. `GlfwInput.Wire` is the desktop backend;
  `TouchpadInput` (Win32 HID) posts `ScrollContact`. No GLFW types inside `InputHandler`
- **The UI follows `InputHandler.primaryPointer`** (`PointerState`: id, kind, button masks, taps);
  mouse buttons also still reach the key tracker as `Keys`
- **One keybind for every platform** — maps never name a platform. On a Mac
  (`GestureMatcher.commandIsControl`) Cmd fills any Ctrl modifier or role, and rebind capture records
  Cmd as Ctrl. See `ClaudeMemory/Decisions/input-platform-layer.md`
- **`Keys.AnySymbol`** — special wildcard key; any character key press also fires keybinds
  registered to `AnySymbol`, used for text input listeners
- **Double-click time and held-key repeat are user settings** — `InputSettings.doubleClick.timeout`,
  `InputSettings.keyRepeat.delay` and `.rate`, in seconds
- Mouse and keyboard share the `Keys` enum — mouse buttons are `MouseLeft`, `MouseRight` etc.
