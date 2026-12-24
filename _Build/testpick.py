#!/usr/bin/env python3
"""What test.sh needs to know about tests: which changed, which failed, how to share them out, which pictures to accept.

Usage: testpick.py <root> <out> <App> <command> [args]
   snapshot                 remember the test sources as they are, before a run
   record <results.axml>…   take a run's results into the record; prints the summary line
   new                      tests added or edited since they last passed
   failed                   what failed or was new in the last run
   split <jobs> [pick…]     one comma list of picks per process
   approve [name…]          the last run's pictures become the goldens

<out>/passed-<App>.txt holds one line per passing test: suite/test, code hash, golden hash, ticks.
"""
import hashlib
import os
import re
import shutil
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ATTRIBUTE = re.compile(r'^        \[A_XSDActionDependency\("([^"]+)", "Test"')
# TestRunner.Compare's two answers
MISMATCH = re.compile(r"^golden [^:]+: (\d+ px differ|size )")
UNKNOWN_TICKS = 60


def sha(*parts):
	digest = hashlib.sha1()
	for part in parts:
		digest.update(part if isinstance(part, bytes) else part.encode("utf-8"))
		digest.update(b"\0")
	return digest.hexdigest()


def split_class(text):
	"""Each test's own text, and everything else in the file."""
	tests, shared = {}, []
	lines = text.splitlines()
	i = 0
	while i < len(lines):
		match = ATTRIBUTE.match(lines[i])
		if not match:
			shared.append(lines[i])
			i += 1
			continue
		end = i + 1
		# a block body closes at the member's indent; an expression body ends at the first line closed by ;
		block = False
		while end < len(lines):
			line = lines[end].rstrip()
			if line == "        {":
				block = True
			elif line.startswith("        }") and block or line.endswith(";") and not block:
				break
			end += 1
		tests[match[1]] = "\n".join(lines[i:end + 1])
		i = end + 1
	return tests, "\n".join(shared)


