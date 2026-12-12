#!/bin/bash
# Run after the legacy Release build. No network or user data required.
set -eu
cd "$(dirname "$0")/.."
export MONO_PATH="$PWD/bin/Release"
mcs -langversion:latest -out:"$MONO_PATH/GameMirrorTests.exe" -r:System.IO.Compression -r:System.Net.Http \
    -r:"$MONO_PATH/PlasmaShared.dll" -r:"$MONO_PATH/Newtonsoft.Json.dll" \
    Packages/GameMirror.cs Tests/GameMirrorTests.cs
mono "$MONO_PATH/GameMirrorTests.exe"
