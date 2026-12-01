"""Attribute cached object sizes from existing Win64 GameBusiness residency runs."""

import argparse
import csv
from functools import cache
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from CacheLayout.native_sizes import read_native_sizes


GAME = "GameBusiness"
LIBRARIES = ("LuminTask", "UniTask")
OBJECT_HEADER = 16
ARRAY_HEADER = 32
SLOTS_PER_PAGE = 32
LOOP_TIMINGS = 17
ARRAYS_PER_LOOP = 3
IDLE_NODE_INTERFACE = "LuminThread.Utility.ILuminCacheNode"
BOX = "LuminThread.CompilerServices.StateMachineBox"
FORGET = "LuminThread.Utility.ForgetBlock"
COMBINER = "LuminThread.TaskSource.Promise.CombinerNode"
TUPLE_JOIN = "LuminThread.TaskSource.Promise.TupleJoin`2"
STATE_TUPLE = "LuminThread.Utility.StateTuple`1"
UNITY_RECEIPT_KEYS = ("unity", "unity_revision", "backend", "compiler_configuration",
                      "code_generation", "stripping", "campaign_template_sha256")
POOL_REPORT = re.compile(r"unitask_pool=(\d+) (.+)")
REPORT_NAME = re.compile(r"GameBusiness-(\d+)-\d+-(LuminTask|UniTask)\.txt")
WORDS = {
    **dict.fromkeys(("Boolean", "SByte", "Byte"), 1),
    **dict.fromkeys(("Char", "Int16", "UInt16"), 2),
    **dict.fromkeys(("Int32", "UInt32", "Single"), 4),
    **dict.fromkeys(("Int64", "UInt64", "Double", "IntPtr", "UIntPtr"), 8),
}


def align(value, alignment):
    return (value + alignment - 1) & -alignment


def require(condition, message):
    if not condition:
        raise ValueError(message)


def runtime_type(display):
    if display.endswith("[]"):
        return ("$reference", ())
    if "[" not in display:
        return (display.replace("+", "/"), ())
    name, payload = display.split("[", 1)
    require(payload.endswith("]"), f"Invalid runtime type {display}")
    parameters = []
    payload = payload[:-1]
    depth = start = 0
    for index, char in enumerate(payload):
        if char == "[":
            depth += 1
        elif char == "]":
            depth -= 1
        elif char == "," and depth == 0:
            parameters.append(runtime_type(payload[start:index]))
            start = index + 1
    require(depth == 0, f"Invalid runtime type {display}")
    return (name.replace("+", "/"), tuple(parameters + [runtime_type(payload[start:])]))


def field_type(specification, arguments):
    if "parameter" in specification:
        return arguments[specification["parameter"]]
    if specification.get("reference"):
        return ("$reference", ())
    return (specification["name"], tuple(field_type(arg, arguments) for arg in specification.get("arguments", ())))


