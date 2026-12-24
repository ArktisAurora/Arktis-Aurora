#!/usr/bin/env bash
# Builds Debug, runs an app's tests and prints only what is not expected.
# Usage: test.sh [name…] [--new] [--failed] [--jobs=n] [--app=Name|all] [--baseline] [--save=name] [--against=name]
#        test.sh --approve [name…] [--app=Name|all]
#        test.sh --drop=ThrowawayName
#   name         a suite, a test or 'Prefix*'; no name at all runs every suite but Perf
#   --new        the tests added or edited since they last passed, plus any named
#   --failed     what failed or was new in the last run, plus any named
#   --jobs       split the suites over n processes; on Windows 3 for a full run or over 100 names, otherwise 1
#   --approve    make the last run's failed and new pictures the goldens: all, or those of a suite, test or test.shot
#   --baseline   record this full run's error kinds and failures as the known ones
#   --save       keep the run's pictures under this name
#   --against    compare the run's pictures with the ones saved under this name
#   --drop       delete a throwaway test: its .cs, its suite file and their bin copies
root="$(cd "$(dirname "$0")/.." && pwd)"
picks=()
changed=0
failed=0
approve=0
jobs=""
baseline=0
save=""
against=""
drop=""
app=Carbon
[ -d "$root/Thorium" ] && app=Thorium
pass=()
for a in "$@"; do
	case "$a" in
		--app=*) app="${a#--app=}"; continue ;;
		--new) changed=1 ;;
		--failed) failed=1 ;;
		--approve) approve=1 ;;
		--jobs=*) jobs="${a#--jobs=}" ;;
		--baseline) baseline=1 ;;
		--save=*) save="${a#--save=}" ;;
		--against=*) against="${a#--against=}" ;;
		--drop=*) drop="${a#--drop=}" ;;
		--*) echo "unknown option $a"; exit 255 ;;
		*) picks+=("$a") ;;
	esac
	pass+=("$a")
done
case "$jobs" in
	*[!0-9]*|0) echo "--jobs takes a number from 1"; exit 255 ;;
esac
for name in "$save" "$against" "$drop"; do
	case "$name" in
		*[!A-Za-z0-9_-]*) echo "'$name': letters, digits, - and _ only"; exit 255 ;;
	esac
done

