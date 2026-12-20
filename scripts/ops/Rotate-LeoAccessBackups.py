#!/usr/bin/env python3
"""Retention for encrypted Leo Access PostgreSQL backups.

Keep the union of:
  * every backup from the last N daily days;
  * the newest backup in each ISO week for the last N weekly days;
  * the newest backup in each calendar month for the last N monthly months;
  * the newest backup overall;
  * the explicitly supplied last-valid backup.

A single backup can satisfy more than one retention class. The script only
deletes files matching the expected encrypted-dump naming pattern and their
matching .sha256 files. Dry-run unless --apply is supplied.
"""

from __future__ import annotations

import argparse
import json
import re
from datetime import datetime, timedelta, timezone
from pathlib import Path

NAME_RE = re.compile(
    r"^(?P<db>.+)-(?P<stamp>\d{8}T\d{6}Z)\.dump\.enc$"
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dir", required=True, type=Path)
    parser.add_argument("--db", required=True)
    parser.add_argument("--last-valid", default=None, type=Path)
    parser.add_argument("--daily-days", type=int, default=3)
    parser.add_argument("--weekly-days", type=int, default=14)
    parser.add_argument("--monthly-months", type=int, default=2)
    parser.add_argument("--apply", action="store_true")
    return parser.parse_args()


def parse_stamp(path: Path, db: str) -> datetime | None:
    match = NAME_RE.match(path.name)
    if not match or match.group("db") != db:
        return None
    try:
        return datetime.strptime(match.group("stamp"), "%Y%m%dT%H%M%SZ").replace(
            tzinfo=timezone.utc
        )
    except ValueError:
        return None


def month_key(value: datetime) -> tuple[int, int]:
    return value.year, value.month


def previous_month(value: datetime, months_back: int) -> tuple[int, int]:
    year = value.year
    month = value.month - months_back
    while month <= 0:
        month += 12
        year -= 1
    return year, month


def main() -> int:
    args = parse_args()
    now = datetime.now(timezone.utc)
    backups: list[tuple[Path, datetime]] = []

    if args.dir.is_dir():
        for path in args.dir.iterdir():
            if not path.is_file():
                continue
            stamp = parse_stamp(path, args.db)
            if stamp is not None:
                backups.append((path, stamp))

    backups.sort(key=lambda item: item[1], reverse=True)
    if not backups:
        print(json.dumps({"kept": [], "deleted": [], "reason": "no backups"}))
        return 0

    keep: set[Path] = {backups[0][0]}

    if args.last_valid is not None:
        last_valid = args.last_valid
        if not last_valid.is_absolute():
            last_valid = args.dir / last_valid
        keep.add(last_valid)

    daily_cutoff = now - timedelta(days=args.daily_days)
    weekly_cutoff = now - timedelta(days=args.weekly_days)
    monthly_keys = {
        previous_month(now, offset) for offset in range(max(0, args.monthly_months))
    }

    weekly_seen: set[tuple[int, int]] = set()
    monthly_seen: set[tuple[int, int]] = set()

    for path, stamp in backups:
        if stamp >= daily_cutoff:
            keep.add(path)

        iso = stamp.isocalendar()
        week = (iso.year, iso.week)
        if stamp >= weekly_cutoff and week not in weekly_seen:
            weekly_seen.add(week)
            keep.add(path)

        month = month_key(stamp)
        if month in monthly_keys and month not in monthly_seen:
            monthly_seen.add(month)
            keep.add(path)

    deleted: list[str] = []
    for path, _stamp in backups:
        if path in keep:
            continue
        checksum = path.with_name(path.name + ".sha256")
        if args.apply:
            path.unlink(missing_ok=True)
            checksum.unlink(missing_ok=True)
        deleted.append(str(path))

    if args.apply:
        for checksum in args.dir.glob("*.dump.enc.sha256"):
            dump = checksum.with_name(checksum.name.removesuffix(".sha256"))
            if not dump.exists():
                checksum.unlink(missing_ok=True)

    result = {
        "kept": [str(path) for path, _ in backups if path in keep],
        "deleted": deleted,
        "apply": args.apply,
        "dailyDays": args.daily_days,
        "weeklyDays": args.weekly_days,
        "monthlyMonths": args.monthly_months,
        "lastValid": str(args.last_valid) if args.last_valid else None,
    }
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
