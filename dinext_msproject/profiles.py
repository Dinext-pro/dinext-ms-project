"""Validate field mappings against the site's metadata and supported Project columns."""

import re
from collections.abc import Callable, Collection
from dataclasses import dataclass
from typing import TypedDict

from dinext_msproject.exchange import _digest

TEMPLATES = ("managed-plan", "initial-import", "internal-export", "contractor-export")
_PROJECT_FIELDS = {"Text": ("text", 30), "Number": ("number", 20), "Flag": ("flag", 20), "Date": ("date", 10)}
_KEY = re.compile(r"task\.[a-zA-Z][a-zA-Z0-9_.]{0,61}")
_FIELD = re.compile(r"[a-zA-Z][a-zA-Z0-9_]{0,63}")
_PROJECT_SLOT = re.compile(r"pjTask(Text|Number|Flag|Date)([1-9][0-9]?)")
_CATALOG = re.compile(r"catalog\.[a-zA-Z][a-zA-Z0-9_.]{0,61}")


@dataclass(frozen=True)
class TaskField:
    kind: str
    can_write: bool
    external: bool


class ProfileIssue(TypedDict):
    key: str
    code: str


class ProfilePreview(TypedDict):
    profileHash: str | None
    issues: list[ProfileIssue]


def _object(value: object, fields: set[str]) -> bool:
    return isinstance(value, dict) and set(value) == fields


def _matches(pattern: re.Pattern[str], value: object) -> bool:
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def _column_kind(field: object) -> str | None:
    match = _PROJECT_SLOT.fullmatch(field) if isinstance(field, str) else None
    if not match:
        return None
    kind, limit = _PROJECT_FIELDS[match[1]]
    return kind if int(match[2]) <= limit else None


def project_columns() -> list[str]:
    return [f"pjTask{column}{index}" for column, (_, limit) in _PROJECT_FIELDS.items() for index in range(1, limit + 1)]


def _mapping_syntax_error(item: object, template: str) -> str | None:
    if not isinstance(item, dict) or set(item) - {"key", "source", "target", "direction", "transform"}:
        return "invalid_mapping"
    source, target = item.get("source"), item.get("target")
    direction = item.get("direction")
    if not _matches(_KEY, item.get("key")) or direction not in ("both", "import", "export"):
        return "invalid_mapping"
    if (template in ("contractor-export", "internal-export") and direction != "export") or (
        template == "initial-import" and direction != "import"
    ):
        return "invalid_direction"
    if not _object(source, {"doctype", "field"}) or source["doctype"] != "Task" or not _matches(_FIELD, source["field"]):
        return "invalid_source"
    if not _object(target, {"entity", "field"}) or target["entity"] != "Task":
        return "invalid_target"
    kind = _column_kind(target["field"])
    if kind is None:
        return "invalid_target"
    if "transform" in item:
        transform = item["transform"]
        if (
            not _object(transform, {"id", "version", "catalog"})
            or transform["id"] != "lookupByCode"
            or type(transform["version"]) is not int
            or transform["version"] != 1
            or not _matches(_CATALOG, transform["catalog"])
        ):
            return "unsupported_transform"
    return None


def _mapping_error(
    item: dict, template: str, source_field: Callable[[str], TaskField | None], occupied: Collection[str]
) -> str | None:
    source, target = item["source"], item["target"]
    direction = item["direction"]
    kind = _column_kind(target["field"])
    if target["field"] in occupied:
        return "occupied_project_field"
    metadata = source_field(source["field"])
    if not metadata:
        return "unknown_source"
    if template == "contractor-export" and not metadata.external:
        return "private_source"
    if direction in ("both", "import") and not metadata.can_write:
        return "read_only_source"
    if "transform" in item:
        if template == "contractor-export":
            return "unverified_external_transform"
        if kind != "text" or metadata.kind not in ("text", "code"):
            return "field_type_mismatch"
    elif metadata.kind != kind:
        return "field_type_mismatch"
    return None


def draft_issues(profile: object) -> list[ProfileIssue]:
    if not _object(profile, {"schemaVersion", "template", "mappings"}):
        return [{"key": "", "code": "invalid_profile"}]
    if type(profile["schemaVersion"]) is not int or profile["schemaVersion"] != 1:
        return [{"key": "", "code": "schema_unsupported"}]
    template = profile["template"]
    if (
        not _object(template, {"id", "version"})
        or type(template["version"]) is not int
        or template["version"] != 1
        or not isinstance(template["id"], str)
        or template["id"] not in TEMPLATES
    ):
        return [{"key": "", "code": "unsupported_template"}]
    mappings = profile["mappings"]
    if not isinstance(mappings, list) or len(mappings) > 256:
        return [{"key": "", "code": "invalid_mappings"}]
    issues: list[ProfileIssue] = []
    for item in mappings:
        key = item.get("key") if isinstance(item, dict) else None
        error = _mapping_syntax_error(item, template["id"])
        if error:
            issues.append({"key": key if _matches(_KEY, key) else "", "code": error})
    return issues


def preview(
    profile: dict, source_field: Callable[[str], TaskField | None], *, occupied: Collection[str] = ()
) -> ProfilePreview:
    issues = draft_issues(profile)
    if issues:
        return {"profileHash": None, "issues": issues}
    template = profile["template"]
    mappings = profile["mappings"]
    used: set[tuple[str, str]] = set()
    for item in mappings:
        key = item["key"]
        error = _mapping_error(item, template["id"], source_field, occupied)
        if error:
            issues.append({"key": key, "code": error})
            continue
        destinations = {("key", key)}
        if item["direction"] != "import":
            destinations.add(("export", item["target"]["field"]))
        if item["direction"] != "export":
            destinations.add(("import", item["source"]["field"]))
        if destinations & used:
            issues.append({"key": key, "code": "target_conflict"})
        else:
            used.update(destinations)
    if issues:
        return {"profileHash": None, "issues": issues}
    effective = {**profile, "mappings": sorted(mappings, key=lambda item: item["key"])}
    return {"profileHash": _digest(effective), "issues": []}
