#!/usr/bin/env bash
# Build the LibreHaptics "Phone Relay" APK (fork of the Quest APK for Android phones).
# Usage: build-phone-apk.sh [Release|Debug]
set -euo pipefail

ROOT=/e/dev/librehaptics-phone
REPO=$ROOT/repo
TOOLCHAIN=/e/dev/android-toolchain
DOTNET="$TOOLCHAIN/dotnet/dotnet.exe"

export DOTNET_ROOT='E:\dev\android-toolchain\dotnet'
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

CONF="${1:-Release}"
# MSBuild is a native Windows process: pass the project as a native path, not /e/dev/...
PROJ='E:/dev/librehaptics-phone/repo/src/LibreHaptics.Player.Android/LibreHaptics.Player.Android.csproj'

export LH_KEYSTORE_PATH='E:/dev/librehaptics-phone/keys/phone-relay.keystore'
export LH_KEYSTORE_PASS='librehaptics'
export LH_KEY_ALIAS='librehaptics'
export LH_KEY_PASS='librehaptics'

"$DOTNET" build "$PROJ" \
  -c "$CONF" \
  -f net8.0-android \
  -p:AndroidPackageFormat=apk \
  -p:ProduceReferenceAssembly=false \
  -p:CheckEolWorkloads=false \
  -p:CheckEolTargetFramework=false \
  -p:AndroidSdkDirectory='E:/dev/android-toolchain/android-sdk' \
  -p:JavaSdkDirectory='E:/dev/android-toolchain/jdk17' \
  -p:AndroidKeyStore=true \
  -p:AndroidSigningKeyStore="$LH_KEYSTORE_PATH" \
  -p:AndroidSigningStorePass="$LH_KEYSTORE_PASS" \
  -p:AndroidSigningKeyAlias="$LH_KEY_ALIAS" \
  -p:AndroidSigningKeyPass="$LH_KEY_PASS"

APK_DIR="$REPO/src/LibreHaptics.Player.Android/bin/$CONF/net8.0-android"
echo
find "$APK_DIR" -maxdepth 3 -name '*.apk' -printf '%p  %s bytes\n' 2>/dev/null || find "$APK_DIR" -maxdepth 3 -name '*.apk'
