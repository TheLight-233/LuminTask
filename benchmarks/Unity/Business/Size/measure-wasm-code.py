"""Measure final WebGL function bodies for the Size fixture's async methods.

Count locals and instructions, excluding each body's length prefix. Shared
direct bodies, generic implementations and adjustor thunks are deduplicated
by function index. The library column uses only its own IL2CPP method module.
The runtime and combined columns include the separately compiled Unity adapter.
Library definition counts come from the shipped metadata (including <Module>).
Generic registration rows can share a single linked function. Definition bytes
cover six fixed-width tables, excluding strings, generics and shared indices.
"""

import argparse
from collections import Counter
import csv
import gzip
import json
from pathlib import Path
import re
import struct
import sys


CAMPAIGN = "LuminBenchmark.Campaign.dll"
LIBRARY_MODULES = {"Task": None, "LuminTask": "LuminTask.dll", "UniTask": "UniTask.dll"}
ADAPTER_MODULE = "Assembly-CSharp.dll"
ADAPTER_NAMESPACE = "LuminThread.Unity"
STATE_MACHINE = re.compile(r"<(.+)>d__\d+(?:`\d+)?")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def words(data, offset, count):
    return struct.unpack_from(f"<{count}I", data, offset)


def leb(data, start, signed=False):
    value = shift = 0
    while True:
        byte = data[start]
        start += 1
        value |= (byte & 127) << shift
        shift += 7
        if byte < 128:
            if signed and byte & 64:
                value -= 1 << shift
            return value, start


def constant(data, start):
    require(data[start] == 0x41, "Expected an i32 constant offset")
    value, end = leb(data, start + 1, signed=True)
    require(value >= 0 and data[end] == 0x0B, "Unsupported Wasm offset expression")
    return value, end + 1


def skip_string(data, start):
    size, start = leb(data, start)
    return start + size


def active_segment(data, cursor):
    flags, cursor = leb(data, cursor)
    require(flags == 0, "Expected an active segment with the default memory or table")
    offset, cursor = constant(data, cursor)
    length, cursor = leb(data, cursor)
    return offset, length, cursor


def read_wasm(path):
    data = gzip.decompress(path.read_bytes())
    require(data[:8] == b"\0asm\x01\0\0\0", "Expected a version 1 Wasm module")
    sections = {}
    cursor = 8
    while cursor < len(data):
        tag = data[cursor]
        size, start = leb(data, cursor + 1)
        cursor = start + size
        require(cursor <= len(data), "Wasm section extends past the file")
        if tag:
            require(tag not in sections, f"Duplicate Wasm section {tag}")
            sections[tag] = data[start:cursor]

    imports = sections[2]
    imported, cursor = leb(imports, 0)
    for _ in range(imported):
        cursor = skip_string(imports, skip_string(imports, cursor))
        require(imports[cursor] == 0, "Expected only function imports from the Size fixture")
        _, cursor = leb(imports, cursor + 1)
    require(cursor == len(imports), "Trailing bytes in the Wasm imports")

    code = sections[10]
    count, cursor = leb(code, 0)
    sizes = {}
    for index in range(imported, imported + count):
        size, cursor = leb(code, cursor)
        sizes[index] = size
        cursor += size
    require(cursor == len(code), "Invalid Wasm function body lengths")

    elements = sections[9]
    table = {}
    count, cursor = leb(elements, 0)
    for _ in range(count):
        offset, length, cursor = active_segment(elements, cursor)
        for slot in range(offset, offset + length):
            require(slot not in table, f"Duplicate Wasm table slot {slot}")
            table[slot], cursor = leb(elements, cursor)
    require(cursor == len(elements), "Trailing bytes in the Wasm element section")

    data_section = sections[11]
    memory = bytearray()
    count, cursor = leb(data_section, 0)
    for _ in range(count):
        offset, length, cursor = active_segment(data_section, cursor)
        end = offset + length
        if len(memory) < end:
            memory.extend(bytes(end - len(memory)))
        memory[offset:end] = data_section[cursor:cursor + length]
        cursor += length
    require(cursor == len(data_section), "Trailing bytes in the Wasm data section")
    return table, sizes, memory


