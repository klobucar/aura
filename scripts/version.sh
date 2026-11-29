#!/usr/bin/env bash
# Aura's version lives in one place: [workspace.package] in the root
# Cargo.toml. Every crate inherits it and the desktop client reads it at
# build time (clients/desktop/Directory.Build.props). The macOS project can't
# read it, so `set` copies it into MARKETING_VERSION and `check` catches drift.
#
#   scripts/version.sh                 print the version
#   scripts/version.sh set 0.2.0       set it everywhere (also 0.2.0-rc.1)
#   scripts/version.sh check           fail unless everything agrees
#   scripts/version.sh check v0.2.0    ... and matches this tag
#   scripts/version.sh check v0.2.0 <rev>
#                                      ... at a commit instead of the work tree
#
# macOS bundle versions are numbers only, so for 0.2.0-rc.1 the macOS app
# gets MARKETING_VERSION 0.2.0.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
cargo_toml="Cargo.toml"
pbxproj="clients/macos/Aura.xcodeproj/project.pbxproj"
semver='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'

die() { echo "version.sh: $*" >&2; exit 1; }

# Read a repo file from the work tree, or from <rev> when one is given.
read_file() {
  if [ -n "${rev:-}" ]; then git -C "$repo" show "$rev:$1"; else cat "$repo/$1"; fi
}

workspace_version() {
  read_file "$cargo_toml" | awk '
    /^\[/ { in_ws = ($0 == "[workspace.package]") }
    in_ws && /^version *=/ { gsub(/.*= *"|".*/, ""); print; exit }'
}

numeric() { echo "${1%%-*}"; }

cmd="${1:-show}"
case "$cmd" in
  show)
    v="$(workspace_version)"
    [ -n "$v" ] || die "no version under [workspace.package] in $cargo_toml"
    echo "$v"
    ;;

  set)
    new="${2:-}"
    [[ "$new" =~ $semver ]] || die "usage: version.sh set <major.minor.patch[-pre]>, got '${new}'"
    cd "$repo"
    awk -v new="$new" '
      /^\[/ { in_ws = ($0 == "[workspace.package]") }
      in_ws && /^version *=/ { $0 = "version = \"" new "\"" }
      { print }' "$cargo_toml" > "$cargo_toml.tmp" && mv "$cargo_toml.tmp" "$cargo_toml"
    sed -i.bak -E "s/MARKETING_VERSION = [^;]+;/MARKETING_VERSION = $(numeric "$new");/" "$pbxproj"
    rm -f "$pbxproj.bak"
    # Cargo.lock records each workspace crate's version.
    cargo update --workspace --offline >/dev/null 2>&1 || cargo update --workspace >/dev/null
    "$0" check
    echo "Version set to $new. Commit Cargo.toml, Cargo.lock and $pbxproj."
    ;;

  check)
    tag="${2:-}"
    rev="${3:-}"
    v="$(workspace_version)"
    [ -n "$v" ] || die "no version under [workspace.package] in $cargo_toml"
    [[ "$v" =~ $semver ]] || die "workspace version '$v' is not major.minor.patch[-pre]"
    fail=0

    # Every crate inherits the workspace version.
    for manifest in $(cd "$repo" && git ls-files 'crates/*/Cargo.toml'); do
      if ! read_file "$manifest" | grep -qx 'version.workspace = true'; then
        echo "  $manifest sets its own version; use version.workspace = true" >&2
        fail=1
      fi
    done

    # The macOS project carries the numeric part, in every configuration.
    mac_versions="$(read_file "$pbxproj" | sed -nE 's/.*MARKETING_VERSION = ([^;]+);.*/\1/p' | sort -u)"
    if [ "$mac_versions" != "$(numeric "$v")" ]; then
      echo "  $pbxproj has MARKETING_VERSION $(tr '\n' ' ' <<<"$mac_versions")expected $(numeric "$v")" >&2
      fail=1
    fi

    # The desktop client takes its version from Cargo.toml.
    if ! read_file clients/desktop/Directory.Build.props | grep -q 'AuraCargoToml'; then
      echo "  clients/desktop/Directory.Build.props no longer reads the version from Cargo.toml" >&2
      fail=1
    fi

    if [ -n "$tag" ] && [ "$tag" != "v$v" ]; then
      echo "  tag $tag does not match the version in the tree, $v (expected tag v$v)" >&2
      fail=1
    fi

    [ "$fail" = 0 ] || die "versions disagree; fix with scripts/version.sh set <version>"
    echo "version $v${tag:+ matches $tag}"
    ;;

  *)
    sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'
    exit 2
    ;;
esac
