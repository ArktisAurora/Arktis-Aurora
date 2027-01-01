#!/usr/bin/env bash
# Ships Thorium for linux-x64 into Ship/Thorium/linux-x64. Usage: ship-thorium.sh
root="$(cd "$(dirname "$0")/.." && pwd)"
key="${XDG_CONFIG_HOME:-$HOME/.config}/Arktis/BuildKeys/Thorium.keys.axml"
log="${TMPDIR:-/tmp}/aurora-ship-thorium.log"
export EnableWindowsTargeting=true

# Without the key file the build makes a new one, and installed apps cannot read those archives.
if [ ! -f "$key" ]; then
	echo "NO BUILD KEYS: copy Thorium.keys.axml from the machine that has shipped before to $key"
	exit 1
fi

dotnet build "$root/_Build/_Build.csproj" -v q -nologo -clp:ErrorsOnly || { echo "BUILD FAILED"; exit 1; }

echo "Publishing Thorium linux-x64, this takes a while..."
dotnet "$root/_Build/bin/Debug/net10.0-windows10.0.22621.0/_Build.dll" arx "$root/Thorium/Thorium.build.axml" linux-x64 > "$log" 2>&1
code=$?
grep -av ' warning ' "$log"

if [ $code -eq 0 ]; then
	echo "Shipped to $root/Ship/Thorium/linux-x64"
else
	echo "SHIP FAILED with exit code $code, full log: $log"
fi
exit $code