def web_metadata(path):
    data = gzip.decompress(path.read_bytes())
    require(data[:16] == b"UnityWebData1.0\0", "Unsupported Unity WebGL data container")
    end, = words(data, 16, 1)
    cursor = 20
    while cursor < end:
        offset, length, name_length = words(data, cursor, 3)
        cursor += 12
        name = data[cursor:cursor + name_length]
        cursor += name_length
        if name.endswith(b"/global-metadata.dat"):
            return data[offset:offset + length]
    raise ValueError("Missing global-metadata.dat in the shipped WebGL data")


class Metadata:
    def __init__(self, data):
        self.data = data
        header = words(data, 0, 64)
        require(header[:3] == (0xFAB11BAF, 31, 256), "Expected Unity IL2CPP v31 metadata")
        self.strings, self.string_bytes = header[6:8]
        self.methods = self.read_rows(header, 6, "<7i4H")
        self.types = self.read_rows(header, 20, "<16i8H2I")
        images = self.read_rows(header, 21, "<10i")
        self.images = {self.string(row[0]): row for row in images}
        require(len(self.images) == len(images), "Duplicate IL2CPP image name")

    def read_rows(self, header, section, shape):
        offset, size = header[2 * section:2 * section + 2]
        return list(struct.Struct(shape).iter_unpack(self.data[offset:offset + size]))

    def string(self, index):
        require(0 <= index < self.string_bytes, "Invalid IL2CPP string offset")
        start = self.strings + index
        return self.data[start:self.data.index(0, start)].decode("utf-8")

    def image_types(self, name):
        start, count = self.images[name][2:4]
        return range(start, start + count)

    def type_methods(self, index):
        row = self.types[index]
        # methodStart and method_count in Il2CppTypeDefinition.
        return range(row[9], row[9] + row[16])

    def image_methods(self, name):
        return {method: self.methods[method] for index in self.image_types(name)
                for method in self.type_methods(index)}

    @staticmethod
    def definition_counts(types, methods):
        # Il2CppTypeDefinition v31 stores counts directly after interfaceOffsetsStart.
        # The final uint16 of Il2CppMethodDefinition is the parameter count.
        return (len(types), len(methods), sum(t[18] for t in types),
                sum(m[-1] for m in methods), sum(t[17] for t in types), sum(t[19] for t in types))

    def definition_widths(self):
        # Validate the row sizes against the complete shipped tables, not only
        # against the selected library. Empty tables are permitted.
        header = words(self.data, 0, 64)
        widths = (88, 36, 12, 12, 20, 24)
        counts = self.definition_counts(self.types, self.methods)
        for index, count, width in zip((20, 6, 12, 11, 5, 4), counts, widths):
            require(header[2 * index + 1] == count * width, f"Unexpected size for metadata section {index}")
        return widths

    def namespace_methods(self, image, namespace):
        types = self.image_types(image)
        by_runtime_index = {self.types[index][2]: index for index in types}
        selected = set()
        for index in types:
            owner = self.types[index]
            while owner[3] >= 0:
                owner = self.types[by_runtime_index[owner[3]]]
            if self.string(owner[1]) == namespace:
                selected.update(self.type_methods(index))
        return selected

    def campaign_async(self):
        types = self.image_types(CAMPAIGN)
        by_runtime_index = {self.types[index][2]: index for index in types}
        machine_count = 0
        selected = set()
        kickoff_counts = Counter()
        for index in types:
            row = self.types[index]
            machine = STATE_MACHINE.fullmatch(self.string(row[0]))
            if not machine:
                continue
            machine_count += 1
            methods = set(self.type_methods(index))
            names = {self.string(self.methods[m][0]) for m in methods}
            require(names == {"MoveNext", "SetStateMachine"}, "Unexpected async state machine methods")
            selected.update(methods)
            kickoff_counts[by_runtime_index[row[3]], machine[1]] += 1

        for (owner, name), expected in kickoff_counts.items():
            kickoff = {m for m in self.type_methods(owner) if self.string(self.methods[m][0]) == name}
            require(len(kickoff) == expected, f"Ambiguous async kickoff overload for {name}")
            selected.update(kickoff)
        require(machine_count and len(selected) == 3 * machine_count, "Incomplete campaign async MethodDefs")
        return machine_count, selected


