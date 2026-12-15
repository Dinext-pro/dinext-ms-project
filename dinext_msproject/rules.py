"""Versioned operations shared by the site and the Project client."""

import re
from collections.abc import Iterable, Mapping
from decimal import Decimal, localcontext
from typing import TypedDict

from dinext_msproject.exchange import ExchangeError, _digest, _valid_line

RULE_CATALOG = ("requiredWhen", "range", "step", "oneOf", "requiresOnline")
_RULE_ID = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}")
_LOGICAL_KEY = re.compile(r"task\.[a-zA-Z][a-zA-Z0-9_.]{0,61}")
_DECIMAL_LIMIT = 2**96 - 1
_MISSING = object()


class RuleIssue(TypedDict):
    id: str
    field: str
    severity: str
    code: str


class CatalogEntry(TypedDict):
    id: str
    code: str


class CatalogSnapshot(TypedDict):
    version: str
    entries: list[CatalogEntry]


def rules_version(rules: list[dict]) -> str:
    return _digest(["profile-rules", 1, sorted(rules, key=lambda rule: rule["id"])])


def _number(value: object) -> Decimal | None:
    if type(value) not in (int, float, Decimal):
        return None
    number = Decimal(str(value))
    if not number.is_finite() or number.copy_abs() > _DECIMAL_LIMIT:
        return None
    # Match the decimal representation used by the .NET Project adapter.
    if number.is_zero():
        return Decimal(0)
    digits = list(number.as_tuple().digits)
    exponent = number.as_tuple().exponent
    while exponent < 0 and digits[-1] == 0:
        digits.pop()
        exponent += 1
    if exponent < -28 or len(digits) + max(exponent, 0) > 29:
        return None
    coefficient = int("".join(map(str, digits))) * 10**max(exponent, 0)
    return number if coefficient <= _DECIMAL_LIMIT else None


def _scalar_kind(value: object) -> str | None:
    if isinstance(value, str):
        return "text"
    if type(value) is bool:
        return "flag"
    if _number(value) is not None:
        return "number"
    return None


def _same(left: object, right: object) -> bool:
    if _scalar_kind(left) != _scalar_kind(right):
        return False
    number = _number(left)
    return number == _number(right) if number is not None else type(left) is type(right) and left == right


def rule_error(rule: object, field_kinds: Mapping[str, str] | None = None) -> str | None:
    if not isinstance(rule, dict) or set(rule) != {"id", "field", "operator", "version", "severity", "parameters"}:
        return "invalid_rule"
    rule_id, field = rule["id"], rule["field"]
    if (
        not isinstance(rule_id, str) or not _RULE_ID.fullmatch(rule_id)
        or not isinstance(field, str) or not _LOGICAL_KEY.fullmatch(field)
        or rule["severity"] not in ("block", "warning")
        or not isinstance(rule["parameters"], dict)
    ):
        return "invalid_rule"
    operator, params = rule["operator"], rule["parameters"]
    if operator not in RULE_CATALOG or type(rule["version"]) is not int or rule["version"] != 1:
        return "unsupported_rule"
    kind = field_kinds.get(field) if field_kinds is not None else None
    if field_kinds is not None and kind is None:
        return "unknown_rule_field"

    if operator == "requiredWhen":
        if (
            set(params) != {"field", "equals"}
            or not isinstance(params["field"], str) or not _LOGICAL_KEY.fullmatch(params["field"])
            or params["field"] == field
            or (params["equals"] is not None and _scalar_kind(params["equals"]) is None)
        ):
            return "invalid_rule_parameters"
        condition_kind = field_kinds.get(params["field"]) if field_kinds is not None else None
        if field_kinds is not None and condition_kind is None:
            return "unknown_rule_field"
        if params["equals"] is not None and condition_kind not in (None, _scalar_kind(params["equals"])):
            return "invalid_rule_value"
    elif operator == "range":
        if set(params) != {"min", "max"} or kind not in (None, "number"):
            return "invalid_rule_parameters"
        minimum, maximum = _number(params["min"]), _number(params["max"])
        if minimum is None or maximum is None or minimum > maximum:
            return "invalid_rule_parameters"
    elif operator == "step":
        if set(params) != {"step", "origin"} or kind not in (None, "number"):
            return "invalid_rule_parameters"
        step = _number(params["step"])
        if step is None or step <= 0 or _number(params["origin"]) is None:
            return "invalid_rule_parameters"
    elif operator == "oneOf":
        values = params.get("values")
        if set(params) != {"values"} or not isinstance(values, list) or not 1 <= len(values) <= 256:
            return "invalid_rule_parameters"
        value_kind = _scalar_kind(values[0])
        if value_kind is None or kind not in (None, value_kind) or any(
            _scalar_kind(value) != value_kind for value in values
        ):
            return "invalid_rule_parameters"
    elif params or rule["severity"] != "block":
        return "invalid_rule_parameters"
    return None


def _violation(rule: dict, values: Mapping[str, object], online: bool) -> str | None:
    operator, params = rule["operator"], rule["parameters"]
    value = values.get(rule["field"], _MISSING)
    if operator == "requiredWhen":
        condition = values.get(params["field"], _MISSING)
        if condition is _MISSING:
            return "rule_context_missing"
        expected = params["equals"]
        kind = _scalar_kind(condition)
        if condition is not None and (
            kind is None or expected is not None and kind != _scalar_kind(expected)
        ):
            return "invalid_rule_value"
        missing = value is None or value is _MISSING or isinstance(value, str) and not value.strip()
        return "required" if missing and _same(condition, expected) else None
    if operator == "requiresOnline":
        return "requires_online" if not online and value is not _MISSING else None
    if value is None or value is _MISSING:
        return None
    if operator == "oneOf":
        if _scalar_kind(value) != _scalar_kind(params["values"][0]):
            return "invalid_rule_value"
        return None if any(_same(value, allowed) for allowed in params["values"]) else "value_not_allowed"
    number = _number(value)
    if number is None:
        return "invalid_rule_value"
    if operator == "range":
        return None if _number(params["min"]) <= number <= _number(params["max"]) else "outside_range"
    with localcontext() as context:
        context.prec = 64
        exact = (number - _number(params["origin"])) % _number(params["step"]) == 0
    return None if exact else "invalid_step"


def evaluate_rules(rules: Iterable[dict], values: Mapping[str, object], *, online: bool) -> list[RuleIssue]:
    issues: list[RuleIssue] = []
    for rule in rules:
        error = rule_error(rule)
        code = error or _violation(rule, values, online)
        if code is None:
            continue
        severity = "block" if error or code in ("rule_context_missing", "invalid_rule_value") else rule["severity"]
        issue = rule if isinstance(rule, dict) else {}
        rule_id, field = issue.get("id"), issue.get("field")
        issues.append({
            "id": rule_id if isinstance(rule_id, str) else "",
            "field": field if isinstance(field, str) else "",
            "severity": severity,
            "code": code,
        })
    return issues


def catalog_lookup(entries: Iterable[CatalogEntry], value: str | None, *, import_to_dinext: bool) -> str | None:
    if value is None:
        return None
    if not _valid_line(value):
        raise ExchangeError("invalid_catalog_value", 422)
    match, result = ("code", "id") if import_to_dinext else ("id", "code")
    matches = [entry[result] for entry in entries if entry[match] == value]
    if len(matches) != 1:
        raise ExchangeError("catalog_ambiguous" if matches else "unknown_catalog_value", 422)
    return matches[0]
