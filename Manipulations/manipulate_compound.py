#!/usr/bin/env python3
"""Budgeted compound actuator mutations; standard library only.

Example:
  python Manipulations/manipulate_compound.py --scene PickPlaceXYZ --count 100 --sizes 2 3 --seed 42
  python Manipulations/manipulate_compound.py --float-values '{"spX":[0,3.1,8.3],"spY":[0,5.5],"spZ":[0,5,10]}' --dry-run

Each selected (actuator variable, line number) assignment inside Execute is replaced.
Constructors are excluded unless --include-constructor is enabled.
Inputs, internal states, timers and counters are unchanged.
Coverage is measured over syntactic faults, not physical fault activation.
"""
import argparse
from collections import Counter
from dataclasses import dataclass
from decimal import Decimal, InvalidOperation
from hashlib import sha256
from itertools import combinations
from math import comb
import json
from pathlib import Path
import random
import re


def mask_noncode(source):
    """Hide C# comments and strings, preserving offsets and newlines."""
    pattern = r'//[^\n]*|/\*[\s\S]*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\''
    return re.sub(pattern, lambda m: "".join("\n" if c == "\n" else " " for c in m[0]), source)


@dataclass
class AssignmentSite:
    name: str
    kind: str
    tag: str
    start: int
    end: int
    rhs: str
    line: int
    values: list
    chain: tuple = ()

    @property
    def key(self):
        return f"{self.name}@L{self.line}"


def literal(value):
    try:
        number = Decimal(str(value))
    except InvalidOperation as exc:
        raise ValueError(f"Invalid numeric fault value: {value}") from exc
    if not number.is_finite():
        raise ValueError("Float fault values must be finite.")
    if abs(number) > Decimal("3.4028234e38"):
        raise ValueError("Fault value is outside the C# float range.")
    return format(number.normalize(), "f") + "f"


def constant(rhs, kind):
    rhs = rhs.strip()
    if kind == "Bit":
        return rhs if rhs in ("true", "false") else None
    if kind == "Int":
        return str(int(rhs)) if re.fullmatch(r"[+-]?\d+", rhs) else None
    if re.fullmatch(r"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?[fF]?", rhs):
        return literal(rhs.rstrip("fF"))
    return None