def generated_array(source, name):
    match = re.search(rf"\b{re.escape(name)}\[(\d+)\]\s*=\s*\{{(.*?)\}};", source, re.S)
    require(match is not None, f"Missing generated array {name}")
    return int(match[1]), match[2]


def numeric_rows(source, name, width):
    count, entries = generated_array(source.read_text(encoding="utf-8-sig"), name)
    rows = [tuple(map(int, re.findall(r"-?\d+", row))) for row in re.findall(r"\{([^}]+)\}", entries)]
    require(len(rows) == count and all(len(row) == width for row in rows), f"Invalid generated array {name}")
    return rows


def module_address(memory, name, count):
    address = memory.find(name.encode("utf-8") + b"\0")
    matches = []
    while address != -1:
        prefix = struct.pack("<II", address, count)
        matches.extend(match.start() for match in re.finditer(re.escape(prefix), memory) if match.start() % 4 == 0)
        address = memory.find(name.encode("utf-8") + b"\0", address + 1)
    require(len(matches) == 1, f"Cannot resolve the linked code generation module for {name}")
    return matches[0]


def code_registration(cpp, memory, campaign):
    source = (cpp / "Il2CppCodeRegistration.cpp").read_text(encoding="utf-8-sig")
    module_count, modules = generated_array(source, "g_CodeGenModules")
    names = re.findall(r"&g_(\w+)_CodeGenModule", modules)
    require(len(names) == module_count, "Invalid generated module registration table")
    campaign_index = names.index("LuminBenchmark_Campaign")
    match = re.search(r"\bg_CodeRegistration\s*=\s*\{(.*?)\};", source, re.S)
    require(match is not None, "Missing generated code registration")
    initializers = [value.strip() for value in match[1].split(",") if value.strip()]
    pattern = b"".join(re.escape(struct.pack("<I", int(v))) if v.isdigit() else b".{4}" for v in initializers)
    matches = []
    for match in re.finditer(pattern, memory, re.S):
        if match.start() % 4:
            continue
        values = words(memory, match.start(), len(initializers))
        count, pointer = values[-2:]
        if count != module_count or pointer + count * 4 > len(memory):
            continue
        if words(memory, pointer + campaign_index * 4, 1)[0] == campaign:
            matches.append(values)
    require(len(matches) == 1, "Cannot resolve the linked code registration")
    return dict(zip(initializers, matches[0]))


def generic_slots(cpp, memory, registration):
    specs = numeric_rows(cpp / "Il2CppGenericMethodDefinitions.c", "g_Il2CppMethodSpecTable", 3)
    rows = numeric_rows(cpp / "Il2CppGenericMethodTable.c", "g_Il2CppGenericMethodFunctions", 4)
    methods = "g_Il2CppGenericMethodPointers"
    thunks = "g_Il2CppGenericAdjustorThunks"
    method_count, _ = generated_array((cpp / "Il2CppGenericMethodPointerTable.c").read_text(encoding="utf-8-sig"), methods)
    thunk_count, _ = generated_array((cpp / "Il2CppGenericAdjustorThunkTable.c").read_text(encoding="utf-8-sig"), thunks)
    pointers = words(memory, registration[methods], method_count)
    adjustors = words(memory, registration[thunks], thunk_count)
    for spec, method, _, thunk in rows:
        require(spec >= 0 and method >= 0, "Invalid generic method registration")
        yield specs[spec][0], pointers[method], adjustors[thunk] if thunk >= 0 else 0


