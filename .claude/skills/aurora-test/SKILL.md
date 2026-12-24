---
name: aurora-test
description: Run Aurora's in-engine tests and get pass/fail back with one command, `_Build/test.sh` — named suites or tests, only what changed (`--new`), or everything — and approve golden images without a rerun (`--approve`). Also the entry point for writing a test or suite, golden-image checks, looking at what the app draws, and driving a running app through `--send` instead of SetCursorPos, keybd_event, SendKeys or capture.ps1 — those are in this skill's writing.md.
---

# Running Aurora's tests

```bash
bash _Build/test.sh --new Sheet Planner     # after a change: new and edited tests, plus the suites that cover it
bash _Build/test.sh EditingBar.Looks 'Sheet.Paste*'   # single tests, a prefix
bash _Build/test.sh --failed                # what failed or was new in the last run
bash _Build/test.sh --approve [name…]       # the last run's pictures become the goldens; no build, no launch
bash _Build/test.sh                         # everything: checkpoints only
```

- **`--new`** is every test whose method, class helpers, suite line or goldens differ from when it last passed
  (`%TEMP%\aurora-test\passed-<App>.txt`; with no record that is all of them). It does not see engine changes or
  helpers in other files: name the suites that cover those. `Perf` is never in it.
- **`--approve`** takes every failed or new picture of the last run, or those of a suite, a test or `<Test>.<Shot>`.
  Look at each `actual.png` first. It refuses a picture whose golden changed after the run, and a throwaway's.
- A full run splits its suites over 3 processes, each with its own settings, user data and results folder;
  `--jobs=n` sets the number for any run. `--baseline` and `Perf` always run in one.
- Builds Debug, runs Thorium (Carbon when `Thorium/` is absent; `--app=Name` picks one, `--app=all` runs Thorium then
  Carbon) and prints only what is not expected. The last line is
  `U unexpected; N passed, M failed, K skipped, J new — <results.axml>`. **`0 unexpected` is the pass**, whatever M says.
- `FAIL` is a new failure, `CHANGED` a known one failing differently, `FIXED` a known one that passes now, `new error:`
  an error kind not seen before. Known ones are in `<App>/test-failures.txt` and `<App>/test-baseline.txt`. Never
  compare runs by hand.
- `[Vulkan]` lines are printed too, and stop the work (CLAUDE.md §10).
- A full run with `--baseline` records its failures and error kinds as the known ones. Only after a `FIXED`, or when the
  user accepts a new one: it hides whatever fails at that moment.
- Exit code = unexpected entries; 254 = the run died, see `aurora-debug`; 255 = the build failed or a bad argument.
- That output is the whole answer. Open the log (`%TEMP%\aurora-test\run.txt`, or `run-<App>.txt`) only when the run died.
- A pass earns **test-verified** on `aurora-verify`'s ladder; a passing golden **golden-verified**.

## Keep it cheap

A step costs the whole conversation again, however small its output. Testing at 300k of context is expensive because
of the number of steps, not the runs.

- **`--new` plus the covering suites, once, last** (CLAUDE.md §4): after `aurora-codereview` and its fixes.
- **Everything only at a checkpoint:** before a commit, a ship or a `--baseline`, or when the user asks. If something
  is fixed after that, run `--failed` or the suites that cover it, not everything.
- **Batch the reads.** One command that greps every signature a test needs, then write the whole test, then run it.
- **Timings only when the plan names them**, through `aurora-perf`. A bare run leaves the `Perf` suite out.
- Run a full suite in the background and go on with work that does not touch the source.

## Before and after pictures

For a change that must not alter how something looks, or must alter only some of it:

1. Before the first edit, give the `aurora-shots` agent the screens and states that could change. It writes one
   `Throwaway<Topic>` suite, saves its pictures and reports where they are. Few states and a small context: do it
   yourself with `writing.md`.
2. Look at two or three of the pictures. A wrong "before" makes the comparison worthless.
3. After the change and the review: `bash _Build/test.sh Throwaway<Topic> --against=<name>`. It lists only the
   pictures that differ. Read those, not the rest.
4. **Keep the throwaway suite until every edit is finished**, then `bash _Build/test.sh --drop=Throwaway<Topic>`, then
   the run above.

`--save=<name>` and `--against=<name>` use `%TEMP%\aurora-test\shots\<App>\<name>`; saving again replaces the set, so
use a name of your own. They see the pictures a run writes, which a golden that passes does not.

## Linux (cloud container)

The same command works; `test.sh` builds `Thorium.csproj` alone and runs it under Xvfb on Mesa lavapipe. A fresh
container needs, once:

```bash
apt-get install -y dotnet-sdk-10.0 mesa-vulkan-drivers libvulkan1 libglfw3 xvfb vulkan-validationlayers libminizip1t64
```

- The log is `/tmp/aurora-test/run.txt`.
- The known failures are Windows ones: here every `FAIL` line prints and the exit code is the failed entries.
- Goldens fail on lavapipe (51 today: edges, 1–3 level flat deltas, dots at TeX spaces) — they were approved on a Windows GPU. Read only
  non-golden `FAIL` lines. A golden that is lighter all over is a colour-space bug, not lavapipe — check the
  swapchain format.
- Linux runs are test-verified for Linux only; Windows stays builds-clean until run there.

## Everything else

Read `writing.md` in this folder before writing a test or suite, reading or approving a golden,
taking a throwaway screenshot, running a host other than Thorium, or sending console commands to a running app.