def discover(source, float_values, int_values=None, include_constructor=False):
    int_values = int_values or {}
    code = mask_noncode(source)
    method = re.search(r"\bpublic\s+override\s+void\s+Execute\s*\(\s*int\s+\w+\s*\)\s*\{", code)
    if not method:
        raise ValueError("Execute(int ...) was not found.")
    begin = method.end()
    depth, end = 1, begin
    while depth and end < len(code):
        depth += (code[end] == "{") - (code[end] == "}")
        end += 1
    if depth:
        raise ValueError("Unbalanced Execute braces.")
    ranges = [(begin, end - 1)]
    if include_constructor:
        scene_class = re.search(r"\bclass\s+(\w+)\s*:", code)
        if not scene_class:
            raise ValueError("Scene class was not found.")
        constructor = re.search(rf"\bpublic\s+{re.escape(scene_class[1])}\s*\(\s*\)\s*\{{", code)
        if not constructor:
            raise ValueError("Public parameterless constructor was not found.")
        ctor_begin = constructor.end()
        ctor_depth, ctor_end = 1, ctor_begin
        while ctor_depth and ctor_end < len(code):
            ctor_depth += (code[ctor_end] == "{") - (code[ctor_end] == "}")
            ctor_end += 1
        if ctor_depth:
            raise ValueError("Unbalanced constructor braces.")
        ranges.append((ctor_begin, ctor_end - 1))
    outputs = []
    declaration = re.compile(
        r'^\s*Memory(?P<kind>Bit|Float|Int)\s+(?P<name>\w+)\s*=\s*'
        r'MemoryMap\.Instance\.Get(?P=kind)\(@?"(?P<tag>[^"]+)",\s*MemoryType\.Output\);',
        re.MULTILINE)
    for match in declaration.finditer(source):
        # Exclude commented declarations even though their source text matches.
        name, kind = match["name"], match["kind"]
        if "backward" in name.lower():
            continue  # Recovery-only actuators are not fault-injection targets.
        if not code[match.start():match.end()].strip():
            continue
        assignments = []
        pattern = re.compile(rf"\b{re.escape(name)}\.Value\s*=\s*(?!=)([^;]+);")
        for assignment in (m for lo, hi in ranges for m in pattern.finditer(code, lo, hi)):
            left, right = assignment.span(1)
            rhs = source[left:right]
            assignments.append((left, right, rhs, source.count("\n", 0, left) + 1))
        if not assignments:
            continue
        if kind == "Int" and name not in int_values:
            continue  # Integer outputs must be explicitly opted in (exclude counters).
        if kind == "Bit":
            values = ["false", "true"]
        elif kind == "Int":
            values = []
            for value in int_values[name]:
                number = Decimal(str(value))
                if not number.is_finite() or number != number.to_integral_value() or not -2147483648 <= number <= 2147483647:
                    raise ValueError(f"Invalid Int32 value: {value}")
                values.append(str(int(number)))
        elif name in float_values:
            values = [literal(v) for v in float_values[name]]
        else:
            # Decimal arithmetic gives exactly 101 values without binary rounding drift.
            values = [literal(Decimal(i) / Decimal(10)) for i in range(101)]
        values = sorted(set(values))
        for left, right, rhs, line in assignments:
            chain = ()
            for chained in re.finditer(r"(?P<lhs>(?:\b\w+\.Value\s*=\s*){2,})(?P<rhs>[^;]+);", code):
                chain_start = chained.start()
                chain_end = chained.end()
                if chain_start <= left < chain_end:
                    targets = tuple(re.findall(r"(\w+)\.Value", chained["lhs"]))
                    rhs = source[chained.start("rhs"):chained.end("rhs")]
                    chain = (chain_start, chain_end, targets, rhs)
                    break
            options = [v for v in values if constant(rhs, kind) != v]
            if not options:
                raise ValueError(f"No effective replacement values for {name} at line {line}; "
                                 "provide more --float-values.")
            site = AssignmentSite(name, kind, match["tag"], left, right, rhs, line, options, chain)
            if any(existing.key == site.key for existing in outputs):
                raise ValueError(f"Multiple assignments to {name} on line {line}; separate them onto distinct lines.")
            outputs.append(site)
    unknown = set(float_values) - {a.name for a in outputs if a.kind == "Float"}
    if unknown:
        raise ValueError(f"Unknown/non-float actuator overrides: {sorted(unknown)}")
    unknown_int = set(int_values) - {a.name for a in outputs if a.kind == "Int"}
    if unknown_int:
        raise ValueError(f"Unknown/non-integer actuator overrides: {sorted(unknown_int)}")
    if not outputs:
        raise ValueError("No Boolean/float actuators assigned in Execute.")
    return sorted(outputs, key=lambda a: (a.line, a.name))


def capacities(sites, sizes):
    # Elementary symmetric sums; avoids enumerating C(n,k) subsets.
    dp = [1] + [0] * len(sites)
    for i, site in enumerate(sites):
        for k in range(i + 1, 0, -1):
            dp[k] += dp[k - 1] * len(site.values)
    return {k: dp[k] for k in sizes}


