#!/usr/bin/env bash
set -euo pipefail

# Privileged, narrowly scoped cleanup helper used by the Leo Access Storage
# dashboard. Supported requests (one line on stdin):
#   (empty)                      -> OS cache cleanup (legacy behaviour)
#   clean-os-caches              -> OS cache cleanup
#   delete-app-backup <base64>   -> delete one allow-listed rollback/package tree
#
# The delete path is re-validated here even though the backend already checked
# it: only /opt/leoaccess/app-pre-*, /opt/leoaccess/app-bak-* and
# /opt/leoaccess/backups/packages-* are accepted, symlinks are refused, the
# newest package backup is always kept, and entries younger than 30 minutes are
# left alone so an in-flight deployment is never destroyed.

APP_ROOT="${LEO_APP_ROOT:-/opt/leoaccess}"
BACKUP_ROOT="${APP_ROOT}/backups"

request=""
IFS= read -r request || true
request="${request%$'\r'}"

kv() {
    local path="$1"
    local bytes files dirs
    bytes="$(du -sb --apparent-size "$path" 2>/dev/null | awk '{print $1}')"
    files="$(find -P "$path" -type f 2>/dev/null | wc -l)"
    dirs="$(find -P "$path" -mindepth 1 -type d 2>/dev/null | wc -l)"
    printf 'removedBytes=%s\nremovedFiles=%s\nremovedDirs=%s\n' \
        "${bytes:-0}" "${files:-0}" "${dirs:-0}"
}

clean_os_caches() {
    local before=0 dir size after=0 removed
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
}

is_allowed_path() {
    local path="$1"
    case "$path" in
        "${APP_ROOT}/app-pre-"*|"${APP_ROOT}/app-bak-"*|"${APP_ROOT}/app-"*"-bak-"*|"${BACKUP_ROOT}/packages-"*)
            ;;
        *)
            return 1
            ;;
    esac

    # Exactly one extra path segment, no traversal, no empty name.
    local parent name
    parent="$(dirname -- "$path")"
    name="$(basename -- "$path")"
    [ -n "$name" ] || return 1
    [ "$name" != "." ] && [ "$name" != ".." ] || return 1
    case "$name" in
        *[!A-Za-z0-9._-]*) return 1 ;;
    esac

    if [[ "$path" == "${BACKUP_ROOT}/packages-"* ]]; then
        [ "$parent" = "$BACKUP_ROOT" ] || return 1
    else
        [ "$parent" = "$APP_ROOT" ] || return 1
    fi
    return 0
}

path_timestamp() {
    basename -- "$1" | sed -n 's/.*-\([0-9]\{8\}T[0-9]\{6\}Z\)$/\1/p'
}

timestamp_epoch() {
    local stamp="$1"
    date -u -d "${stamp:0:8} ${stamp:9:2}:${stamp:11:2}:${stamp:13:2}" +%s 2>/dev/null || echo 0
}

newest_package_backup() {
    local candidate stamp epoch best="" best_epoch=-1
    for candidate in "$BACKUP_ROOT"/packages-*; do
        [ -d "$candidate" ] || continue
        stamp="$(path_timestamp "$candidate")"
        if [ -n "$stamp" ]; then
            epoch="$(timestamp_epoch "$stamp")"
        else
            # Legacy package backups predate the timestamp suffix. Fall back to the
            # directory mtime so the newest one is still protected from deletion.
            epoch="$(stat -c %Y "$candidate" 2>/dev/null || echo 0)"
        fi
        if [ "$epoch" -gt "$best_epoch" ]; then
            best_epoch="$epoch"
            best="$candidate"
        fi
    done
    [ -n "$best" ] && printf '%s\n' "$best"
}

delete_app_backup() {
    local encoded="$1" path
    if ! command -v base64 >/dev/null 2>&1; then
        echo "ERR base64 is unavailable"
        return 1
    fi
    if ! path="$(printf '%s' "$encoded" | base64 -d 2>/dev/null)"; then
        echo "ERR invalid base64 path"
        return 1
    fi

    path="${path%$'\r'}"
    if ! is_allowed_path "$path"; then
        echo "ERR path is not in the cleanup allow-list"
        return 1
    fi
    if [ -L "$path" ]; then
        echo "ERR refusing symlink"
        return 1
    fi
    if [ ! -d "$path" ]; then
        echo "ERR path is not a directory"
        return 1
    fi
    local stamp
    stamp="$(path_timestamp "$path")"
    if [ -n "$stamp" ]; then
        local created now
        created="$(timestamp_epoch "$stamp")"
        now="$(date -u +%s)"
        if [ "$created" -gt 0 ] && [ $((now - created)) -lt 1800 ]; then
            echo "ERR path is younger than the 30-minute deployment guard"
            return 1
        fi
    elif [ -n "$(find -P "$path" -maxdepth 0 -mmin -30 2>/dev/null)" ]; then
        echo "ERR path is younger than the 30-minute deployment guard"
        return 1
    fi
    if [[ "$path" == "${BACKUP_ROOT}/packages-"* ]]; then
        local newest
        newest="$(newest_package_backup)"
        if [ -n "$newest" ] && [ "$path" = "$newest" ]; then
            echo "ERR newest package backup is preserved"
            return 1
        fi
    fi

    local stats
    stats="$(kv "$path")"
    rm -rf --one-file-system -- "$path" >/dev/null 2>&1 || true
    if [ -e "$path" ]; then
        echo "ERR delete failed (permission denied or path busy)"
        return 1
    fi
    echo "OK"
    printf '%s\n' "$stats"
}

case "$request" in
    delete-app-backup\ *)
        delete_app_backup "${request#delete-app-backup }"
        ;;
    ""|clean-os-caches)
        clean_os_caches
        ;;
    *)
        echo "ERR unsupported request"
        exit 1
        ;;
esac
