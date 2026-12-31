#!/usr/bin/env bash
# Standalone diagnostics. No VPN service, device identifiers or release keys.
set -euo pipefail
cd "$(dirname "$0")/../.."
sdk=${ANDROID_HOME:?Set ANDROID_HOME to the Android SDK}
tools=$sdk/build-tools/35.0.0
jar=$sdk/platforms/android-35/android.jar
src=android/app/src/main
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
mkdir -p "$out/classes" "$out/dex"
javac -source 8 -target 8 -bootclasspath "$jar:$tools/core-lambda-stubs.jar" -d "$out/classes" "$src/java/io/github/alehandroid/zaprethub/ui/DiagnosticsActivity.java"
"$tools/d8" --min-api 29 --lib "$jar" --output "$out/dex" "$out"/classes/io/github/alehandroid/zaprethub/ui/*.class
"$tools/aapt2" compile "$src/res/drawable/ic_launcher.xml" -o "$out/icon.zip"
"$tools/aapt2" link -I "$jar" --manifest dev/android/AndroidManifest.xml -o "$out/dev.apk" "$out/icon.zip"
zip -j "$out/dev.apk" "$out/dex/classes.dex"
"$tools/zipalign" -f 4 "$out/dev.apk" "$out/aligned.apk"
keytool -genkeypair -keystore "$out/test.jks" -storepass android -keypass android -alias preview -keyalg RSA -validity 365 -dname "CN=ZapretHub Local Preview"
apk=dev/android/ZapretHub-Dev.apk
"$tools/apksigner" sign --v4-signing-enabled false --ks "$out/test.jks" --ks-pass pass:android --out "$apk" "$out/aligned.apk"
"$tools/apksigner" verify --verbose "$apk"