if [ -n "$drop" ]; then
	case "$drop" in
		Throwaway?*) ;;
		*) echo "refused: $drop does not start with Throwaway"; exit 255 ;;
	esac
	found=()
	for f in "$root"/*/Tests/"$drop.cs" "$root"/*/Data/XML/Documents/Tests/"$drop.tests.axml"; do
		[ -f "$f" ] || continue
		if git -C "$(dirname "$f")" ls-files --error-unmatch "$(basename "$f")" > /dev/null 2>&1; then
			echo "refused: git tracks $f"
			exit 255
		fi
		found+=("$f")
	done
	while IFS= read -r f; do found+=("$f"); done < <(find "$root"/*/bin -name "$drop.tests.axml" 2>/dev/null)
	[ ${#found[@]} -gt 0 ] && rm -f -- "${found[@]}"
	echo "dropped $drop: ${#found[@]} file(s)"
	exit 0
fi

if [ "$app" = all ]; then
	total=0
	for a in Thorium Carbon; do
		[ -d "$root/$a" ] || continue
		echo "== $a"
		bash "$0" "${pass[@]}" "--app=$a"
		total=$((total + $?))
	done
	[ $total -gt 255 ] && total=255
	exit $total
fi

full=0
[ ${#picks[@]} -eq 0 ] && [ $changed -eq 0 ] && [ $failed -eq 0 ] && full=1
if [ $baseline -eq 1 ] && [ $full -eq 0 ]; then
	echo "--baseline needs a full run, not some of the tests"
	exit 255
fi

out="${TEMP:-/tmp}/aurora-test"
mkdir -p "$out"
python=$(command -v python || command -v python3)
if [ -z "$python" ]; then
	echo "python is not on the path"
	exit 255
fi
testpick() { "$python" "$root/_Build/testpick.py" "$root" "$out" "$app" "$@" | tr -d '\r'; return "${PIPESTATUS[0]}"; }

if [ $approve -eq 1 ]; then
	testpick approve "${picks[@]}"
	exit $?
fi

for command in new failed; do
	[ $command = new ] && [ $changed -eq 0 ] && continue
	[ $command = failed ] && [ $failed -eq 0 ] && continue
	names=$(testpick $command) || exit 255
	while IFS= read -r name; do [ -n "$name" ] && picks+=("$name"); done <<< "$names"
done
if [ $full -eq 0 ] && [ ${#picks[@]} -eq 0 ]; then
	echo "nothing to run"
	exit 0
fi

log="$out/run.txt"
base="$root/$app/test-baseline.txt"
known="$root/$app/test-failures.txt"

linux=0
[ "$(uname -s)" = "Linux" ] && linux=1
bin="$root/$app/bin/Debug/net10.0-windows10.0.22621.0"

sln="$root/$app/$app.sln"
[ -f "$sln" ] || sln="$root/AuroraEngine/ArctisAurora.sln"
testpick snapshot || exit 255
if [ $linux -eq 1 ]; then
	bin="$root/$app/bin/Debug/net10.0"
	build=$(dotnet build "$root/$app/$app.csproj" -f net10.0 -v q -nologo -p:EnableWindowsTargeting=true 2>&1)
else
	build=$(dotnet build "$sln" -v q -nologo 2>&1)
fi
if [ $? -ne 0 ]; then
	echo "$build" | grep -E ' error ' | sort -u | head -20
	echo "BUILD FAILED"
	exit 255
fi

if [ -z "$jobs" ]; then
	jobs=1
	[ $linux -eq 0 ] && { [ $full -eq 1 ] || [ ${#picks[@]} -gt 100 ]; } && jobs=3
fi
# timings and the known lists come from one process alone
[ $baseline -eq 1 ] && jobs=1
for name in "${picks[@]}"; do
	case "${name,,}" in perf*) jobs=1 ;; esac
done

# launch <arguments…> > log
launch() {
	if [ $linux -eq 1 ]; then
		VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/lvp_icd.json xvfb-run -a -s "-screen 0 1920x1080x24" "$bin/$app" "$@"
	else
		"$bin/$app.exe" "$@"
	fi
}

rm -f "$out"/worker-*.txt "$out/last-$app.txt"
if [ $jobs -eq 1 ]; then
	arg="--test"
	[ $full -eq 0 ] && arg="--test=$(IFS=,; echo "${picks[*]}")"
	launch "$arg" > "$out/worker-1.txt" 2>&1
else
	shares=()
	while IFS= read -r share; do shares+=("$share"); done < <(testpick split "$jobs" "${picks[@]}")
	pids=()
	for i in "${!shares[@]}"; do
		launch "--test=${shares[$i]}" "--test-worker=$((i + 1))" > "$out/worker-$((i + 1)).txt" 2>&1 &
		pids+=($!)
		# the first process writes any stale schema or import before the others read them
		if [ $i -eq 0 ]; then
			while kill -0 "${pids[0]}" 2> /dev/null && ! grep -aqE '\[Test\] (PASS|FAIL) Boot' "$out/worker-1.txt"; do sleep 0.2; done
		fi
	done
	wait "${pids[@]}"
fi
cat "$out"/worker-*.txt > "$log"
cp "$log" "$out/run-$app.txt"

results=()
died=()
for f in "$out"/worker-*.txt; do
	path=$(grep -aE '\[Test\] [0-9]+ passed' "$f" | tr -d '\r' | grep -oE '([A-Za-z]:\\|/).*results\.axml')
	if [ -n "$path" ]; then results+=("$path"); else died+=("$f"); fi
done
summary=""
[ ${#results[@]} -gt 0 ] && summary=$(testpick record "${results[@]}")
code=$(echo "$summary" | sed -nE 's/^.* ([0-9]+) failed.*$/\1/p')
[ ${#died[@]} -gt 0 ] && summary=""

# Every line of one outcome: "<Suite>/<Test> — <message>".
lines() {
	grep -aE "\[Test\] $1 " "$log" | tr -d '\r' | sed -E "s/^.*\[Test\] $1 //; s/  @[^ ]+\$//"
}

grep -aF '[Vulkan]' "$log" | tr -d '\r' | sed -E 's/^[0-9:.]+ +//' | sort -u | head -10 | cut -c1-400

unexpected=0
kinds=$(grep -aE ' (ERROR|FATAL) ' "$log" | tr -d '\r' | sed -E 's/^[0-9:.]+ +(ERROR|FATAL) +[^ ]+ /\1 /' | sort -u)
if [ $baseline -eq 1 ] && [ -n "$summary" ]; then
	printf '%s\n' "$kinds" > "$base"
	echo "baseline written: $(grep -c . "$base") error kind(s)"
elif [ -f "$base" ]; then
	fresh=$(comm -13 <(tr -d '\r' < "$base" | sort -u) <(printf '%s\n' "$kinds") | grep .)
	if [ -n "$fresh" ]; then
		echo "$fresh" | sed 's/^/new error: /'
		unexpected=$(echo "$fresh" | grep -c .)
	fi
fi

if [ $linux -eq 1 ]; then
	grep -aE '\[Test\] (FAIL|NEW|APPROVED) ' "$log" | sed -E 's/^.*\[Test\] //; s/  @[^ ]+$//' | cut -c1-250
else
	# The error kinds above judge Boot's logged errors, so that message is not a failure of its own here.
	failures=$(lines FAIL | sed -E 's/ \([A-Za-z0-9_]+\.cs:[0-9]+\)//g')
	[ -f "$base" ] && failures=$(echo "$failures" | grep -vE '^Boot — [0-9]+ error\(s\) logged since launch$')
	if [ $baseline -eq 1 ] && [ -n "$summary" ]; then
		printf '%s\n' "$failures" | sort -u > "$known"
		echo "known failures written: $(grep -c . "$known")"
	else
		verdict=$(awk -v known="$known" '
			function test(line) { sub(/ — .*/, "", line); return line }
			BEGIN { while ((getline line < known) > 0) { sub(/\r$/, "", line); if (line != "") was[test(line)] = line } }
			/^F/ { line = substr($0, 2); name = test(line); if (line == "") next
				if (!(name in was)) print "FAIL " line
				else if (line != was[name]) print "CHANGED " line }
			/^P/ { name = substr($0, 2); sub(/ \([0-9]+ ticks\)$/, "", name); if (name in was) print "FIXED " name }
		' <(echo "$failures" | sed 's/^/F/') <(lines PASS | sed 's/^/P/'))
		if [ -n "$verdict" ]; then
			echo "$verdict" | cut -c1-250
			unexpected=$((unexpected + $(echo "$verdict" | grep -cE '^(FAIL|CHANGED) ')))
		fi
	fi
	lines NEW | sed 's/^/NEW /; s/; approve with --test-approve$//' | cut -c1-250
	code=$unexpected
	[ $code -gt 250 ] && code=250
