#!/usr/bin/env bash
# Builds and runs a small benchmark, fully optimized, on its own.
#   bench.sh <dir>     <dir> holds your Program.cs, outside the repository; bench.csproj and Bench.cs are copied in
#   bench.sh --costs   measures the rows of costs.md on this machine
# Options after <dir> or --costs:
#   --asm <Method>[,<Method>]   print the machine code the JIT made of these methods
#   --tiered                    run the JIT as the app does: quick code first, then optimized with profile data
#   --ref <project.csproj>      reference a repository project, e.g. ArctisImaging/ArctisImaging.csproj
# Program.cs: namespace AuroraBench; Main calls Bench.Start(), then Bench.Row("name", ops, () => Work(data)) per row.
# Work returns an int, is [MethodImpl(MethodImplOptions.NoInlining)], and does ops operations per call.
set -u
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
native() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else echo "$1"; fi; }

dir=""; costs=0; asm=""; tiered=0; ref=""
while [ $# -gt 0 ]; do
    case "$1" in
        --costs)  costs=1 ;;
        --asm)    asm="${2:-}"; shift ;;
        --tiered) tiered=1 ;;
        --ref)    [ -f "${2:-}" ] || { echo "no project ${2:-}"; exit 2; }
                  ref="$(cd "$(dirname "$2")" && pwd)/$(basename "$2")"; shift ;;
        -*)       echo "unknown option $1"; exit 2 ;;
        *)        dir="$1" ;;
    esac
    shift
done

if [ $costs = 1 ]; then
    dir="$(mktemp -d)"
    trap 'rm -rf "$dir"' EXIT
    cp "$here/Costs.cs" "$dir/"
fi
if [ -z "$dir" ] || [ ! -d "$dir" ]; then echo "no folder: bench.sh <dir> or bench.sh --costs"; exit 2; fi
cp "$here/bench.csproj" "$here/Bench.cs" "$dir/"

build=(dotnet build "$(native "$dir")/bench.csproj" -c Release -v:q -nologo -clp:ErrorsOnly)
[ -n "$ref" ] && build+=("-p:BenchRef=$(native "$ref")")
log="$("${build[@]}" 2>&1)" || { echo "$log" | grep -m 10 error; exit 1; }

export DOTNET_ReadyToRun=1 DOTNET_TieredCompilation=1
[ $tiered = 0 ] && export DOTNET_TieredCompilation=0
if [ -n "$asm" ]; then
    export DOTNET_JitDisasm="${asm//,/ }"
    export DOTNET_JitStdOutFile="$(native "$dir")/asm.txt"
    rm -f "$dir/asm.txt"
fi
dotnet "$(native "$dir")/bin/Release/net10.0/bench.dll"
code=$?
[ -n "$asm" ] && cat "$dir/asm.txt"
exit $code