def allocate(count, capacity, weights=None):
    """Capacity-capped proportional allocation using exact integer remainders."""
    if count < 0 or any(c < 0 for c in capacity.values()):
        raise ValueError("Budget and capacities must be nonnegative.")
    weights = capacity if weights is None else weights
    if set(weights) != set(capacity) or any(w < 0 for w in weights.values()):
        raise ValueError("Allocation weights must be nonnegative and cover every size.")
    eligible_capacity = sum(c for k, c in capacity.items() if weights[k] > 0)
    if count > eligible_capacity:
        raise ValueError(f"Requested {count}; only {eligible_capacity} unique effective configurations exist.")
    quotas = dict.fromkeys(capacity, 0)
    remaining = count
    while remaining:
        active = [k for k in sorted(capacity) if weights[k] > 0 and quotas[k] < capacity[k]]
        total_weight = sum(weights[k] for k in active)
        budget = remaining
        remainders = {}
        capped = False
        for k in active:
            share, remainder = divmod(budget * weights[k], total_weight)
            room = capacity[k] - quotas[k]
            increment = min(share, room)
            quotas[k] += increment
            remaining -= increment
            remainders[k] = remainder
            capped |= share > room
        if capped:
            continue  # Redistribute overflow before rounding.
        for k in sorted(active, key=lambda k: (-remainders[k], k)):
            if remaining and quotas[k] < capacity[k]:
                quotas[k] += 1
                remaining -= 1
    return quotas


def load_history(paths, scene, source_hash, sites):
    allowed = {s.key: set(s.values) for s in sites}
    configurations, provenance = set(), []
    for path in paths:
        raw = path.read_bytes()
        manifest = json.loads(raw.decode("utf-8"))
        if manifest.get("scene") != scene or manifest.get("source_sha256") != source_hash:
            raise ValueError(f"History scene/source does not match current source: {path}")
        entries = list(manifest.get("history_configurations", []))
        entries.extend([(m["site"], m["replacement"]) for m in run["mutations"]]
                       for run in manifest["runs"])
        for entry in entries:
            config = tuple(sorted((str(site), str(value)) for site, value in entry))
            if not config or len(dict(config)) != len(config):
                raise ValueError(f"Invalid history configuration in {path}")
            for site, value in config:
                if site not in allowed or value not in allowed[site]:
                    raise ValueError(f"History site/value incompatible with current domain: {site}={value}")
            configurations.add(config)
        provenance.append({"path": str(path.resolve()), "sha256": sha256(raw).hexdigest()})
    return sorted(configurations), provenance


def choose(actuators, quotas, seed, pool_size, max_attempts, history=()):
    rng = random.Random(seed)
    variable_hits, pair_hits, value_hits = Counter(), Counter(), Counter()
    size_hits, seen, result = Counter(), set(history), []
    for config in sorted(seen):
        names = [site for site, _ in config]
        variable_hits.update(names)
        pair_hits.update(combinations(names, 2))
        value_hits.update(config)
    attempts = 0
    while any(size_hits[k] < quotas[k] for k in quotas):
        k = min((k for k in quotas if size_hits[k] < quotas[k]), key=lambda k: (size_hits[k], k))
        candidates = {}
        while len(candidates) < pool_size and attempts < max_attempts:
            attempts += 1
            group = sorted(rng.sample(actuators, k), key=lambda a: a.key)
            config = tuple((a.key, rng.choice(a.values)) for a in group)
            if config in seen:
                continue
            names = [name for name, _ in config]
            # Greedy coverage guidance; seeded randomness breaks ties.
            score = (sum(pair_hits[p] for p in combinations(names, 2)),
                     sum(variable_hits[n] for n in names),
                     sum(value_hits[item] for item in config))
            candidates[config] = score
            # Avoid wasting a full pool when fewer unique configurations remain.
            if len(candidates) >= min(pool_size, quotas[k] - size_hits[k]):
                break
        if not candidates:
            raise ValueError(f"Sampling budget exhausted after {attempts} attempts; selected {len(result)}. "
                             "Increase --max-attempts or reduce --count. No files were written.")
        best = min(candidates.values())
        config = rng.choice([c for c, score in candidates.items() if score == best])
        seen.add(config)
        result.append(config)
        size_hits[k] += 1
        names = [n for n, _ in config]
        variable_hits.update(names)
        pair_hits.update(combinations(names, 2))
        value_hits.update(config)
    return result, {
        "attempts": attempts,
        "history_count": len(set(history)),
        "coverage_scope": "Historical unique configurations plus new configurations.",
        "by_size": dict(size_hits),
        "by_site": {a.key: variable_hits[a.key] for a in actuators},
        "by_variable": {name: sum(variable_hits[a.key] for a in actuators if a.name == name)
                        for name in sorted({a.name for a in actuators})},
        "by_site_value": {a.key: {v: value_hits[(a.key, v)] for v in a.values} for a in actuators},
        "by_pair": {" + ".join(p): pair_hits[p] for p in combinations(sorted(a.key for a in actuators), 2)},
        "pairs_covered": len(pair_hits),
        "pairs_possible": len(actuators) * (len(actuators) - 1) // 2,
    }