class Win64FieldLayout:
    """MSVC field layout from Unity's libil2cpp metadata/FieldLayout.cpp and vm/Class.cpp."""

    def __init__(self, definitions):
        self.definitions = definitions

    @cache
    def field(self, value):
        name, _ = value
        if name == "$reference":
            return (8, 8, True)
        primitive = WORDS.get(name.removeprefix("System.")) if name.startswith("System.") else None
        if primitive is not None:
            return (primitive, primitive, False)
        if not self.definitions[name]["value"]:
            return (8, 8, True)
        return self.instance(value)

    @cache
    def instance(self, value):
        name, arguments = value
        definition = self.definitions[name]
        parent = definition.get("parent")
        if definition["value"]:
            size, alignment, has_references = 0, 1, False
        elif not parent or parent["name"] == "System.Object":
            size, alignment, has_references = OBJECT_HEADER, 8, False
        else:
            parent_type = (parent["name"], tuple(field_type(arg, arguments) for arg in parent.get("arguments", ())))
            size, alignment, has_references = self.instance(parent_type)

        fields = [(entry, self.field(field_type(entry["type"], arguments))) for entry in definition["fields"]]
        has_references |= any(field[2] for _, field in fields)
        packing = 0 if has_references else definition["pack"]
        for entry, (width, boundary, _) in fields:
            if packing > 0:
                boundary = min(boundary, packing)
            offset = size
            if definition["explicit"] and not arguments:
                offset = entry["offset"] + (0 if definition["value"] else OBJECT_HEADER)
            size = max(size, align(offset, boundary) + max(width, 1))
            alignment = max(alignment, boundary)
        return (align(max(size, definition["prescribed"], 1), alignment), alignment, has_references)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_receipts(players):
    receipts = {library: read_json(path / "build-inputs.json") for library, path in players.items()}
    lumin, uni = (receipts[library] for library in LIBRARIES)
    for key in UNITY_RECEIPT_KEYS:
        require(lumin[key] == uni[key], f"Player receipts disagree on {key}")
    for key in ("GameResidency.cs", "Gameplay.cs", "MiniGame.cs", "BusinessWorkload.cs"):
        require(lumin["source_sha256"][key] == uni["source_sha256"][key], f"Player receipts disagree on {key}")
    require(lumin["fixture"] == uni["fixture"] == "Game" and lumin["backend"] == "IL2CPP",
            "Expected two IL2CPP Game players")
    return lumin["unity"]


def find_cecil(args, unity):
    if args.cecil:
        path = args.cecil.resolve()
    else:
        editor = args.unity_editor
        if editor is None:
            program_files = Path(os.environ.get("ProgramFiles", "C:/Program Files"))
            editor = program_files / "Unity" / "Hub" / "Editor" / unity / "Editor"
        elif editor.suffix.lower() == ".exe":
            editor = editor.parent
        path = editor.resolve() / "Data" / "il2cpp" / "build" / "deploy" / "Mono.Cecil.dll"
    require(path.is_file(), f"Mono.Cecil.dll missing at {path}. Set --unity-editor or --cecil.")
    return path


def read_metadata(player, cecil, destination):
    candidates = list((player / "output").glob("*DontShip*/Managed"))
    require(len(candidates) == 1, f"Expected the stripped Managed directory in {player / 'output'}")
    helper = Path(__file__).resolve().parent / "CacheLayout" / "read-metadata.ps1"
    subprocess.run(["pwsh", "-NoProfile", "-File", str(helper), "-ManagedDirectory", str(candidates[0]),
                    "-Cecil", str(cecil), "-Output", str(destination)], check=True)
    return read_json(destination)


def read_reports(residency, unity):
    reports = {}
    for path in sorted(residency.glob(f"{GAME}-*.txt")):
        match = REPORT_NAME.fullmatch(path.name)
        if not match:
            continue
        width, library = int(match[1]), match[2]
        lines = path.read_text(encoding="utf-8-sig").splitlines()
        require({f"library={library}", f"unity={unity}", "backend=IL2CPP", "platform=WindowsPlayer",
                 "pointer_bytes=8", "status=passed"}.issubset(lines), f"Unexpected Player report {path.name}")
        reports.setdefault(width, {key: [] for key in LIBRARIES})[library].append((path, lines))
    require(reports, f"No completed {GAME} residency reports in {residency}")
    for width, group in reports.items():
        require(all(len(runs) >= 2 for runs in group.values()),
                f"Width {width} needs at least two reports for each library")
        workload = {(row["batches"], row["checksum"]) for runs in group.values() for path, lines in runs
                    for row in read_steady_rows(path, lines, width)}
        require(len(workload) == 1, f"Width {width} must use the same steady workload in all reports")
    return reports


def read_steady_rows(path, lines, width):
    header = next((line for line in lines if line.startswith("residency_scenario,")), None)
    require(header, f"Missing residency data header in {path.name}")
    rows = list(csv.DictReader([header, *(line for line in lines if line.startswith(f"{GAME},{width},steady,"))]))
    require(rows, f"Missing steady windows in {path.name}")
    return rows


