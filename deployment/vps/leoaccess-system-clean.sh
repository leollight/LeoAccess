#!/usr/bin/env bash
set -euo pipefail

# Privileged, narrowly scoped OS cache cleanup used by the Leo Access Storage
# dashboard. Only journald archives, apt package caches, root build caches, the
# old public 1.3.0 agent and disabled snap revisions are touched.
before=0
for dir in /var/log/journal /var/cache/apt /root/.nuget /root/.npm /var/www/html; do
    if [ -e "$dir" ]; then
        size=$(du -sk "$dir" 2>/dev/null | awk '{print $1}')
        before=$((before + ${size:-0}))
    fi
done

journalctl --vacuum-size=100M >/dev/null 2>&1 || true
apt-get clean >/dev/null 2>&1 || true
rm -rf /root/.nuget /root/.npm
rm -f /var/www/html/LeoAccess.Host.Agent-*.exe

# Remove only disabled snap revisions; the active revision is always kept.
if command -v snap >/dev/null 2>&1; then
    snap list --all 2>/dev/null \
        | awk '$0 ~ /disabled/ {print $1, $3}' \
        | while read -r name revision; do
            [ -n "$name" ] && [ -n "$revision" ] || continue
            snap remove "$name" --revision="$revision" >/dev/null 2>&1 || true
        done
fi

after=0
for dir in /var/log/journal /var/cache/apt /root/.nuget /root/.npm /var/www/html; do
    if [ -e "$dir" ]; then
        size=$(du -sk "$dir" 2>/dev/null | awk '{print $1}')
        after=$((after + ${size:-0}))
    fi
done

removed=$(( (before - after) * 1024 ))
if [ "$removed" -lt 0 ]; then removed=0; fi
echo "removedBytes=$removed"
echo "OS caches cleaned safely (journald, apt, package caches, old public agent, disabled snaps)."
