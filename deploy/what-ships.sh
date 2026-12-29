#!/usr/bin/env bash
# Prints, as Markdown, what a deploy of HEAD would ship: the text to read before approving it.
# Usage: deploy/what-ships.sh [last deployed commit]
set -euo pipefail
cd "$(dirname "$0")/.."
last=${1:-}

echo "## Deploying $(git log -1 --format=%h)"
echo

if [ -z "$last" ]; then
  echo "Nothing has been deployed from GitHub yet, so there is no list of changes. Pending migrations will be applied."
  exit
fi

commits=$(git log --no-merges --format='%h %s' "$last..HEAD")
if [ -z "$commits" ]; then
  echo "No new commits since the last deploy."
  exit
fi
echo '```'
echo "$commits"
echo '```'

migrations=$(git diff --name-only --diff-filter=A "$last" HEAD -- BudgetTracker.Domain/Migrations |
  grep -v '\.Designer\.cs$' || true)
echo
if [ -z "$migrations" ]; then
  echo "**Database:** no new migrations."
  exit
fi
echo "**Database migrations:**"
while read -r file; do
  # Only what Up() does: every Down() drops what its Up() added.
  up=$(sed -n '/void Up(/,/void Down(/p' "$file")
  if grep -qiE 'drop ?(table|column|schema)|deletedata|truncate|delete from' <<<"$up"; then
    echo "- $(basename "$file" .cs) — ⚠️ **deletes data**"
  else
    echo "- $(basename "$file" .cs)"
  fi
done <<<"$migrations"
