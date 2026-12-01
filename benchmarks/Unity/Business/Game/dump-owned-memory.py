"""Capture and read library-owned objects from a Win64 IL2CPP GameBusiness player."""

import argparse
from bisect import bisect_right
from collections import defaultdict
import csv
import mmap
from pathlib import Path
import re
import struct
import subprocess


CATEGORIES = {1: "idle pools and delegates", 2: "pool index", 3: "slot store", 4: "scheduler"}
LAYOUT_COMMAND = (
    ".reload /f GameAssembly.dll; "
    "dt GameAssembly!Il2CppClass name namespaze instance_size element_size rank; "
    "dt GameAssembly!Il2CppArray; dt GameAssembly!Il2CppArraySize vector; q"
)


class DumpMemory:
    def __init__(self, data):
        self.data = data
        signature, _, count, directory = struct.unpack_from("<4sIII", data)
        if signature != b"MDMP":
            raise ValueError("Expected a Windows minidump")
        for index in range(count):
            kind, _, start = struct.unpack_from("<III", data, directory + 12 * index)
            if kind == 9:  # Memory64ListStream from .dump /ma
                break
        else:
            raise ValueError("The dump has no full memory stream")
        ranges, file_offset = struct.unpack_from("<QQ", data, start)
        segments = []
        for index in range(ranges):
            address, length = struct.unpack_from("<QQ", data, start + 16 * (index + 1))
            if file_offset + length > len(data):
                raise ValueError("The dump is truncated")
            segments.append((address, address + length, file_offset))
            file_offset += length
        self.segments = sorted(segments)
        self.bases = [segment[0] for segment in self.segments]

    def segment(self, address, length):
        index = bisect_right(self.bases, address) - 1
        if index >= 0:
            start, end, offset = self.segments[index]
            if address + length <= end:
                return offset + address - start, offset + end - start
        raise ValueError(f"Address range missing from dump: {address:#x} + {length}")

    def read(self, address, fmt):
        fmt = "<" + fmt
        offset, _ = self.segment(address, struct.calcsize(fmt))
        return struct.unpack_from(fmt, self.data, offset)[0]

    def string(self, address):
        offset, limit = self.segment(address, 1)
        end = self.data.find(b"\0", offset, limit)
        if end < 0:
            raise ValueError(f"Unterminated type name at {address:#x}")
        return self.data[offset:end].decode("utf-8")


def layout(log):
    offsets = {
        name: int(offset, 16)
        for offset, name in re.findall(r"^\s*\+0x([0-9a-f]+) (\w+)\s+:", log, re.M)
    }
    fields = ("name", "namespaze", "instance_size", "element_size", "rank",
              "klass", "bounds", "max_length", "vector")
    if any(field not in offsets for field in fields):
        raise ValueError("CDB did not load the required IL2CPP type layouts")
    return offsets


def objects(memory, offsets, markers):
    for category, address in sorted(markers):
        klass = memory.read(address + offsets["klass"], "Q")
        name = memory.string(memory.read(klass + offsets["name"], "Q"))
        namespace = memory.string(memory.read(klass + offsets["namespaze"], "Q"))
        rank = memory.read(klass + offsets["rank"], "B")
        length, stride = None, None
        if rank:
            if rank != 1 or memory.read(address + offsets["bounds"], "Q") != 0:
                raise ValueError(f"Unexpected multidimensional array at {address:#x}")
            length = memory.read(address + offsets["max_length"], "Q")
            stride = memory.read(klass + offsets["element_size"], "I")
            if stride == 0:
                raise ValueError(f"Invalid array element size at {address:#x}")
            size = offsets["vector"] + length * stride
        else:
            size = memory.read(klass + offsets["instance_size"], "I")
            if size < 16:
                raise ValueError(f"Invalid object size at {address:#x}")
        memory.segment(address, size)
        yield CATEGORIES[category], f"{address:#x}", f"{klass:#x}", f"{namespace}.{name}".lstrip("."), size, length, stride


