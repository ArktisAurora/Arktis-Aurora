---
paths:
  - "**/Bootstrapper.cs"
  - "**/Shutdown.cs"
  - "**/*.bootstrap.axml"
  - "**/*.shutdown.axml"
---

# Bootstrapper — Key Facts

The XML rework has **landed**. There is no `BootstrapStage` enum and no `[A_BootstrapStage]`
attribute any more; both were replaced by declared phases in `Bootstrap.bootstrap.axml`.
- `Bootstrapper.Load(Paths.BOOTSTRAP)` reflects over all loaded assemblies once, collecting every
  static method tagged `[A_XSDActionDependency(name, "Bootstrap")]` into a name → method map
- `Bootstrap.bootstrap.axml` declares `<Phase Name="…">` elements holding ordered `<Step Action="…"/>`
  entries; the action string is the attribute's name, and `Bootstrapper.RunPhase(name)` invokes
  them **in the order the XML lists them**
- **Execution order is data, not reflection order** — to change what runs when, edit
  `Bootstrap.bootstrap.axml`; there is exactly one phase today, `"Bootstrap"`
- A step whose action name resolves to nothing is logged and skipped, not fatal
- Every bootstrap step returns `bool`. **A step returning `false` halts its phase** — nothing after
  it runs and `RunPhase` returns false. Steps that cannot meaningfully fail return `true`
- Comments in `Bootstrap.bootstrap.axml` mark the pre-renderer / post-renderer boundaries, which is what the
  old `PreGPUAPI` / `PostGPUAPI` stages encoded

# Shutdown — Key Facts

The bootstrap sequence run backwards, and deliberately the same shape — `Shutdown.cs`,
`Shutdown.shutdown.axml`, `[A_XSDActionDependency(name, "Shutdown")]`, `Shutdown.RunPhase(name)`, `bool`
returns that halt a phase.
- **Two phases, and the difference matters.** `Request` may refuse: it is where anything that asks
  the user something lives. `Commit` is past the point of no return and runs against a tree that is
  still live, before any teardown
- **A step that must ask the user returns `false` and re-enters.** It opens its prompt, returns
  false to halt the attempt, and the prompt's callbacks call `Shutdown.Resume()`, which re-runs the
  sequence — one question per attempt, in order. Cancelling simply never resumes, which is what
  leaves the application running. `Shutdown.Request()` starts a *fresh* attempt and clears what a
  previous one remembered
- A `Commit` step returning false is logged and skips the rest of its phase, but the application
  still exits — otherwise one broken handler makes it unquittable
- `Window.Close` on `Engine.primary` calls `Shutdown.Request()`; any other window settles its own
  notes through `NoteActions.SettleWindow` and closes alone
- The OS close request (Alt+F4, taskbar, `WM_CLOSE`) takes the same `Window.Close` path, posted from
  a GLFW close callback; ghost and plain context-menu windows ignore it