fi

if [ -z "$summary" ]; then
	echo "no results line - the run died, log: ${died[*]}"
	exit 254
fi

if [ -n "$save$against" ]; then
	runs=()
	for path in "${results[@]}"; do
		[ $linux -eq 0 ] && path=$(cygpath -u "$path")
		runs+=("$(dirname "$path")")
	done
	now="$out/shots/$app/.now"
	rm -rf "$now"
	mkdir -p "$now"
	find "${runs[@]}" -name '*.actual.png' | while IFS= read -r f; do
		cp "$f" "$now/$(basename "$(dirname "$f")").$(basename "$f" .actual.png).png"
	done

	if [ -n "$against" ]; then
		was="$out/shots/$app/$against"
		if [ ! -d "$was" ]; then
			echo "no pictures saved as $against"
			code=255
		else
			same=0
			off=0
			while IFS= read -r f; do
				if [ ! -f "$now/$f" ]; then echo "MISSING $f"; off=$((off + 1))
				elif [ ! -f "$was/$f" ]; then echo "ADDED $f"; off=$((off + 1))
				elif cmp -s "$was/$f" "$now/$f"; then same=$((same + 1))
				else echo "DIFFERS $f"; off=$((off + 1)); fi
			done < <({ ls "$was"; ls "$now"; } | sort -u)
			echo "pictures against $against: $same identical, $off not - $was, $now"
			code=$((code + off))
			[ $code -gt 250 ] && code=250
		fi
	fi
	if [ -n "$save" ]; then
		kept="$out/shots/$app/$save"
		rm -rf "$kept"
		cp -r "$now" "$kept"
		echo "pictures saved as $save: $(ls "$kept" | wc -l) - $kept"
	fi
fi

expected=""
[ $linux -eq 0 ] && [ $baseline -eq 0 ] && expected="$unexpected unexpected; "
echo "$expected$summary"
exit $code
