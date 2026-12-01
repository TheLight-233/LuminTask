"""Read Win64 IL2CPP instance and array-element sizes from a Game Player."""

import ctypes
from ctypes import wintypes
from collections.abc import Collection
from pathlib import Path
import re
import struct
import sys
from threading import Lock


_TYPE_SIZE = re.compile(
    r"^const Il2CppTypeDefinitionSizes (g_typeDefinitionSize\d+)\s*=\s*\{\s*"
    r"sizeof\(([\w]+)_t[0-9A-Fa-f]{40}\)\s*(\+\s*sizeof\(RuntimeObject\))?\s*,",
    re.MULTILINE,
)
_DBGHELP_LOCK = Lock()
_UINT64 = ctypes.c_uint64
_RECORD_SIZE = struct.calcsize("<Iiii")
_OBJECT_HEADER_BYTES = 16  # Win64 Il2CppObject holds two pointers.
_SYMOPT_LOAD_ANYTHING = 0x00000040
_SYMOPT_FAIL_CRITICAL_ERRORS = 0x00000200
_SYMOPT_EXACT_SYMBOLS = 0x00000400


class _Symbol(ctypes.Structure):
    _fields_ = [
        ("SizeOfStruct", wintypes.ULONG), ("TypeIndex", wintypes.ULONG), ("Reserved", _UINT64 * 2),
        ("Index", wintypes.ULONG), ("Size", wintypes.ULONG), ("ModBase", _UINT64), ("Flags", wintypes.ULONG),
        ("Value", _UINT64), ("Address", _UINT64), ("Register", wintypes.ULONG), ("Scope", wintypes.ULONG),
        ("Tag", wintypes.ULONG), ("NameLen", wintypes.ULONG), ("MaxNameLen", wintypes.ULONG), ("Name", ctypes.c_wchar),
    ]


def _one_file(paths, description):
    files = [path for path in paths if path.is_file()]
    if len(files) != 1:
        raise ValueError(f"Expected one {description}, found {len(files)}")
    return files[0]


def _read_type_symbols(source, type_names):
    symbols = {}
    for symbol, name, box in _TYPE_SIZE.findall(source.read_text(encoding="utf-8-sig")):
        if name not in type_names:
            continue
        if name in symbols:
            raise ValueError(f"Generated IL2CPP stem {name!r} has more than one native layout in {source}")
        symbols[name] = (symbol, _OBJECT_HEADER_BYTES if box else 0)
    missing = type_names.difference(symbols)
    if missing:
        raise ValueError(f"Missing IL2CPP type size records in {source}: {', '.join(sorted(missing))}")
    return symbols


def _image_sections(image, path):
    if len(image) < 64 or image[:2] != b"MZ":
        raise ValueError(f"Not a PE image: {path}")
    pe = struct.unpack_from("<I", image, 0x3C)[0]
    if pe + 26 > len(image) or image[pe:pe + 4] != b"PE\0\0":
        raise ValueError(f"Invalid PE header: {path}")
    machine, count = struct.unpack_from("<HH", image, pe + 4)
    optional_size = struct.unpack_from("<H", image, pe + 20)[0]
    magic = struct.unpack_from("<H", image, pe + 24)[0]
    if machine != 0x8664 or magic != 0x20B:
        raise ValueError(f"Expected a Win64 x64 PE32+ DLL: {path}")
    first = pe + 24 + optional_size
    if first + count * 40 > len(image):
        raise ValueError(f"Invalid PE section table: {path}")
    return [struct.unpack_from("<IIII", image, first + index * 40 + 8) for index in range(count)]


def _read_instance_size(image, sections, rva):
    for virtual_size, start, file_size, offset in sections:
        displacement = rva - start
        if 0 <= displacement and displacement + _RECORD_SIZE <= min(virtual_size, file_size):
            address = offset + displacement
            if address + _RECORD_SIZE <= len(image):
                return struct.unpack_from("<I", image, address)[0]
    raise ValueError(f"IL2CPP type size record at RVA {rva:x} is outside the image sections")


def _check(result):
    if not result:
        raise ctypes.WinError(ctypes.get_last_error())


def read_native_sizes(player_root: Path, type_names: Collection[str]) -> dict[str, int]:
    """Return class sizes including object headers, and value-type sizes without boxing."""
    if sys.platform != "win32" or ctypes.sizeof(ctypes.c_void_p) != 8:
        raise OSError("Win64 cache layout measurement requires 64-bit Python on Windows")
    names = set(type_names)
    if not names:
        return {}
    root = player_root.resolve()
    source = _one_file(root.glob("project/Library/Bee/artifacts/*/il2cppOutput/cpp/Il2CppCCalculateTypeValues.cpp"),
                       "IL2CPP type layout source")
    image_path = root / "output/GameAssembly.dll"
    pdb = _one_file((root / "output").glob("*DontShip*/GameAssembly.pdb"), "GameAssembly PDB")
    image = image_path.read_bytes()
    sections = _image_sections(image, image_path)
    symbols = _read_type_symbols(source, names)

    debug = ctypes.WinDLL("dbghelp", use_last_error=True)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    process = kernel.GetCurrentProcess()
    debug.SymGetOptions.restype = wintypes.DWORD
    debug.SymSetOptions.argtypes = (wintypes.DWORD,)
    debug.SymSetOptions.restype = wintypes.DWORD
    debug.SymInitializeW.argtypes = (wintypes.HANDLE, wintypes.LPCWSTR, wintypes.BOOL)
    debug.SymInitializeW.restype = wintypes.BOOL
    debug.SymLoadModuleExW.argtypes = (wintypes.HANDLE, wintypes.HANDLE, wintypes.LPCWSTR, wintypes.LPCWSTR,
                                      _UINT64, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD)
    debug.SymLoadModuleExW.restype = _UINT64
    debug.SymFromNameW.argtypes = (wintypes.HANDLE, wintypes.LPCWSTR, ctypes.POINTER(_Symbol))
    debug.SymFromNameW.restype = wintypes.BOOL
    debug.SymCleanup.argtypes = (wintypes.HANDLE,)
    debug.SymCleanup.restype = wintypes.BOOL

    sizes = {}
    with _DBGHELP_LOCK:
        options = debug.SymGetOptions()
        debug.SymSetOptions((options & ~_SYMOPT_LOAD_ANYTHING) | _SYMOPT_EXACT_SYMBOLS | _SYMOPT_FAIL_CRITICAL_ERRORS)
        try:
            _check(debug.SymInitializeW(process, str(pdb.parent), False))
            try:
                base = debug.SymLoadModuleExW(process, None, str(image_path), "GameAssembly", 0x180000000, 0, None, 0)
                _check(base)
                buffer = ctypes.create_string_buffer(ctypes.sizeof(_Symbol) + 1024 * ctypes.sizeof(ctypes.c_wchar))
                info = ctypes.cast(buffer, ctypes.POINTER(_Symbol))
                info.contents.SizeOfStruct = ctypes.sizeof(_Symbol)
                info.contents.MaxNameLen = 1024
                for name, (symbol, boxed_header) in symbols.items():
                    _check(debug.SymFromNameW(process, f"GameAssembly!{symbol}", info))
                    if info.contents.ModBase != base:
                        raise ValueError(f"Symbol {symbol} belongs to a different GameAssembly module")
                    instance = _read_instance_size(image, sections, info.contents.Address - base)
                    if instance <= boxed_header:
                        raise ValueError(f"Invalid native size for {name}: {instance}")
                    sizes[name] = instance - boxed_header
            finally:
                debug.SymCleanup(process)
        finally:
            debug.SymSetOptions(options)
    return sizes