def derives_idle_node(types, definition):
    if IDLE_NODE_INTERFACE in definition["interfaces"]:
        return True
    parent = definition.get("parent")
    if parent and parent["name"] in types:
        return derives_idle_node(types, types[parent["name"]])
    return False


def verify_lumin_layout(metadata, native):
    expected = {
        f"{BOX}`1::ClearAndReturn", f"{FORGET}::Schedule", f"{FORGET}::Run", f"{COMBINER}::Exit",
        "LuminThread.Utility.StatePool`1::ReturnCleared", "LuminThread.Utility.LuminTaskIdleCache::Return",
    }
    require(set(metadata["idleReturnCallers"]) == expected, "Recheck charges after a LuminTask idle-return change")
    types = metadata["types"]
    nodes = {name for name, item in types.items() if not item["abstract"] and derives_idle_node(types, item)}
    require(nodes == {f"{BOX}`1", FORGET, STATE_TUPLE, TUPLE_JOIN},
            f"Recheck charges for changed LuminTask idle node families: {sorted(nodes)}")
    require(native["ForgetBlock"] <= 64 and native["CombinerNode"] <= 96 - 21,
            "Recheck native layout for ForgetBlock and TupleJoin charges")
    require(native["StateMachineBox"] % 8 == 0 and native["Action"] == 128,
            "Recheck native layout for runner charges")