def module_functions(cpp, memory, table, name, address, methods, selected, generics):
    module_source = (cpp / f"{Path(name).stem}_CodeGen.c").read_text(encoding="utf-8-sig")
    count, entries = generated_array(module_source, "s_methodPointers")
    _, linked_count, method_pointer, thunk_count, thunk_pointer = words(memory, address, 5)
    symbols = [token.strip() for token in entries.split(",") if token.strip()]
    methods_by_token = {row[6]: index for index, row in methods.items()}
    require(count == len(symbols) == linked_count == len(methods), f"Mismatched MethodDefs for {name}")
    require({token & 0xFFFFFF for token in methods_by_token} == set(range(1, count + 1)), f"Invalid MethodDef tokens for {name}")
    slots = words(memory, method_pointer, count)
    require(all((symbol == "NULL") == (slot == 0) for symbol, slot in zip(symbols, slots)), f"Mismatched linked methods for {name}")

    # Il2CppCodeGenModule indexes direct pointers by the MethodDef RID minus one.
    # Shared generic bodies are registered against the global method definition.
    primary = {method: slots[(token & 0xFFFFFF) - 1] for token, method in methods_by_token.items() if method in selected}
    covered = {method for method, slot in primary.items() if slot}
    used_slots = set(primary.values())
    if thunk_count:
        declared_count, declared_thunks = generated_array(module_source, "s_adjustorThunks")
        thunks = words(memory, thunk_pointer, 2 * thunk_count)
        token_list = [int(token, 16) for token in re.findall(r"\{\s*(0x[\da-fA-F]+),", declared_thunks)]
        require(declared_count == thunk_count and token_list == list(thunks[::2]), f"Mismatched adjustor thunks for {name}")
        used_slots.update(slot for token, slot in zip(thunks[::2], thunks[1::2]) if methods_by_token[token] in selected)
    for method, pointer, thunk in generics:
        if method in selected:
            if pointer:
                covered.add(method)
            used_slots.update((pointer, thunk))
    return {table[slot] for slot in used_slots if slot}, covered


def read_arm(path, label):
    size = json.loads((path / "size.json").read_text(encoding="utf-8-sig"))
    receipt = json.loads((path / "build-inputs.json").read_text(encoding="utf-8-sig"))
    require(size["target"] == "WebGL" and receipt["fixture"] == "Size" and receipt["backend"] == "IL2CPP", f"Not a WebGL IL2CPP Size build: {path}")
    config = tuple(receipt[k] for k in ("unity", "unity_revision", "backend", "compiler_configuration", "code_generation", "stripping", "campaign_template_sha256"))
    common_sources = tuple(receipt["source_sha256"][k] for k in ("Gameplay.cs", "CampaignTypes.cs", "BenchBuild.cs", "BenchEntry.cs"))
    return label or size["library"], LIBRARY_MODULES[size["library"]], config + common_sources


