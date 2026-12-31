#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
out="$(mktemp -d "${TMPDIR:-/tmp}/localredact.XXXXXXXX")"
trap 'rm -rf -- "$out"' EXIT
mkdir "$out/base" "$out/bad"
printf '{}\n' > "$out/bad/organization.json"
export CLASSIFIER_TEST_PATH="$PWD/../classifier.json"
sources=()
for file in *.swift; do
    case "$file" in App.swift|*View.swift|*Views.swift) continue ;; esac
    sources+=("$file")
done
swiftc -D PACKAGE_TESTS -module-cache-path "$out/cache" -target arm64-apple-macosx13.0 \
    "${sources[@]}" Tests/main.swift -o "$out/tests"
"$out/tests" "$out/base" base "$PWD/../example.json"
"$out/tests" "$out/base" sample
"$out/tests" "$out/bad" invalid
