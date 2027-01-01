#!/usr/bin/env bash
# Verify the pull_request checkout before emitting NUL-delimited paths relative to src.
set -euo pipefail
export GIT_NO_REPLACE_OBJECTS=1

# A missing or inconsistent event must never look like an empty diff.
fail() { echo "Validate: $*" >&2; exit 1; }
[[ ${GITHUB_EVENT_NAME:?} == pull_request ]] || fail "Expected a pull_request event"
for sha in "${GITHUB_SHA:?}" "${GITHUB_BASE_SHA:?}" "${GITHUB_HEAD_SHA:?}"; do
  [[ $sha =~ ^[0-9a-f]{40}$ ]] || fail "Invalid event SHA"
  git cat-file -e "$sha^{commit}"
done
checkout=$(git rev-parse --verify HEAD)
[[ $checkout == "$GITHUB_SHA" ]] || fail "Checkout differs from the event merge"
parents=$(git show -s --format=%P "$checkout")
read -r base head extra <<< "$parents"
[[ -n $base && $head == "$GITHUB_HEAD_SHA" && -z $extra ]] || fail "Unexpected merge parents"
git merge-base --is-ancestor "$GITHUB_BASE_SHA" "$base" || fail "Cannot verify event base ancestry"
forks=$(git merge-base --all "$base" "$head")
[[ -n $forks ]] || fail "No merge base"
echo "Validate: merge=$checkout base=$base head=$head eventBase=$GITHUB_BASE_SHA forks=$forks" >&2

# Check the actual merge even when the PR and receiving branch resolved a file differently.
git diff --check "$base" "$checkout" >&2
mapfile -t comparisons <<< "$forks"
if (( ${#comparisons[@]} == 2 )); then
  # Verify the input trees before merge-tree can recreate a missing object.
  trees=()
  for revision in "$base" "$head" "$checkout" "${comparisons[@]}"; do
    trees+=("$revision^{tree}")
  done
  git rev-list --objects --missing=error "${trees[@]}" > /dev/null
  # A clean merge of both common ancestors excludes changes inherited from either.
  # On conflict keep both checks, as for larger sets of common ancestors.
  if shared=$(git merge-tree --write-tree "${comparisons[@]}"); then
    comparisons=("$shared")
  elif (( $? != 1 )); then
    fail "Cannot merge common ancestors"
  fi
fi
for comparison in "${comparisons[@]}"; do
  git diff --check "$comparison" "$head" >&2
done

# Always include the merged destinations, even when the receiving branch renamed a file.
cd src
export LC_ALL=C
tmp=$(mktemp -d)
trap 'rm -f "$tmp"/{merged,pr,exclusive,surviving,extra}; rmdir "$tmp"' EXIT
# Treat rename and copy destinations as additions, preserving literal paths.
changed() {
  git diff --relative --no-renames --name-only -z --diff-filter=AMT "$1" "$2" -- '*.fs' '*.fsi' '*.fsx'
}
changed "$base" "$checkout" > "$tmp/merged"
for fork in "${comparisons[@]}"; do
  changed "$fork" "$head" >> "$tmp/pr"
done

# A criss-cross can make one common ancestor's files look new relative to another.
# Only supplement the merge diff with paths touched on the PR side of the history.
if [[ $forks == *$'\n'* ]]; then
  git -C .. log --full-history --diff-merges=combined --no-renames --format= --name-only -z "$base..$head" |
    sed -zn 's|^src/||p' | sort -zu > "$tmp/exclusive"
  sort -zu "$tmp/pr" | comm -z -12 - "$tmp/exclusive" > "$tmp/extra"
else
  sort -zu "$tmp/pr" > "$tmp/extra"
fi

# The immutable tree determines survival. A missing working file must still fail validation.
git ls-tree -rz --name-only "$checkout" | sort -zu > "$tmp/surviving"
comm -z -12 "$tmp/extra" "$tmp/surviving" | sort -zu "$tmp/merged" -
