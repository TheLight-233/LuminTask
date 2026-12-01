"""Render the README charts from the checked-in snapshot or measured reports."""

import argparse
import csv
import hashlib
import json
from pathlib import Path
from xml.sax.saxutils import escape


ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "docs" / "assets" / "benchmarks"
CORE_CASES = ("Order", "Mixed", "FanOut")
WIDTHS = (1, 32)
BACKEND = ("RuntimeAsync", "LuminTask", "UniTask")
UNITY = ("Task", "LuminTask", "UniTask")
LABELS = {"RuntimeAsync": "Runtime Async", "Task": "Native Task"}
COLORS = {"RuntimeAsync": "#64748B", "Task": "#64748B", "LuminTask": "#0891B2", "UniTask": "#8B5CF6"}
OWNED_MEMORY_LIBRARIES = ("LuminTask-1.0.7", "LuminTask", "UniTask")
OWNED_MEMORY_LABELS = {"LuminTask": "LuminTask 2.0", "LuminTask-1.0.7": "LuminTask 1.0.7", "UniTask": "UniTask"}
COLORS.update({"LuminTask 2.0": COLORS["LuminTask"], "LuminTask 1.0.7": COLORS["Task"]})
THEMES = {
    "light": {"background": "#FFFFFF", "border": "#D0D7DE", "ink": "#1F2328", "muted": "#59636E", "track": "#EAEEF2"},
    "dark": {"background": "#0D1117", "border": "#30363D", "ink": "#E6EDF3", "muted": "#9198A1", "track": "#21262D"},
}


def source(path):
    resolved = path.resolve()
    display = resolved.relative_to(ROOT).as_posix() if resolved.is_relative_to(ROOT) else path.name
    return {"report": display, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}


def quantity(cell, units):
    number, unit = cell.replace(",", "").split()
    return float(number) * units[unit]


def read_coreclr(path):
    report = path.read_text(encoding="utf-8-sig").splitlines()
    header = None
    cases = []
    for line in report:
        if not line.startswith("|"):
            continue
        cells = [cell.strip().strip("*") for cell in line.strip().strip("|").split("|")]
        if cells[0] == "Method":
            header = cells
        if not header or cells[0] not in BACKEND:
            continue
        row = dict(zip(header, cells))
        cases.append({
            "library": row["Method"], "scenario": row["Scenario"], "width": int(row["InFlight"]),
            "mean_ns": quantity(row["Mean"], {"ns": 1, "µs": 1_000, "μs": 1_000, "ms": 1_000_000}),
            "allocated_bytes": 0 if row["Allocated"] == "-" else int(quantity(row["Allocated"], {"B": 1, "KB": 1024})),
            "bdn_ratio": float(row["Ratio"]),
        })
    validate_cases(cases, CORE_CASES, BACKEND)
    return {
        **source(path),
        "environment": [line for line in "\n".join(report).split("```", 2)[1].splitlines() if line.strip()],
        "rows": cases,
    }


def read_csv(path):
    with path.open(encoding="utf-8-sig", newline="") as file:
        return list(csv.DictReader(file))


def validate_cases(rows, scenarios, libraries):
    expected = {(scenario, width, library) for scenario in scenarios for width in WIDTHS for library in libraries}
    actual = {(row["scenario"], row["width"], row["library"]) for row in rows}
    if actual != expected or len(rows) != len(expected):
        raise ValueError("The report must contain exactly one row per expected scenario, width and library")


def read_game(path):
    rows = []
    for row in read_csv(path):
        if row["scenario"] != "GameBusiness":
            continue
        rows.append({
            "library": row["library"], "scenario": row["scenario"], "width": int(row["width"]),
            "samples": int(row["samples"]),
            **{key: float(value) for key, value in row.items() if key.startswith("median_")},
        })
    validate_cases(rows, ("GameBusiness",), UNITY)
    return {**source(path), "environment": "Unity 6000.0.43f1 · Win64 IL2CPP · uncapped headless Player", "rows": rows}