def measure(path, label, library):
    project = path / "project/Library/Bee/artifacts/WebGL/il2cppOutput"
    cpp = project / "cpp"
    player = path / "output/Benchmark/Build"
    data = (project / "data/Metadata/global-metadata.dat").read_bytes()
    require(data == web_metadata(player / "Benchmark.data.gz"), "Generated and shipped IL2CPP metadata differ")
    metadata = Metadata(data)
    table, sizes, memory = read_wasm(player / "Benchmark.wasm.gz")
    campaign = metadata.image_methods(CAMPAIGN)
    address = module_address(memory, CAMPAIGN, len(campaign))
    registration = code_registration(cpp, memory, address)
    generics = list(generic_slots(cpp, memory, registration))
    machine_count, selected = metadata.campaign_async()
    campaign_functions, covered = module_functions(cpp, memory, table, CAMPAIGN, address, campaign, selected, generics)
    require(covered == selected, f"Only {len(covered)} of {len(selected)} campaign async MethodDefs have final Wasm bodies")

    row = dict(library=label, target="WebGL", async_state_machine_definitions=machine_count,
               async_method_definitions=len(selected), async_methods_with_wasm=len(covered),
               campaign_generated_wasm_functions=len(campaign_functions),
               campaign_generated_wasm_bytes=sum(sizes[f] for f in campaign_functions),
               library_registered_wasm_functions=None, library_registered_wasm_bytes=None,
               unity_adapter_registered_wasm_functions=None, unity_adapter_registered_wasm_bytes=None,
               runtime_registered_wasm_functions=None, runtime_registered_wasm_bytes=None,
               async_wasm_union_functions=None, async_wasm_union_bytes=None,
               metadata_type_definitions=len(metadata.types), metadata_method_definitions=len(metadata.methods),
               library_type_definitions=None, library_method_definitions=None, library_generic_method_slots=None,
               library_field_definitions=None, library_parameter_definitions=None,
               library_property_definitions=None, library_event_definitions=None, library_definition_table_bytes=None)
    if library is not None:
        methods = metadata.image_methods(library)
        address = module_address(memory, library, len(methods))
        functions, _ = module_functions(cpp, memory, table, library, address, methods, methods, generics)
        types = [metadata.types[i] for i in metadata.image_types(library)]
        counts = metadata.definition_counts(types, methods.values())
        widths = metadata.definition_widths()
        row.update(library_registered_wasm_functions=len(functions),
                   library_registered_wasm_bytes=sum(sizes[f] for f in functions),
                   library_type_definitions=counts[0], library_method_definitions=counts[1],
                   library_field_definitions=counts[2], library_parameter_definitions=counts[3],
                   library_property_definitions=counts[4], library_event_definitions=counts[5],
                   library_definition_table_bytes=sum(n * w for n, w in zip(counts, widths)),
                   library_generic_method_slots=sum(method in methods for method, _, _ in generics))
        runtime = functions
        if library == LIBRARY_MODULES["LuminTask"]:
            # The LuminTask fixture compiles its Unity adapter as project source.
            # Include nested owners, but leave unrelated Assembly-CSharp methods out.
            methods = metadata.image_methods(ADAPTER_MODULE)
            selected = metadata.namespace_methods(ADAPTER_MODULE, ADAPTER_NAMESPACE)
            require(selected, f"Missing LuminTask Unity adapter methods in {ADAPTER_MODULE}")
            address = module_address(memory, ADAPTER_MODULE, len(methods))
            adapter, _ = module_functions(cpp, memory, table, ADAPTER_MODULE, address, methods, selected, generics)
            require(adapter, "Missing linked Wasm bodies for the LuminTask Unity adapter")
            row.update(unity_adapter_registered_wasm_functions=len(adapter), unity_adapter_registered_wasm_bytes=sum(sizes[f] for f in adapter))
            runtime = functions | adapter
        union = campaign_functions | runtime
        row.update(runtime_registered_wasm_functions=len(runtime), runtime_registered_wasm_bytes=sum(sizes[f] for f in runtime),
                   async_wasm_union_functions=len(union), async_wasm_union_bytes=sum(sizes[f] for f in union))
    return row


def write_csv(stream, results):
    writer = csv.DictWriter(stream, results[0].keys())
    writer.writeheader()
    writer.writerows(results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("build", nargs="*", type=Path, help="Size output root or individual Size-WebGL arm directory")
    parser.add_argument("--arm", nargs=2, action="append", default=[], metavar=("LABEL", "DIRECTORY"),
                        help="Include an individual build under a custom label, such as a legacy version")
    parser.add_argument("--output", type=Path, help="Write CSV to this file instead of stdout")
    args = parser.parse_args()
    arms = []
    for path in args.build:
        if (path / "size.json").is_file():
            arms.append((path, None))
        else:
            arms.extend((part, None) for part in sorted(path.glob("Size-WebGL-*")) if (part / "size.json").is_file())
    arms.extend((Path(path), label) for label, path in args.arm)
    if not arms:
        parser.error("No Size-WebGL build receipts found")

    results = []
    labels = set()
    comparable = None
    for path, label in arms:
        try:
            label, library, config = read_arm(path, label)
            require(label not in labels, f"Duplicate arm label {label}; name one with --arm")
            require(comparable is None or config == comparable, "Build settings or campaign input receipts differ")
            comparable = config
            row = measure(path, label, library)
            if results:
                require(row["async_method_definitions"] == results[0]["async_method_definitions"], "Campaign async coverage differs")
            results.append(row)
            labels.add(label)
        except (OSError, ValueError, IndexError, KeyError, struct.error) as error:
            parser.exit(1, f"{path}: {error}\n")
    if args.output:
        with args.output.open("w", newline="", encoding="utf-8") as stream:
            write_csv(stream, results)
    else:
        write_csv(sys.stdout, results)


if __name__ == "__main__":
    main()
