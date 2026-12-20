"""Validate pack settings and presets using the shell's settings rules.

Vendored unchanged from godot-couch-client tools/settings_schema.py (630b3c3) so the release gate needs no
Couch Client checkout. client-pack/test.sh fails when this copy differs from the sibling checkout's file.
"""
import math
import re


COMMON_FIELDS = {"key", "type", "label", "default"}
METADATA_FIELDS = {"group", "impact", "scope", "applies", "platforms", "help", "visibleWhen"}
GROUPS = ("performance", "display", "controls", "sound", "advanced")
IMPACTS = ("fps", "delay", "sharpness", "battery")
PLATFORMS = ("native", "web")
MAX_STEPS = 1000
STEP_TOLERANCE = 1e-9
RANGE_VALUE_RELATIVE_TOLERANCE = 8.881784197001252e-16
RANGE_VALUE_STEP_TOLERANCE = 0.001
KEY_PATTERN = re.compile(r"[a-z][a-z0-9_]{0,31}")


def _short_string(value, limit):
    return isinstance(value, str) and 1 <= len(value) <= limit


def _key(value):
    return isinstance(value, str) and KEY_PATTERN.fullmatch(value) is not None


def _number(value):
    if type(value) not in (int, float):
        return False
    try:
        return math.isfinite(value)
    except OverflowError:
        return False


def _range_ticks(item, value):
    # Godot reads JSON numbers as doubles.
    value, start, step = map(float, (value, item["min"], item["step"]))
    offset = value - start
    return offset / step if math.isfinite(offset) else value / step - start / step


def _round(ticks):
    # Godot rounds ties away from zero.
    fraction, whole = math.modf(ticks)
    return whole + math.copysign(1, fraction) if abs(fraction) >= 0.5 else whole


def _range_last_tick(item):
    ticks = _range_ticks(item, item["max"])
    nearest = _round(ticks)
    return nearest if abs(ticks - nearest) <= STEP_TOLERANCE else math.floor(ticks)


def _range_value(item, ticks):
    start, end, step = map(float, (item["min"], item["max"], item["step"]))
    offset = ticks * step
    value = start + offset if math.isfinite(offset) else (ticks + start / step) * step
    return min(max(value, start), end)


def accepts(item, value):
    """Check a value against an already validated setting definition."""
    if item["type"] == "bool":
        return isinstance(value, bool)
    if item["type"] == "enum":
        return isinstance(value, str) and any(option["value"] == value for option in item["options"])
    if item["type"] == "range":
        if not _number(value):
            return False
        value, start, end, step = map(float, (value, item["min"], item["max"], item["step"]))
        if not start <= value <= end:
            return False
        ticks = _range_ticks(item, value)
        if not math.isfinite(ticks):
            return False
        nearest = _round(ticks)
        if not 0 <= nearest <= _range_last_tick(item):
            return False
        if abs(ticks - nearest) <= STEP_TOLERANCE:
            return True
        # Subtracting a large minimum can lose precision. Compare with the
        # actual slider value, as in the shell's saved-value validation.
        candidate = _range_value(item, nearest)
        magnitude = max(abs(value), abs(start))
        tolerance = min(magnitude * RANGE_VALUE_RELATIVE_TOLERANCE, step * RANGE_VALUE_STEP_TOLERANCE)
        return abs(value - candidate) <= tolerance
    return False


def _valid_range(item):
    if not all(_number(item.get(key)) for key in ("min", "max", "step")):
        return False
    start, end, step = map(float, (item["min"], item["max"], item["step"]))
    return start < end and step > 0 and _range_ticks(item, end) <= MAX_STEPS + STEP_TOLERANCE


def _valid_options(options):
    if not isinstance(options, list) or not 1 <= len(options) <= 16:
        return False
    seen = set()
    for option in options:
        if (not isinstance(option, dict) or option.keys() != {"value", "label"}
                or not _short_string(option["value"], 32) or not _short_string(option["label"], 64)
                or option["value"] in seen):
            return False
        seen.add(option["value"])
    return True


def _valid_choices(choices, allowed):
    return (isinstance(choices, list) and 1 <= len(choices) <= len(allowed)
            and all(isinstance(choice, str) and choice in allowed for choice in choices)
            and len(set(choices)) == len(choices))


def _valid_metadata(item, seen):
    if (item.get("group", "performance") not in GROUPS
            or item.get("scope", "device") not in ("device", "host")
            or item.get("applies", "session") not in ("live", "reconnect", "session")):
        return False
    if "impact" in item and not _valid_choices(item["impact"], IMPACTS):
        return False
    if "platforms" in item and not _valid_choices(item["platforms"], PLATFORMS):
        return False
    if "help" in item and not _short_string(item["help"], 200):
        return False
    if "visibleWhen" in item:
        rule = item["visibleWhen"]
        if (not isinstance(rule, dict) or rule.keys() != {"key", "equals"}
                or not isinstance(rule["key"], str) or rule["key"] not in seen):
            return False
        dependency = seen[rule["key"]]
        if not accepts(dependency, rule["equals"]):
            return False
        if not set(item.get("platforms", PLATFORMS)) <= set(dependency.get("platforms", PLATFORMS)):
            return False
    return True


def valid_settings(schema, format=2):
    """Validate an array of settings for the given pack format (2 or 3)."""
    if format not in (2, 3) or not isinstance(schema, list) or len(schema) > (32 if format == 2 else 64):
        return False
    seen = {}
    for item in schema:
        if (not isinstance(item, dict) or not COMMON_FIELDS <= item.keys()
                or not _key(item["key"]) or item["key"] in seen or not _short_string(item["label"], 64)):
            return False
        setting_type = item["type"]
        required = COMMON_FIELDS
        if setting_type == "enum":
            required = COMMON_FIELDS | {"options"}
            if not _valid_options(item.get("options")):
                return False
        elif setting_type == "range":
            required = COMMON_FIELDS | {"min", "max", "step"}
            if not _valid_range(item):
                return False
        elif setting_type != "bool":
            return False
        if format == 2:
            if item.keys() != required:
                return False
        elif not item.keys() <= required | METADATA_FIELDS or not _valid_metadata(item, seen):
            return False
        if not accepts(item, item["default"]):
            return False
        seen[item["key"]] = item
    return True


def valid_presets(presets, schema):
    """Validate format-3 presets against the settings they refer to."""
    if not isinstance(presets, list) or len(presets) > 6 or not valid_settings(schema, 3):
        return False
    items = {item["key"]: item for item in schema}
    seen = set()
    for preset in presets:
        if (not isinstance(preset, dict) or not {"id", "label", "values"} <= preset.keys()
                or not preset.keys() <= {"id", "label", "values", "hint"}):
            return False
        if not _key(preset["id"]) or preset["id"] in seen or not _short_string(preset["label"], 24):
            return False
        if "hint" in preset and not _short_string(preset["hint"], 32):
            return False
        values = preset["values"]
        if not isinstance(values, dict) or not 1 <= len(values) <= 64:
            return False
        for key, value in values.items():
            if key not in items or not accepts(items[key], value):
                return False
        seen.add(preset["id"])
    return True
