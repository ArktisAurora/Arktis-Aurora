#!/usr/bin/env bash
# Prints leads for a C# review as file:line, rule, code: greps for what one line shows, Roslyn for what needs types.
# Usage: scan.sh                        changed lines of the working tree, Arktis root and Thorium
#        scan.sh <commit> | <a>..<b>    what it added, in each repository that has it
#        scan.sh [<revision>] <file.cs>...   the same, those files only
#        scan.sh --whole <file.cs>...   every line of those files
#        --no-types                     skip the Roslyn half
# Exit code: 0 scanned, 2 could not scan.
start="$PWD"
root="$(cd "$(dirname "$0")/../../.." && pwd)"
cd "$root" || exit 2

fail()
{
    echo "scan.sh: $1" >&2
    exit 2
}

whole=0
types=1
rev=""
files=()
for a in "$@"; do
    case "$a" in
        --whole) whole=1 ;;
        --no-types) types=0 ;;
        --*) fail "unknown option $a" ;;
        *.cs)
            a="${a//\\//}"
            if [ ! -f "$root/$a" ] && [ -f "$start/$a" ]; then
                a="$(cd "$start/$(dirname "$a")" && pwd)/$(basename "$a")"
                a="${a#"$root"/}"
            fi
            [ -f "$root/$a" ] || [ -n "$rev" ] || git cat-file -e "HEAD:$a" 2>/dev/null || fail "no file $a"
            files+=("$a") ;;
        *)
            [ -z "$rev" ] || fail "two revisions: $rev and $a"
            rev="$a" ;;
    esac
