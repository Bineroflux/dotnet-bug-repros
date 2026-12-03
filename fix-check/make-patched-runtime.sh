#!/bin/bash
# Makes a private copy of an installed .NET runtime whose System.Net.HttpListener.dll has the
# proposed fix (HttpEndPointListener's constructor sets its fields before the first Accept).
# The installed runtime is not changed.
#
# usage: fix-check/make-patched-runtime.sh <runtime version, e.g. 11.0.0> <output folder> [--unchanged]
# then:  <output folder>/dotnet src/HttpListenerStartRace/bin/Release/net11.0/HttpListenerStartRace.dll start
#
# --unchanged makes the same copy without the fix (control).
set -euo pipefail

VERSION=$1
OUT=$2
CONTROL=${3:-}
ROOT=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
FRAMEWORK=$ROOT/shared/Microsoft.NETCore.App/$VERSION
[ -d "$FRAMEWORK" ] || { echo "no runtime $VERSION in $ROOT/shared/Microsoft.NETCore.App" >&2; exit 2; }

rm -rf "$OUT"
mkdir -p "$OUT/shared/Microsoft.NETCore.App"
cp "$ROOT/dotnet" "$OUT/"
cp -r "$ROOT/host" "$OUT/"
cp -r "$FRAMEWORK" "$OUT/shared/Microsoft.NETCore.App/"

cd "$(dirname "$0")/.."
dotnet run --project fix-check/PatchHttpListener -c Release -- \
    "$FRAMEWORK/System.Net.HttpListener.dll" \
    "$OUT/shared/Microsoft.NETCore.App/$VERSION/System.Net.HttpListener.dll" $CONTROL