def read_residency(path):
    rows = []
    for row in read_csv(path):
        if row["scenario"] != "GameBusiness":
            continue
        rows.append({
            "library": row["library"], "scenario": row["scenario"],
            **{key: None if key == "steady_mean_managed_after_gc_bytes" and not value else int(value)
               for key, value in row.items() if key not in ("library", "scenario")},
        })
    validate_cases(rows, ("GameBusiness",), UNITY)
    return {**source(path), "environment": "Unity 6000.0.43f1 · Win64 IL2CPP · default GC", "rows": rows}


def read_size(paths):
    rows = []
    for path in paths:
        for row in read_csv(path):
            library = {"Native Task": "Task", "LuminTask 2.0": "LuminTask"}.get(row["library"], row["library"])
            rows.append({
                "library": library, "target": row["target"],
                **{key: int(value) if value else None for key, value in row.items() if key.endswith("_bytes")},
            })
    expected = {("WebGL", library) for library in UNITY}
    actual = {(row["target"], row["library"]) for row in rows}
    if not expected <= actual or len(rows) != len(actual):
        raise ValueError("Provide one WebGL size row per library, with optional other targets and versions")
    return {
        "sources": [source(path) for path in paths],
        "environment": "Unity 2022.3.48f1c1 WebGL · IL2CPP Release, High stripping, OptimizeSize · gzip delivery",
        "rows": rows,
    }


def read_async_code(path):
    rows = [{"library": row["library"],
             **{key: int(value) if value else None for key, value in row.items() if key not in ("library", "target")}}
            for row in read_csv(path)]
    by_library = {row["library"]: row for row in rows}
    if len(by_library) != len(rows) or not {"LuminTask", "UniTask"} <= by_library.keys():
        raise ValueError("Provide one WebGL code attribution row per library")
    if len({row["async_state_machine_definitions"] for row in rows}) != 1:
        raise ValueError("WebGL code attribution requires the same async state machine coverage")
    return {**source(path), "rows": rows}


def read_cached_objects(path):
    rows = [{key: int(value) for key, value in row.items()} for row in read_csv(path)]
    if sorted(row["width"] for row in rows) != list(WIDTHS):
        raise ValueError("Provide cached object bounds for both game widths")
    return {**source(path), "rows": rows}


def read_owned_memory(path):
    rows, sources = [], []
    categories = ("idle pools and delegates", "pool index", "slot store", "scheduler", "total")
    for width in WIDTHS:
        for library in OWNED_MEMORY_LIBRARIES:
            summary = path / f"{library}-{width}" / "summary.csv"
            repeat = path / f"repeat-{library}-{width}" / "summary.csv"
            observed = []
            for capture in (summary, repeat):
                samples = read_csv(capture)
                if tuple(row["category"] for row in samples) != categories:
                    raise ValueError(f"Unexpected owner categories in {capture}")
                sizes = {row["category"]: int(row["instance_bytes"]) for row in samples}
                if sizes["total"] != sum(sizes[name] for name in categories[:-1]):
                    raise ValueError(f"Dump categories do not add up in {capture}")
                observed.append(sizes)
            # Compare actual snapshots using the conservative end of each pair.
            choose = max if library == "LuminTask" else min
            sizes = choose(observed, key=lambda sample: sample["total"])
            rows.append({"width": width, "library": library, "instance_bytes": sizes})
            sources.extend([source(summary), source(repeat)])
    return {"sources": sources, "rows": rows}


def time_label(ns):
    if ns >= 1_000_000:
        return f"{ns / 1_000_000:.3f} ms"
    if ns >= 1_000:
        return f"{ns / 1_000:.3f} µs"
    return f"{ns:.1f} ns"


def reduction(value, reference, unit):
    if unit == "KiB":
        amounts = f"{value / 1024:,.0f} vs {reference / 1024:,.0f} KiB"
    else:
        amounts = f"{value:,} vs {reference:,} B"
    if reference <= 0:
        return 0, f"— · {amounts}"
    ratio = (reference - value) / reference
    direction = "lower" if ratio >= 0 else "higher"
    return ratio, f"{abs(ratio):.1%} {direction} · {amounts}"