def render(source, scene, class_name, config, actuators):
    edits, changed = [], []
    selected = dict(config)
    for site in actuators:
        if site.key in selected:
            value = selected[site.key]
            if not site.chain:
                replacement = f"({site.rhs.strip()}, {value}).Item2" if re.fullmatch(
                    r"\+\+\w+|\w+\+\+", site.rhs.strip()) else value
                edits.append((site.start, site.end, replacement))
            changed.append({"site": site.key, "variable": site.name, "line": site.line,
                            "type": site.kind, "tag": site.tag, "original": site.rhs.strip(),
                            "replacement": value, "changed": constant(site.rhs, site.kind) != value})
    chains = {site.chain for site in actuators if site.chain and site.key in selected}
    for start, end, targets, rhs in chains:
        temporary = "__compoundRhs" + str(start)
        statements = [f"bool {temporary} = {rhs};"]
        for target in reversed(targets):
            matches = [site for site in actuators if site.chain == (start, end, targets, rhs)
                       and site.name == target and site.key in selected]
            replacement = selected[matches[0].key] if matches else temporary
            statements.append(f"{target}.Value = {replacement};")
        edits.append((start, end, "{ " + " ".join(statements) + " }"))
    for start, end, value in sorted(edits, reverse=True):
        source = source[:start] + value + source[end:]
    source, classes = re.subn(rf"\bclass\s+{re.escape(scene)}\b", f"class {class_name}", source)
    source, constructors = re.subn(rf"\bpublic\s+{re.escape(scene)}\s*\(", f"public {class_name}(", source)
    if classes != 1 or constructors != 1:
        raise ValueError("Expected one scene class and one public constructor.")
    return source, changed


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--scene", default="PickPlaceXYZ")
    parser.add_argument("--count", type=int, default=100)
    parser.add_argument("--sizes", type=int, nargs="+", default=None,
                        help="Assignment-site counts per script; default: every integer from 2 to n inclusive.")
    parser.add_argument("--budget-basis", choices=["site-combinations", "configurations"],
                        default="site-combinations",
                        help="Proportional budget weights: C(n,k) or complete site/value configuration counts.")
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--candidate-pool", type=int, default=64)
    parser.add_argument("--max-attempts", type=int, default=100000)
    parser.add_argument("--float-values", default="{}", help="JSON object of actuator names to numeric value lists.")
    parser.add_argument("--int-values", default="{}", help="JSON mapping of opted-in integer actuator names to replacement lists.")
    parser.add_argument("--include-constructor", action="store_true",
                        help="Also manipulate actuator assignments in the public parameterless constructor.")
    parser.add_argument("--exclude-site", action="append", default=[],
                        help="Exclude an assignment site such as targetPosition@L64; repeatable.")
    parser.add_argument("--history-manifest", action="append", type=Path, default=[],
                        help="Previous campaign manifest; repeat to seed coverage and exclude old configurations.")
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    try:
        if min(args.count, args.candidate_pool, args.max_attempts) < 1:
            raise ValueError("Count, candidate pool and maximum attempts must be positive.")
        if not re.fullmatch(r"[A-Za-z_]\w*", args.scene):
            raise ValueError("Scene must be a simple C# class name.")
        overrides = json.loads(args.float_values, parse_float=Decimal)
        if not isinstance(overrides, dict) or any(not isinstance(v, list) or not v for v in overrides.values()):
            raise ValueError("--float-values must be a JSON object containing nonempty value lists.")
        int_overrides = json.loads(args.int_values, parse_float=Decimal)
        if not isinstance(int_overrides, dict) or any(not isinstance(v, list) or not v for v in int_overrides.values()):
            raise ValueError("--int-values must contain nonempty lists.")
        root = Path(__file__).resolve().parent
        source_path = root.parent / "Scenes" / (args.scene + ".cs")
        source = source_path.read_text()
        actuators = discover(source, overrides, int_overrides, include_constructor=args.include_constructor)
        unknown_exclusions = set(args.exclude_site) - {site.key for site in actuators}
        if unknown_exclusions:
            raise ValueError(f"Unknown excluded sites: {sorted(unknown_exclusions)}")
        actuators = [site for site in actuators if site.key not in args.exclude_site]
        sizes = sorted(set(args.sizes)) if args.sizes is not None else list(range(2, len(actuators) + 1))
        if not sizes or any(k < 2 or k > len(actuators) for k in sizes):
            raise ValueError(f"Assignment-site counts must be between 2 and {len(actuators)}.")
        capacity = capacities(actuators, sizes)
        weights = ({k: comb(len(actuators), k) for k in sizes}
                   if args.budget_basis == "site-combinations" else capacity)
        source_hash = sha256(source.encode()).hexdigest()
        history, history_sources = load_history(args.history_manifest, args.scene, source_hash, actuators)
        history_counts = Counter(len(config) for config in history)
        remaining_capacity = {k: capacity[k] - history_counts[k] for k in sizes}
        quotas = allocate(args.count, remaining_capacity, weights)
        configs, coverage = choose(actuators, quotas, args.seed, args.candidate_pool, args.max_attempts, history)
        output = args.output_dir or root / args.scene / "Compound"
        rendered, runs = [], []
        for config in configs:
            digest = sha256(json.dumps(config).encode()).hexdigest()[:12]
            name = f"{args.scene}_Compound_K{len(config)}_{digest}"
            text, mutations = render(source, args.scene, name, config, actuators)
            rendered.append((name + ".cs", text))
            runs.append({"file": name + ".cs", "class": name, "size": len(config), "mutations": mutations})
        manifest = {
            "scene": args.scene, "source_sha256": sha256(source.encode()).hexdigest(),
            "seed": args.seed, "requested_count": args.count, "sizes": sizes,
            "candidate_pool": args.candidate_pool, "max_attempts": args.max_attempts,
            "scope": ("Selected actuator assignments inside Execute and constructor." if args.include_constructor
                      else "Selected (actuator variable, line number) assignments inside Execute only; constructor unchanged."),
            "include_constructor": args.include_constructor,
            "site_count": len(actuators),
            "excluded_actuators": "Names containing backward (case-insensitive).",
            "excluded_sites": sorted(set(args.exclude_site)),
            "int_values": int_overrides,
            "float_domain": "Explicit overrides, otherwise [0, 10] inclusive with step 0.1.",
            "sites": [{"site": a.key, "variable": a.name, "line": a.line, "original": a.rhs.strip(),
                       "type": a.kind, "tag": a.tag, "values": a.values} for a in actuators],
            "budget_basis": args.budget_basis, "allocation_weights": weights,
            "capacity_by_size": capacity, "remaining_capacity_by_size": remaining_capacity,
            "history_sources": history_sources, "history_configurations": history,
            "quotas": quotas, "coverage": coverage, "runs": runs,
        }
        if not args.dry_run:
            if output.exists() and any(output.iterdir()):
                raise ValueError(f"Output directory is not empty: {output}. Choose a new --output-dir.")
            output.mkdir(parents=True, exist_ok=True)
            for name, text in rendered:
                (output / name).write_text(text)
            (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
        print(json.dumps({"output": str(output), "dry_run": args.dry_run,
                          "generated": len(runs), "site_count": len(actuators), "capacity": capacity,
                          "budget_basis": args.budget_basis, "allocation_weights": weights, "quotas": quotas,
                          "coverage": coverage}, indent=2))
    except (ValueError, OSError) as exc:
        parser.error(str(exc))


if __name__ == "__main__":
    main()