done
[ $whole -eq 1 ] && [ ${#files[@]} -eq 0 ] && fail "--whole needs files"
[ $whole -eq 1 ] && [ -n "$rev" ] && fail "--whole takes no revision"

tmp="$(mktemp -d)" || exit 2
trap 'rm -rf "$tmp"' EXIT

# every line of the given files, a \001 line naming each one
emit_whole()
{
    awk 'FNR == 1 { print "\001" FILENAME } { print "+" $0 }' "$@"
}

has_revision()
{
    git -C "$1" rev-parse -q --verify "${rev%%..*}^{commit}" > /dev/null 2>&1 &&
        git -C "$1" rev-parse -q --verify "${rev##*..}^{commit}" > /dev/null 2>&1
}

# one repository's changes, paths written from the Arktis root
emit_repository()
{
    local repo="$1" prefix="$2" paths=() f untracked=()
    if [ ${#files[@]} -eq 0 ]; then
        paths=('*.cs')
    else
        for f in "${files[@]}"; do
            if [ -n "$prefix" ]; then
                case "$f" in "$prefix"*) paths+=("${f#"$prefix"}") ;; esac
            else
                case "$f" in Thorium/*) ;; *) paths+=("$f") ;; esac
            fi
        done
        [ ${#paths[@]} -eq 0 ] && return 0
    fi
    local g=(git -C "$repo" -c core.safecrlf=false -c core.quotePath=false)
    local d=(-U0 --no-color --no-ext-diff --src-prefix=a/ "--dst-prefix=b/$prefix")
    if [ -z "$rev" ]; then
        "${g[@]}" diff "${d[@]}" HEAD -- "${paths[@]}" || return 1
        while IFS= read -r f; do untracked+=("$prefix$f"); done < <("${g[@]}" ls-files --others --exclude-standard -- "${paths[@]}")
        [ ${#untracked[@]} -eq 0 ] || emit_whole "${untracked[@]}"
    elif [[ "$rev" == *..* ]]; then
        "${g[@]}" diff "${d[@]}" "$rev" -- "${paths[@]}"
    else
        "${g[@]}" show --format= --diff-merges=first-parent "${d[@]}" "$rev" -- "${paths[@]}"
    fi
}

if [ $whole -eq 1 ]; then
    emit_whole "${files[@]}" > "$tmp/diff" || exit 2
else
    : > "$tmp/diff"
    found=0
    for repo in . Thorium; do
        [ -e "$repo/.git" ] || continue
        [ -z "$rev" ] || has_revision "$repo" || continue
        found=1
        prefix=""
        [ "$repo" = . ] || prefix="$repo/"
        emit_repository "$repo" "$prefix" >> "$tmp/diff" || fail "git failed in $repo"
    done
    [ $found -eq 1 ] || fail "no revision $rev in the Arktis root or Thorium"
fi

# the ranges the Roslyn half reads
awk '
function flush() { if (from > 0) printf "%s\t%d\t%d\n", file, from, line - 1; from = 0 }
/^\001/ { flush(); file = substr($0, 2); line = 1; left = 1e9; next }
left <= 0 && /^\+\+\+ / { flush(); file = substr($0, 7); next }
left <= 0 && /^@@ / { flush(); n = split(substr($3, 2), a, ","); line = a[1] + 0; left = n > 1 ? a[2] + 0 : 1; next }
/^\+/ && left > 0 { if (from == 0) from = line; line++; left-- }
END { flush() }
' "$tmp/diff" > "$tmp/ranges"

# Roslyn half: Windows only, because _Build is
note="off (--no-types)"
if [ $types -eq 1 ] && [ -s "$tmp/ranges" ]; then
    exe="$root/_Build/bin/Debug/net10.0-windows10.0.22621.0/_Build.exe"
    types=0
    case "$(uname -s)" in
        MINGW*|MSYS*|CYGWIN*)
            if [ ! -f "$exe" ] || [ -n "$(find "$root/_Build" -maxdepth 1 -name '*.cs' -newer "$exe")" ]; then
                dotnet build "$root/_Build/_Build.csproj" -v:q -nologo -clp:ErrorsOnly > "$tmp/build" 2>&1 || note="off, _Build does not build: $(grep -m1 -E ': error ' "$tmp/build" | cut -c1-200)"
            fi
            if [[ "$note" != "off, _Build"* ]]; then
                if DOTNET_TieredPGO=0 "$exe" review "$(cygpath -w "$root")" "$(cygpath -w "$tmp/ranges")" > "$tmp/types" 2> "$tmp/types.err"; then
                    types=1
                    note="on"
                else
                    note="off, it failed: $(head -1 "$tmp/types.err" | cut -c1-200)"
                fi
            fi ;;
        *) note="off, it needs Windows; rules 7, 29 and 51 are pattern matches" ;;
    esac
fi
[ -f "$tmp/types" ] && [ $types -eq 1 ] && tr -d '\r' < "$tmp/types" | grep -vE '^NOTE ' > "$tmp/hits"

awk -v types=$types '
function hit(rule, msg)
{
    printf "%s:%d  rule %-3s %s | %s\n", file, line, rule, msg, substr(shown, 1, 100)
}
/^\001/ { file = substr($0, 2); line = 1; left = 1e9; next }
left <= 0 && /^\+\+\+ / { file = substr($0, 7); next }
left <= 0 && /^@@ / { n = split(substr($3, 2), a, ","); line = a[1] + 0; left = n > 1 ? a[2] + 0 : 1; next }
/^\+/ && left > 0 {
    raw = substr($0, 2)
    sub(/\r$/, "", raw)
    shown = raw
    sub(/^[ \t]+/, "", shown)
    code = raw
    sub(/\/\/.*/, "", code)

    if (raw ~ /\t/) hit(49, "tab")
    if (code ~ /^[ \t]*namespace[ \t]+[A-Za-z0-9_.]+[ \t]*;/) hit(48, "file-scoped namespace")
    if (code ~ /(\)|else|try|finally|do)[ \t]*\{[ \t]*$/) hit(49, "brace not on its own line")
    if (code ~ /[ \t]is[ \t]+(not[ \t]+)?null/) hit(52, "is null")
    if (code ~ /^[ \t]*((public|private|protected|internal|static|readonly)[ \t]+)+[A-Za-z0-9_<>,.?\[\] ]+[ \t]+_[a-z][A-Za-z0-9]*[ \t]*(=|;)/) hit(43, "underscore field")
    if (code ~ /\[,+\]/) hit(9, "[,] array")
    if (code ~ /\[\][ \t]*\[\]/) hit(8, "jagged array")
    if (code ~ /List<[ \t]*(List<|[A-Za-z0-9_.]+[ \t]*\[\][ \t]*>)/) hit(8, "nested collection")
    if (code ~ /(^|[^A-Za-z0-9_])(IEnumerable|IList|IReadOnlyList|ICollection|IReadOnlyCollection)</) hit(11, "interface collection")
    if (code ~ /params[ \t]+object[ \t]*\[\]/) hit(35, "params object[]")
    if (code ~ /%[ \t]*4([^0-9u.]|$)/) hit(37, "% 4 - direction turn?")

    if (!types)
    {
        if (code ~ /(^|[^A-Za-z0-9_.])var[ \t]+[A-Za-z_]/) hit(51, "var")
        if (code ~ /(^|[^A-Za-z0-9_])new[ \t]*\(/) hit(51, "target-typed new")
        if (code ~ /new[ \t]+List<.*>[ \t]*\([ \t]*\)/) hit(7, "List without capacity")
        linq = code
        gsub(/(Math|MathF|Vector2|Vector3|Vector4|Array|string|String|Interlocked)\.[A-Za-z]+\(/, "", linq)
        if (linq ~ /\.(Where|Select|SelectMany|OrderBy|OrderByDescending|ThenBy|GroupBy|Distinct|Any|All|First|FirstOrDefault|Last|LastOrDefault|Single|SingleOrDefault|Sum|Min|Max|Average|Aggregate|Skip|SkipWhile|Take|TakeWhile|Zip|ToList|ToArray|ToDictionary|ToHashSet|Cast|OfType|Concat|Reverse)\(/) hit(29, "LINQ")
        if (linq ~ /\.Count\(\)/) hit(29, "LINQ Count()")
        if (code ~ /(^|[^A-Za-z0-9_])(from[ \t]+[A-Za-z_][A-Za-z0-9_]*[ \t]+in[ \t])/) hit(29, "query syntax")
    }

    line++
    left--
}
' "$tmp/diff" >> "$tmp/hits"

sort -t: -k1,1 -k2,2n "$tmp/hits"
[ $types -eq 1 ] && [ -f "$tmp/types" ] && tr -d '\r' < "$tmp/types" | sed -n 's/^NOTE /note: /p'
awk -F'\t' '{ lines += $3 - $2 + 1; if (!($1 in seen)) { seen[$1]; n++ } } END { printf "%d changed lines in %d files, ", lines, n }' "$tmp/ranges"
echo "$(wc -l < "$tmp/hits" | tr -d ' ') hit(s), types $note"