def render(title, subtitle, footer, panels, theme, relative=False):
    colors = THEMES[theme]
    width, margin, gap, panel_height = 940, 22, 24, 144
    columns = min(2, len(panels))
    panel_width = (width - margin * 2 - gap * (columns - 1)) // columns
    if relative and columns == 2:
        panel_height = 112
    height = 100 + ((len(panels) + columns - 1) // columns) * panel_height
    if relative:
        ratios = [value for _, entries in panels for _, value, _ in entries]
        shared_scale = min(0, *ratios), max(0.5, *ratios)
        footer += f" Bar scale {shared_scale[0]:.0%} to {shared_scale[1]:.0%}."
    lines = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}"',
        '     role="img" aria-labelledby="title desc" font-family="-apple-system,BlinkMacSystemFont,Segoe UI,Helvetica,Arial,sans-serif">',
        f'<title id="title">{escape(title)}</title><desc id="desc">{escape(subtitle + " " + footer)}</desc>',
        f'<rect x="0.5" y="0.5" width="{width - 1}" height="{height - 1}" rx="10" fill="{colors["background"]}" stroke="{colors["border"]}"/>',
    ]

    def add_text(x, y, label, size=13, weight=400, color="ink", align="start"):
        lines.append(f'<text x="{x}" y="{y}" font-size="{size}" font-weight="{weight}" '
                     f'text-anchor="{align}" fill="{colors[color]}">{escape(label)}</text>')

    add_text(margin, 30, title, 18, 600)
    add_text(margin, 52, subtitle, 12, color="muted")
    for index, (name, entries) in enumerate(panels):
        x = margin + index % columns * (panel_width + gap)
        top = 78 + index // columns * panel_height
        add_text(x, top, name, 14, 600)
        label_width, value_width = (114, 216) if relative else (104, 143)
        bar_x = x + label_width
        bar_width = panel_width - label_width - value_width
        if relative:
            minimum, maximum = shared_scale
        else:
            minimum = min(0, *(value for _, value, _ in entries))
            maximum = max(0, *(value for _, value, _ in entries))
        span = maximum - minimum or 1
        zero = bar_x - bar_width * minimum / span
        for row, (library, value, label) in enumerate(entries):
            y = top + 13 + row * 33
            weight = 600 if library in ("LuminTask", "LuminTask 2.0") or relative else 400
            add_text(x, y + 15, LABELS.get(library, library), weight=weight)
            lines.append(f'<rect x="{bar_x}" y="{y}" width="{bar_width}" height="22" rx="4" fill="{colors["track"]}"/>')
            if value:
                endpoint = bar_x + bar_width * (value - minimum) / span
                lines.append(f'<rect x="{min(zero, endpoint):.2f}" y="{y}" width="{abs(endpoint - zero):.2f}" '
                             f'height="22" rx="4" fill="{COLORS.get(library, COLORS["LuminTask"])}"/>')
            if relative and minimum < 0:
                lines.append(f'<path d="M {zero:.2f} {y} v 22" stroke="{colors["muted"]}"/>')
            add_text(x + panel_width, y + 15, label, 12, weight, align="end")
    add_text(margin, height - 15, footer, 11, color="muted")
    lines.append("</svg>")
    return "\n".join(lines) + "\n"