def read_capture(out):
    capture_log = (out / "capture.log").read_text(encoding="utf-8", errors="replace")
    report = (out / "report.txt").read_text(encoding="utf-8-sig")
    count = re.search(r"^dump_owned_objects=(\d+)$", report, re.M)
    if count is None or "status=passed" not in report:
        raise ValueError(f"GameBusiness did not complete its ownership census. See {out}")
    markers = [
        (int(category, 16), int(address.replace("`", ""), 16))
        for category, address in re.findall(r"\bedx=([0-9a-f]+)\s+rcx=([0-9a-f`]+)", capture_log)
    ]
    if len(markers) != int(count[1]) or len({address for _, address in markers}) != len(markers):
        raise ValueError(f"CDB recorded {len(markers)} addresses for {count[1]} objects")
    offsets = layout((out / "layout.log").read_text(encoding="utf-8", errors="replace"))
    with (out / "owned.dmp").open("rb") as file, mmap.mmap(file.fileno(), 0, access=mmap.ACCESS_READ) as data:
        rows = list(objects(DumpMemory(data), offsets, markers))
    totals = defaultdict(lambda: [0, 0])
    for category, _, _, _, size, _, _ in rows:
        totals[category][0] += 1
        totals[category][1] += size
    with (out / "objects.csv").open("w", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        writer.writerow(("category", "address", "class_address", "native_type",
                         "instance_bytes", "array_length", "array_element_bytes"))
        writer.writerows(rows)
    with (out / "summary.csv").open("w", newline="", encoding="utf-8") as file:
        writer = csv.writer(file)
        writer.writerow(("category", "objects", "instance_bytes"))
        for category in CATEGORIES.values():
            writer.writerow((category, *totals[category]))
        writer.writerow(("total", len(rows), sum(row[4] for row in rows)))


def marker_symbols(arm):
    patterns = {name: re.compile(r"\b(LibraryMemoryDump_" + name + r"_m[0-9A-F]+)\(")
                for name in ("BeforeMark", "Mark")}
    symbols = defaultdict(set)
    for source in (arm / "project" / "Library" / "Bee" / "artifacts").rglob("Assembly-CSharp*.cpp"):
        text = source.read_text(encoding="utf-8")
        for name, pattern in patterns.items():
            symbols[name].update(pattern.findall(text))
    if any(len(symbols[name]) != 1 for name in patterns):
        raise ValueError("Expected one copy of each IL2CPP marker. Build with -DumpOwnedMemory.")
    return {name: next(iter(symbols[name])) for name in patterns}


def capture(cdb, arm, out, width, waves, windows):
    player = arm / "output" / "Benchmark.exe"
    pdb, = player.parent.glob("*DontShip*/GameAssembly.pdb")
    symbols = marker_symbols(arm)
    out.mkdir(parents=True)
    script = out / "capture.cdb"
    script.write_text(
        f'bu GameAssembly!{symbols["BeforeMark"]} ".dump /ma owned.dmp; gc"\n'
        f'bu GameAssembly!{symbols["Mark"]} "r edx; r rcx; gc"\ng\n', encoding="ascii"
    )
    with (out / "capture.log").open("wb") as file:
        subprocess.run(
            [cdb, "-G", "-y", str(pdb.parent), "-cf", script.name, str(player),
             "-batchmode", "-nographics", "-logFile", str(out / "player.log"),
             "-benchOut", str(out / "report.txt"), "-benchResidencyScenario", "GameBusiness",
             "-benchResidencyWidth", str(width), "-benchFrameBatches", str(waves),
             "-benchWindows", str(windows)],
            cwd=out, stdout=file, stderr=subprocess.STDOUT, timeout=300, check=True
        )
    with (out / "layout.log").open("wb") as file:
        subprocess.run(
            [cdb, "-z", "owned.dmp", "-y", str(pdb.parent), "-c", LAYOUT_COMMAND],
            cwd=out, stdout=file, stderr=subprocess.STDOUT, timeout=60, check=True
        )
    read_capture(out)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--arm", type=Path)
    parser.add_argument("--cdb", type=Path)
    parser.add_argument("--width", type=int, choices=(1, 32), default=32)
    parser.add_argument("--waves", type=int, default=137)
    parser.add_argument("--windows", type=int, default=5)
    args = parser.parse_args()
    out = args.output.resolve()
    if args.arm is None and args.cdb is None:
        read_capture(out)
    elif args.arm is not None and args.cdb is not None:
        capture(str(args.cdb.resolve()), args.arm.resolve(), out, args.width, args.waves, args.windows)
    else:
        parser.error("--arm and --cdb are both required to capture a new dump")


if __name__ == "__main__":
    main()