def lumin_bounds(rows, native):
    charged = accounted = idle_high = dynamic_high = 0
    for row in rows:
        objects = int(row["lumin_idle_object_bytes"])
        index = int(row["lumin_idle_index_bytes"])
        slots = int(row["lumin_slot_array_bytes"])
        directory = int(row["lumin_directory_bytes"])
        scheduler = int(row["lumin_scheduler_bytes"])
        require(int(row["lumin_active_slots"]) == 0 and slots % native["Slot"] == 0,
                "Idle bounds require an empty active-slot checkpoint and whole slot elements")
        page_count = (slots // native["Slot"] + SLOTS_PER_PAGE - 1) // SLOTS_PER_PAGE
        # Only a runner can exceed its charge. Its private Action uses the 128 B allowance;
        # add the native runner base once for every charge that could have been a runner.
        idle = objects + objects // 128 * native["StateMachineBox"]
        dynamic = idle + index + slots + page_count * (native["Page"] + ARRAY_HEADER) + directory + scheduler
        if directory:
            dynamic += ARRAY_HEADER
        if scheduler:
            dynamic += LOOP_TIMINGS * ARRAYS_PER_LOOP * ARRAY_HEADER
        charged = max(charged, objects)
        accounted = max(accounted, objects + index + slots + directory + scheduler)
        idle_high = max(idle_high, idle)
        dynamic_high = max(dynamic_high, dynamic)
    return charged, accounted, idle_high, dynamic_high


def verify_unitask_layout(layout, native):
    for stem, name in (("Action", "System.Action"),
                       ("DelayFramePromise", "Cysharp.Threading.Tasks.UniTask/DelayFramePromise"),
                       ("DelayRealtimePromise", "Cysharp.Threading.Tasks.UniTask/DelayRealtimePromise")):
        require(layout.instance((name, ()))[0] == native[stem], f"Native {name} size disagrees with field layout")


def unitask_pool_counts(path, lines, layout, delegate_bytes):
    pools = set()
    nodes = shallow = 0
    for line in lines:
        match = POOL_REPORT.fullmatch(line)
        if not match:
            continue
        count = int(match[1])
        runtime_name = match[2]
        require(count > 0 and runtime_name not in pools, f"Unexpected UniTask pool row in {path.name}: {line}")
        pools.add(runtime_name)
        concrete = runtime_type(runtime_name)
        name, _ = concrete
        delegates = 0
        if name.startswith("Cysharp.Threading.Tasks.CompilerServices.AsyncUniTask"):
            fields = {entry["name"] for entry in layout.definitions[name]["fields"]}
            callbacks = {"<MoveNext>k__BackingField", "returnDelegate"}
            require("<MoveNext>k__BackingField" in fields, f"Recheck runner delegate fields in {name}")
            delegates = len(fields & callbacks)
        nodes += count
        shallow += count * (layout.instance(concrete)[0] + delegates * delegate_bytes)
    require(pools and nodes, f"Missing nonempty UniTask pool rows in {path.name}")
    return len(pools), nodes, shallow


def rows_for_width(width, reports, layout, uni_native, lumin_native):
    lumin_runs, uni_runs = (reports[library] for library in LIBRARIES)
    measures = [unitask_pool_counts(path, lines, layout, uni_native["Action"]) for path, lines in uni_runs]
    pools, nodes, objects = zip(*measures)
    online_rows = [row for path, lines in lumin_runs for row in read_steady_rows(path, lines, width)]
    charged, accounted, idle, dynamic = lumin_bounds(online_rows, lumin_native)
    return (
        {"width": width, "lumin_idle_objects_upper_bytes": idle, "lumin_idle_budget_charge_bytes": charged,
         "unitask_idle_objects_run_a_bytes": min(objects), "unitask_idle_objects_run_b_bytes": max(objects)},
        {"width": width, "lumin_player_runs": len(lumin_runs), "unitask_player_runs": len(uni_runs),
         "lumin_accounted_bytes_max": accounted, "lumin_dynamic_upper_bytes": dynamic, "unitask_nonempty_pools_min": min(pools),
         "unitask_nonempty_pools_max": max(pools), "unitask_idle_nodes_min": min(nodes),
         "unitask_idle_nodes_max": max(nodes)},
    )


def write_rows(path, rows):
    with path.open("w", encoding="utf-8", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=tuple(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-root", type=Path, required=True, help="Parent of Game-Win64-LuminTask and Game-Win64-UniTask")
    parser.add_argument("--residency", type=Path, required=True, help="Game-Win64-residency output containing per-Player reports")
    toolchain = parser.add_mutually_exclusive_group()
    toolchain.add_argument("--unity-editor", type=Path, help="Unity.exe or its Editor directory. Defaults to the receipt's Unity Hub version")
    toolchain.add_argument("--cecil", type=Path, help="Mono.Cecil.dll from the Unity IL2CPP toolchain")
    parser.add_argument("--details", action="store_true", help="Also write cached-object-details.csv")
    args = parser.parse_args()

    try:
        players = {library: args.build_root.resolve() / f"Game-Win64-{library}" for library in LIBRARIES}
        unity = read_receipts(players)
        cecil = find_cecil(args, unity)
        reports = read_reports(args.residency, unity)
        with tempfile.TemporaryDirectory(prefix="lumintask-cache-layout-") as temp:
            metadata = {library: read_metadata(player, cecil, Path(temp) / f"{library}.json")
                        for library, player in players.items()}
        layout = Win64FieldLayout(metadata["UniTask"]["types"])
        uni_native = read_native_sizes(players["UniTask"], {"Action", "DelayFramePromise", "DelayRealtimePromise"})
        lumin_native = read_native_sizes(players["LuminTask"],
                                         {"Action", "Slot", "Page", "ForgetBlock", "CombinerNode", "StateMachineBox"})
        verify_unitask_layout(layout, uni_native)
        verify_lumin_layout(metadata["LuminTask"], lumin_native)
        rows, detail_rows = zip(*(rows_for_width(width, group, layout, uni_native, lumin_native)
                                  for width, group in sorted(reports.items())))
        output = args.residency / "cached-object-bounds.csv"
        write_rows(output, rows)
        if args.details:
            write_rows(args.residency / "cached-object-details.csv", detail_rows)
        print(output.resolve())
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"{parser.prog}: {error}\n")


if __name__ == "__main__":
    main()