def get_chart_data(data):
    coreclr = {(row["scenario"], row["width"], row["library"]): row for row in data["coreclr"]["rows"]}
    core_panels = []
    for case in CORE_CASES:
        for width in WIDTHS:
            entries = []
            for library in BACKEND:
                row = coreclr[case, width, library]
                ns, allocated = row["mean_ns"], row["allocated_bytes"]
                entries.append((library, ns, f"{time_label(ns)} · {allocated:,} B"))
            core_panels.append((f"{case} · {width} in flight", entries))

    game = {(row["width"], row["library"]): row for row in data["unity_game"]["rows"]}
    game_panels = []
    residency = {(row["width"], row["library"]): row for row in data["unity_residency"]["rows"]}
    checkpoint_mean = "steady_mean_managed_checkpoint_bytes"
    has_checkpoints = all(checkpoint_mean in row for row in residency.values())
    heap_key = checkpoint_mean if has_checkpoints else "steady_median_managed_used_bytes"
    heap_label = "Mean heap occupancy" if has_checkpoints else "Steady heap occupancy"
    heap_footer = ("Growth subtracts the scene-ready baseline median from mean wave checkpoint occupancy."
                   if has_checkpoints else
                   "Growth subtracts the scene-ready baseline median. Values are LuminTask vs the reference library.")
    residency_panels = []
    for width in WIDTHS:
        wall = []
        active = []
        for library in UNITY:
            row = game[width, library]
            wall_ns = row["median_ns_per_batch"]
            active_ns = row["median_active_ns_per_wave"]
            wall.append((library, wall_ns, f"{time_label(wall_ns)} · {row['median_frames_per_wave']:.2f} fr"))
            active.append((library, active_ns, time_label(active_ns)))
        batch = "1 actor" if width == 1 else f"{width} actors"
        game_panels.extend([(f"{batch} · Wall time", wall), (f"{batch} · Active time", active)])

        occupied = {library: residency[width, library][heap_key] for library in UNITY}
        growth = {library: occupied[library] - residency[width, library]["baseline_median_managed_used_bytes"] for library in UNITY}
        for label, values in (("Managed heap growth", growth), (heap_label, occupied)):
            entries = [(library, *reduction(values["LuminTask"], values[library], "KiB")) for library in ("Task", "UniTask")]
            residency_panels.append((f"{batch} · {label}", entries))

    residency_subtitle = "LuminTask reductions vs each library · GameBusiness on Win64 · Default GC"
    if "unity_owned_memory" in data:
        residency_subtitle = "Win64 IL2CPP GameBusiness · Retained bytes and change from UniTask"
        heap_footer = "Default GC. Totals include idle objects, pool indexes, slots and schedulers."
        measured = {(row["width"], row["library"]): row["instance_bytes"]
                    for row in data["unity_owned_memory"]["rows"]}
        residency_panels = []
        for width in WIDTHS:
            batch = "1 actor" if width == 1 else f"{width} actors"
            for category, label in (("total", "Total owned objects"), ("idle pools and delegates", "Idle pool objects")):
                reference = measured[width, "UniTask"][category]
                entries = []
                for library in OWNED_MEMORY_LIBRARIES:
                    size = measured[width, library][category]
                    change = "" if library == "UniTask" else f" · {size / reference - 1:+.1%}".replace("-", "−")
                    entries.append((OWNED_MEMORY_LABELS[library], size, f"{size:,} B{change}"))
                residency_panels.append((f"{batch} · {label}", entries))
    elif "unity_cached_objects" in data:
        residency_subtitle = "LuminTask reductions vs UniTask · GameBusiness on Win64 · Default GC"
        heap_footer = "Idle node and owned delegate sizes include headers. UniTask uses the lower of two observed totals."
        residency_panels = []
        for row in sorted(data["unity_cached_objects"]["rows"], key=lambda row: row["width"]):
            upper = row["lumin_idle_objects_upper_bytes"]
            measured = min(row["unitask_idle_objects_run_a_bytes"], row["unitask_idle_objects_run_b_bytes"])
            ratio = (measured - upper) / measured
            comparison = f"≥{ratio:.1%} lower · ≤{upper:,} vs {measured:,} B"
            width = "1 actor" if row["width"] == 1 else f'{row["width"]} actors'
            residency_panels.append((f"{width} · idle objects and delegates", [("UniTask", ratio, comparison)]))

    if "unity_async_code" in data:
        code = {row["library"]: row for row in data["unity_async_code"]["rows"]}
        runtime_metric = ("runtime_registered_wasm_bytes" if "runtime_registered_wasm_bytes" in code["LuminTask"]
                          else "library_registered_wasm_bytes")
        metrics = (("Combined", "async_wasm_union_bytes"),
                   ("Library runtime", runtime_metric),
                   ("Game async methods", "campaign_generated_wasm_bytes"))
        code_entries = [(label, *reduction(code["LuminTask"][metric], code["UniTask"][metric], "B"))
                        for label, metric in metrics]
        size_title = "Unity IL2CPP · WebGL async code"
        size_subtitle = "LuminTask reductions vs UniTask · Same game and build settings"
        size_footer = "Unity 2022.3.48f1c1 · Release · High stripping · OptimizeSize. Combined bodies are deduplicated."
        size_panels = [("Attributed Wasm function bodies", code_entries)]
    else:
        size = {(row["target"], row["library"]): row for row in data["unity_size"]["rows"]}
        size_entries = []
        for label, metric in (("Metadata", "metadata_bytes"), ("Wasm code", "code_section_bytes"), ("Delivered files", "shipped_bytes")):
            baseline = size["WebGL", "Task"][metric]
            lumin = size["WebGL", "LuminTask"][metric] - baseline
            uni = size["WebGL", "UniTask"][metric] - baseline
            size_entries.append((label, *reduction(lumin, uni, "B")))
        size_title = "Unity IL2CPP · WebGL game build size"
        size_subtitle = "LuminTask reductions vs UniTask · Net size above the same built-in Task scene"
        size_footer = "Unity 2022.3.48f1c1 · Release · High stripping · OptimizeSize. Values are LuminTask vs UniTask."
        size_panels = [("WebGL · Net additional bytes", size_entries)]

    return {
        "coreclr": ("CoreCLR backend · .NET 11", "BenchmarkDotNet mean time and managed allocations per batch",
                    "Order, mixed synchronous/asynchronous, and fan-out workflows. Scale per panel.", core_panels),
        "unity-game": ("Unity IL2CPP · GameBusiness", "Median per wave · uncapped Win64 Player",
                       "Active time covers Update, PostLateUpdate, launch and consume. fr is observed frames per wave.", game_panels),
        "unity-residency": ("Unity IL2CPP · Continuous residency", residency_subtitle,
                            heap_footer, residency_panels),
        "unity-size": (size_title, size_subtitle, size_footer, size_panels),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--coreclr", type=Path, help="BenchmarkDotNet GitHub Markdown report")
    parser.add_argument("--game", type=Path, help="Unity Game medians.csv")
    parser.add_argument("--residency", type=Path, help="Unity Game residency-summary.csv")
    parser.add_argument("--size", type=Path, nargs="+", help="WebGL size CSV or matched size CSVs containing WebGL")
    parser.add_argument("--async-code", type=Path, help="WebGL attributed async function size CSV")
    memory = parser.add_mutually_exclusive_group()
    memory.add_argument("--cached-objects", type=Path, help="Win64 cached object size bounds CSV")
    memory.add_argument("--owned-memory", type=Path, help="Root of the Win64 CDB dump comparisons and their repeats")
    parser.add_argument("--snapshot", type=Path, default=ASSETS / "summary.json", help="Input when measured reports are omitted")
    parser.add_argument("--output", type=Path, default=ASSETS)
    args = parser.parse_args()
    reports = (args.coreclr, args.game, args.residency, args.size)
    if any(reports) and not all(reports):
        parser.error("provide all four measured report inputs, or regenerate from --snapshot")
    if all(reports):
        data = {
            "coreclr": read_coreclr(args.coreclr), "unity_game": read_game(args.game),
            "unity_residency": read_residency(args.residency), "unity_size": read_size(args.size),
        }
    else:
        data = json.loads(args.snapshot.read_text(encoding="utf-8"))
    if args.async_code:
        data["unity_async_code"] = read_async_code(args.async_code)
    if args.cached_objects:
        data.pop("unity_owned_memory", None)
        data["unity_cached_objects"] = read_cached_objects(args.cached_objects)
    if args.owned_memory:
        data["unity_owned_memory"] = read_owned_memory(args.owned_memory)
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "summary.json").write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    for name, (title, subtitle, footer, panels) in get_chart_data(data).items():
        relative = name == "unity-size" or (name == "unity-residency" and "unity_owned_memory" not in data)
        for theme in THEMES:
            (args.output / f"{name}-{theme}.svg").write_text(
                render(title, subtitle, footer, panels, theme, relative=relative),
                encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
