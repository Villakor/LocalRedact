#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
destination="${1:-./build}"
mkdir -p "$destination"
destination="$(cd "$destination" && pwd)"
app="$destination/LocalRedact Community.app"
mkdir -p "$app/Contents/Resources" "$app/Contents/MacOS" "$destination/module-cache"
cp ../branding/Community.icns ../classifier.json "$app/Contents/Resources/"
cp Info.plist "$app/Contents/Info.plist"
swiftc -O -target arm64-apple-macosx13.0 -module-cache-path "$destination/module-cache" \
    WorkControl.swift Streaming.swift Core.swift Classifier.swift RulePackage.swift OrganizationDictionary.swift SensitiveNumbers.swift EntityMatching.swift PersonNames.swift Formats.swift DictionaryImport.swift OfficePackage.swift Workbook.swift Word.swift PDF.swift Batch.swift Restore.swift RestoreAudit.swift Review.swift DictionaryLibrary.swift DictionaryLibraryView.swift ReviewViews.swift RestoreView.swift LocalModel.swift CommunityGuide.swift App.swift \
    -o "$app/Contents/MacOS/LocalRedactCommunity"
codesign --force --sign - "$app"
codesign --verify --strict "$app"
