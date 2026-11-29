#!/bin/sh
# Xcode build phase (Aura target): stamp the built Info.plist with the commit
# it came from.
#
# - AuraBuildCommit: the short commit hash, plus "-dirty" when the work tree
#   has uncommitted changes. The About panel shows it as the build.
# - CFBundleVersion: the number of commits. macOS needs this to be numeric
#   and to grow from one build to the next, which a hash is not.
#
# CI can set AURA_BUILD_COMMIT and AURA_BUILD_NUMBER instead, for builds made
# without a git checkout.
set -eu

plist="${TARGET_BUILD_DIR}/${INFOPLIST_PATH}"
repo="${SRCROOT}/../.."

commit="${AURA_BUILD_COMMIT:-}"
if [ -z "$commit" ]; then
  commit="$(git -C "$repo" rev-parse --short=7 HEAD 2>/dev/null || echo unknown)"
  if [ "$commit" != unknown ] && ! git -C "$repo" diff --quiet HEAD -- 2>/dev/null; then
    commit="$commit-dirty"
  fi
fi
number="${AURA_BUILD_NUMBER:-$(git -C "$repo" rev-list --count HEAD 2>/dev/null || echo 1)}"

/usr/libexec/PlistBuddy -c "Delete :AuraBuildCommit" "$plist" >/dev/null 2>&1 || true
/usr/libexec/PlistBuddy -c "Add :AuraBuildCommit string $commit" "$plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion $number" "$plist"
echo "Stamped $plist: build $number, commit $commit"