class Picker:
	def __init__(self, root, out, app):
		self.out = out
		self.app = app
		self.folders = [root / "AuroraEngine"] + ([root / app] if app != "AuroraEngine" else [])
		self.passed = out / f"passed-{app}.txt"
		self.before = out / f"sources-{app}.txt"
		self.last = out / f"last-{app}.txt"

	def suites(self):
		"""(suite, test, suite line, goldens folder) in the order a run takes them."""
		found = []
		for folder in self.folders:
			for path in sorted((folder / "Data/XML/Documents/Tests").glob("*.tests.axml")):
				suite = path.name[:-len(".tests.axml")]
				for element in ET.parse(path).getroot():
					if element.tag.endswith("}Test") and element.get("Action"):
						found.append((suite, element.get("Action"), ET.tostring(element).strip(), path.parent / "Goldens"))
		return found

	def hashes(self):
		"""suite/test -> (code hash, golden hash)."""
		code = {}
		for folder in self.folders:
			for path in sorted((folder / "Tests").glob("*.cs")):
				tests, shared = split_class(path.read_text(encoding="utf-8-sig"))
				for name, text in tests.items():
					code[name] = sha(text, shared)
		return {f"{suite}/{test}": (sha(code.get(test, ""), line), self.goldens(folder, test))
			for suite, test, line, folder in self.suites()}

	@staticmethod
	def goldens(folder, test):
		parts = []
		for path in sorted(folder.glob(f"{test}.*.png")):
			parts += [path.name, path.read_bytes()]
		return sha(*parts)

	def read(self, path):
		if not path.exists():
			return {}
		return {row[0]: row[1:] for row in (line.split("\t") for line in path.read_text(encoding="utf-8").splitlines())}

	def write(self, path, rows):
		text = "".join("\t".join([name, *map(str, row)]) + "\n" for name, row in sorted(rows.items()))
		path.write_text(text, encoding="utf-8", newline="\n")

	def snapshot(self):
		self.write(self.before, self.hashes())

	def record(self, results):
		before, passed = self.read(self.before), self.read(self.passed)
		counts = dict.fromkeys(("Pass", "Fail", "Skipped", "New"), 0)
		boot = None
		for path in results:
			for test in ET.parse(path).getroot().iter("Test"):
				outcome = test.get("Result")
				if not test.get("Suite"):
					boot = "Fail" if "Fail" in (boot, outcome) else outcome
					continue
				counts[outcome] += 1
				name = f"{test.get('Suite')}/{test.get('Name')}"
				if outcome in ("Pass", "Skipped") and name in before:
					passed[name] = [*before[name], test.get("Ticks")]
				else:
					passed.pop(name, None)
		if boot:
			counts[boot] += 1
		self.write(self.passed, passed)
		self.last.write_text("".join(f"{path}\n" for path in results), encoding="utf-8", newline="\n")
		where = results[0] + (f" (+{len(results) - 1} more)" if len(results) > 1 else "")
		print(f"{counts['Pass']} passed, {counts['Fail']} failed, {counts['Skipped']} skipped, {counts['New']} new — {where}")

	def new(self):
		passed = self.read(self.passed)
		for name, now in self.hashes().items():
			suite, test = name.split("/", 1)
			if suite != "Perf" and passed.get(name, [])[:2] != list(now):
				print(test)

	def results(self):
		if not self.last.exists():
			sys.exit(f"no run of {self.app} to read")
		paths = [Path(line) for line in self.last.read_text(encoding="utf-8").splitlines()]
		for path in paths:
			if not path.exists():
				sys.exit(f"the last run is gone: {path}")
		return paths

	def failed(self):
		for path in self.results():
			for test in ET.parse(path).getroot().iter("Test"):
				if test.get("Suite") and test.get("Result") in ("Fail", "New"):
					print(test.get("Name"))

	def split(self, jobs, picks):
		passed = self.read(self.passed)
		groups, taken = {}, set()
		for suite, test, _, _ in self.suites():
			if not picks and suite == "Perf":
				continue
			whole = not picks or any(matches(pick, suite) for pick in picks)
			hits = {pick for pick in picks if matches(pick, suite) or matches(pick, test)}
			if not whole and not hits:
				continue
			taken |= hits
			group = groups.setdefault(suite, {"names": [suite] if whole else [], "ticks": 0})
			if not whole:
				group["names"].append(test)
			row = passed.get(f"{suite}/{test}")
			group["ticks"] += int(row[2]) if row else UNKNOWN_TICKS

		loads = [[0, []] for _ in range(max(1, min(jobs, len(groups))))]
		for group in sorted(groups.values(), key=lambda g: -g["ticks"]):
			load = min(loads, key=lambda l: l[0])
			load[0] += group["ticks"]
			load[1] += group["names"]
		# a pick naming nothing still goes out, so the runner fails it
		loads[0][1] += [pick for pick in picks if pick not in taken]
		for _, names in loads:
			print(",".join(names))

	def approve(self, picks):
		passed, before = self.read(self.passed), self.read(self.before)
		used, accepted, refused = set(), 0, 0
		for path in self.results():
			for test in ET.parse(path).getroot().iter("Test"):
				suite, name = test.get("Suite"), test.get("Name")
				shots = [shot for shot in test.iter("Shot") if shot.get("Actual")]
				left = 0
				for shot in shots:
					label = f"{name}.{shot.get('Name')}"
					hits = {pick for pick in picks if matches(pick, suite) or matches(pick, name) or matches(pick, label)}
					used |= hits
					if picks and not hits:
						left += 1
						continue
					actual, golden = path.parent / shot.get("Actual").replace("\\", os.sep), Path(shot.get("Golden"))
					if golden.exists() and golden.read_bytes() == actual.read_bytes():
						continue
					reason = None
					if suite.startswith("Throwaway"):
						reason = "a throwaway's picture is never a golden"
					elif "bin" in golden.parts:
						reason = "the run used the bin copy of Data"
					elif golden.exists() and golden.stat().st_mtime > path.stat().st_mtime:
						reason = "its golden changed after the run"
					if reason:
						print(f"REFUSED {label} - {reason}")
						refused += 1
						left += 1
						continue
					golden.parent.mkdir(parents=True, exist_ok=True)
					shutil.copyfile(actual, golden)
					print(f"APPROVED {golden}")
					accepted += 1

				# only pictures failed it, and all of them are accepted now
				key = f"{suite}/{name}"
				pictures = all(MISMATCH.match(failure.get("Message")) for failure in test.iter("Failure"))
				if shots and not left and pictures and key in before:
					folder = Path(shots[0].get("Golden")).parent
					passed[key] = [before[key][0], self.goldens(folder, name), test.get("Ticks")]
		self.write(self.passed, passed)
		for pick in picks:
			if pick not in used:
				print(f"REFUSED {pick} - the last run has no failed or new picture by that name")
				refused += 1
		print(f"{accepted} approved, {refused} refused")
		return 1 if refused else 0


def matches(pick, name):
	pick, name = pick.lower(), (name or "").lower()
	return name.startswith(pick[:-1]) if pick.endswith("*") else name == pick


def main():
	sys.stdout.reconfigure(encoding="utf-8", newline="\n")
	root, out, app, command, *args = sys.argv[1:]
	picker = Picker(Path(root), Path(out), app)
	if command == "split":
		return picker.split(int(args[0]), args[1:])
	if command in ("record", "approve"):
		return getattr(picker, command)(args)
	return getattr(picker, command)()


if __name__ == "__main__":
	sys.exit(main())
