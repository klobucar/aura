#!/usr/bin/env bash
# Cut a release: tag a commit v<version> and push the tag, which starts
# .github/workflows/build.yml. That workflow builds everything and attaches it
# to a draft GitHub Release, which you check and publish by hand.
#
#   scripts/release.sh 0.2.0                 tag origin/main as v0.2.0
#   scripts/release.sh 0.2.0 --at <rev>      tag another commit
#   scripts/release.sh 0.2.0 --move          move an existing v0.2.0 to the new
#                                            commit: cancels its running builds,
#                                            deletes its draft release, re-tags
#   scripts/release.sh 0.2.0 --dry-run       say what would happen, change nothing
#
# The commit must already carry the version (scripts/version.sh set 0.2.0,
# merged). A published release is never moved: cut a new version instead.
#
# Tags are signed (git tag -s). To sign with a different SSH agent than the
# one you push with, set AURA_SIGNING_SOCK to its socket. --no-sign makes an
# unsigned annotated tag.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
cd "$repo"

usage() { sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }

version=""; at="origin/main"; move=0; dry=0; sign=1
while [ $# -gt 0 ]; do
  case "$1" in
    --at) at="${2:?--at needs a commit}"; shift 2 ;;
    --move) move=1; shift ;;
    --dry-run) dry=1; shift ;;
    --no-sign) sign=0; shift ;;
    -h|--help) usage ;;
    -*) echo "release.sh: unknown option $1" >&2; usage ;;
    *) [ -z "$version" ] || usage; version="$1"; shift ;;
  esac
done
[ -n "$version" ] || usage
version="${version#v}"
tag="v$version"

run() {
  if [ "$dry" = 1 ]; then echo "  would run: $*"; else "$@"; fi
}

command -v gh >/dev/null || { echo "release.sh: needs the gh CLI" >&2; exit 1; }

echo "== fetching"
git fetch --quiet origin
commit="$(git rev-parse --verify "$at^{commit}")"
echo "   $tag -> $(git log -1 --format='%h %s' "$commit")"

echo "== checking the version at that commit"
scripts/version.sh check "$tag" "$commit"

remote_tag="$(git ls-remote --tags origin "refs/tags/$tag" | cut -f1)"
if [ -n "$remote_tag" ] || git rev-parse -q --verify "refs/tags/$tag" >/dev/null; then
  [ "$move" = 1 ] || { echo "release.sh: $tag already exists; pass --move to move it" >&2; exit 1; }

  if is_draft="$(gh release view "$tag" --json isDraft --jq .isDraft 2>/dev/null)"; then
    if [ "$is_draft" != "true" ]; then
      echo "release.sh: $tag is a published release; it can't be moved. Cut a new version." >&2
      exit 1
    fi
  fi

  echo "== moving $tag"
  # A build still running for the old commit would attach its files to the
  # new draft, so stop it first.
  for id in $(gh run list --workflow build.yml --branch "$tag" --limit 20 \
                --json databaseId,status --jq '.[] | select(.status != "completed") | .databaseId'); do
    echo "   cancelling build run $id"
    run gh run cancel "$id"
  done
  if [ -n "${is_draft:-}" ]; then
    echo "   deleting draft release $tag"
    run gh release delete "$tag" --yes
  fi
  if [ -n "$remote_tag" ]; then
    echo "   deleting remote tag $tag"
    run git push --quiet origin ":refs/tags/$tag"
  fi
  if git rev-parse -q --verify "refs/tags/$tag" >/dev/null; then
    echo "   deleting local tag $tag"
    run git tag -d "$tag"
  fi
fi

echo "== tagging"
if [ "$sign" = 1 ]; then
  run env SSH_AUTH_SOCK="${AURA_SIGNING_SOCK:-${SSH_AUTH_SOCK:-}}" \
    git tag -s "$tag" "$commit" -m "Aura $version"
else
  run git tag -a "$tag" "$commit" -m "Aura $version"
fi
# Push this one tag by name, never --tags.
run git push --quiet origin "refs/tags/$tag"

if [ "$dry" = 1 ]; then
  echo "Dry run: nothing was changed."
else
  echo "Pushed $tag. The build makes a draft release:"
  echo "  gh run watch \$(gh run list --workflow build.yml --branch $tag --limit 1 --json databaseId --jq '.[0].databaseId')"
  echo "  gh release view $tag --web"
fi
