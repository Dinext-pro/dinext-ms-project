"""Check the recorded M01 passes from an interactive Project compatibility matrix."""

import argparse
import json
import re
from itertools import product
from pathlib import Path

EDITIONS = (2019, 2021, 2024)
INITIAL_START = "2027-03-09T09:00:00"
EDITED_START = "2027-03-10T09:00:00"


def verify(reports: list[dict], *, edition: int | None = None) -> list[str]:
    if edition is not None and edition not in EDITIONS:
        return [f"Unsupported Desktop edition: {edition}"]
    editions = EDITIONS if edition is None else (edition,)
    expected = set(product(editions, repeat=2))
    seen = set()
    source_hashes: dict[int, str] = {}
    errors = []
    for report in reports:
        if not isinstance(report, dict) or report.get("protocolVersion") != 1:
            errors.append("Unsupported evidence format")
            continue
        writer, reader = report.get("writer"), report.get("reader")
        if not all(
            isinstance(side, dict)
            and type(side.get("edition")) is int
            and side["edition"] in EDITIONS
            and isinstance(side.get("build"), str)
            and side["build"].strip()
            and side.get("version") == "16.0"
            and side.get("architecture") in ("x86", "x64", "arm64")
            and side.get("editionConfirmed") is True
            for side in (writer, reader)
        ):
            errors.append("Missing or unsupported Desktop edition, version, build or architecture")
            continue
        pair = (writer["edition"], reader["edition"])
        label = f"{pair[0]} → {pair[1]}"
        if pair not in expected:
            errors.append(f"{label}: pair outside the selected matrix")
            continue
        if pair in seen:
            errors.append(f"Duplicate pair {label}")
        seen.add(pair)
        digest = report.get("sourceSha256")
        if not isinstance(digest, str) or not re.fullmatch(r"[a-f0-9]{64}", digest):
            errors.append(f"{label}: source SHA-256 missing")
        elif source_hashes.setdefault(pair[0], digest) != digest:
            errors.append(f"{pair[0]}: source SHA-256 differs between readers")
        if not re.fullmatch(r"msproject\.mpp(?:\.\d+)?", str(report.get("nativeFormat", "")).lower()):
            errors.append(f"{label}: source was not opened as MPP")
        if report.get("initialSuccessorStart") != INITIAL_START:
            errors.append(f"{label}: initial dates do not match the calendar example")
        if report.get("reopenedSuccessorStart") != EDITED_START or report.get("reopenedDurationMinutes") != 960:
            errors.append(f"{label}: changed dates did not survive reopening")
        if report.get("cleanDesktopConfirmed") is not True:
            errors.append(f"{label}: clean Desktop observation missing")
        if report.get("noRecoveryOrConversionConfirmed") is not True:
            errors.append(f"{label}: recovery/conversion observation missing")
    errors.extend(f"Missing pair {writer} → {reader}" for writer, reader in sorted(expected - seen))
    return errors


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--edition", type=int, choices=EDITIONS, help="Verify just this same-edition pair.")
    parser.add_argument("evidence", nargs="+", type=Path)
    args = parser.parse_args()
    try:
        reports = [json.loads(file.read_text(encoding="utf-8-sig")) for file in args.evidence]
    except (OSError, ValueError) as error:
        parser.exit(2, f"{error}\n")
    errors = verify(reports, edition=args.edition)
    if errors:
        parser.exit(1, "\n".join(errors) + "\n")
    if args.edition is None:
        print(f"M01: all {len(EDITIONS) ** 2} Project Desktop pairs verified")
    else:
        print(f"M01: Project Desktop {args.edition} → {args.edition} verified")


if __name__ == "__main__":
    main()
