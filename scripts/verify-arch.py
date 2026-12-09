#!/usr/bin/env python3
"""
Verifies PE binary architectures in an RDPDeck publish directory.

Distinguishes between:
  - Architecture-neutral managed assemblies (AnyCPU / COMIMAGE_FLAGS_ILONLY without 32BITREQUIRED)
  - Architecture-specific native executables and native/ReadyToRun DLLs

Fails with exit code 1 if RDPDeck.exe or any architecture-specific binary does not match
the expected target architecture (win-x64 => AMD64 0x8664, win-arm64 => ARM64 0xAA64).
"""

import argparse
import os
import struct
import sys

IMAGE_FILE_MACHINE_I386 = 0x014C
IMAGE_FILE_MACHINE_AMD64 = 0x8664
IMAGE_FILE_MACHINE_ARM64 = 0xAA64

COMIMAGE_FLAGS_ILONLY = 0x00000001
COMIMAGE_FLAGS_32BITREQUIRED = 0x00000002

MACHINE_NAMES = {
    IMAGE_FILE_MACHINE_I386: "x86/I386 (0x014C)",
    IMAGE_FILE_MACHINE_AMD64: "x64/AMD64 (0x8664)",
    IMAGE_FILE_MACHINE_ARM64: "ARM64 (0xAA64)",
}

SUBSYSTEM_NAMES = {
    2: "WINDOWS_GUI",
    3: "WINDOWS_CUI",
}


def rva_to_offset(rva, sections):
    for virt_addr, virt_size, raw_ptr, raw_size in sections:
        size = max(virt_size, raw_size)
        if virt_addr <= rva < virt_addr + size:
            return raw_ptr + (rva - virt_addr)
    return None


def inspect_pe(path):
    with open(path, "rb") as f:
        data = f.read()

    if len(data) < 0x40 or data[:2] != b"MZ":
        return None

    e_lfanew = struct.unpack_from("<I", data, 0x3C)[0]
    if e_lfanew + 24 > len(data) or data[e_lfanew : e_lfanew + 4] != b"PE\x00\x00":
        return None

    coff_offset = e_lfanew + 4
    machine, num_sections, _, _, _, opt_header_size, _ = struct.unpack_from("<HHIIIHH", data, coff_offset)

    opt_offset = coff_offset + 20
    if opt_offset + opt_header_size > len(data) or opt_header_size < 96:
        return {
            "machine": machine,
            "subsystem": 0,
            "is_managed_anycpu": False,
            "has_clr": False,
        }

    magic = struct.unpack_from("<H", data, opt_offset)[0]
    subsystem = struct.unpack_from("<H", data, opt_offset + 68)[0]

    # DataDirectory[14] = CLR Runtime Header
    if magic == 0x10B:  # PE32
        dd_offset = opt_offset + 96
        num_rva = struct.unpack_from("<I", data, opt_offset + 92)[0]
    elif magic == 0x20B:  # PE32+
        dd_offset = opt_offset + 112
        num_rva = struct.unpack_from("<I", data, opt_offset + 108)[0]
    else:
        dd_offset = None
        num_rva = 0

    sections_offset = opt_offset + opt_header_size
    sections = []
    for i in range(num_sections):
        sec_off = sections_offset + i * 40
        if sec_off + 40 > len(data):
            break
        virt_size, virt_addr, raw_size, raw_ptr = struct.unpack_from("<IIII", data, sec_off + 8)
        sections.append((virt_addr, virt_size, raw_ptr, raw_size))

    has_clr = False
    il_only = False
    requires_32bit = False

    if dd_offset is not None and num_rva > 14:
        clr_entry_off = dd_offset + 14 * 8
        if clr_entry_off + 8 <= len(data):
            clr_rva, clr_size = struct.unpack_from("<II", data, clr_entry_off)
            if clr_rva != 0 and clr_size >= 20:
                has_clr = True
                clr_file_off = rva_to_offset(clr_rva, sections)
                if clr_file_off is not None and clr_file_off + 20 <= len(data):
                    clr_flags = struct.unpack_from("<I", data, clr_file_off + 16)[0]
                    il_only = bool(clr_flags & COMIMAGE_FLAGS_ILONLY)
                    requires_32bit = bool(clr_flags & COMIMAGE_FLAGS_32BITREQUIRED)

    # An architecture-neutral managed assembly is a PE32 (I386) CLR DLL with ILONLY and not 32BITREQUIRED
    is_managed_anycpu = (
        has_clr
        and il_only
        and not requires_32bit
        and machine == IMAGE_FILE_MACHINE_I386
        and path.lower().endswith(".dll")
    )

    return {
        "machine": machine,
        "subsystem": subsystem,
        "has_clr": has_clr,
        "is_managed_anycpu": is_managed_anycpu,
    }


def main():
    parser = argparse.ArgumentParser(description="Verify PE binary architectures in an RDPDeck output directory.")
    parser.add_argument("--dir", required=True, help="Publish directory to inspect")
    parser.add_argument("--expected", required=True, choices=["win-x64", "win-arm64"], help="Expected target RID")
    args = parser.parse_args()

    expected_machine = IMAGE_FILE_MACHINE_AMD64 if args.expected == "win-x64" else IMAGE_FILE_MACHINE_ARM64
    expected_name = MACHINE_NAMES[expected_machine]

    if not os.path.isdir(args.dir):
        print(f"ERROR: Directory not found: {args.dir}", file=sys.stderr)
        return 1

    apphost_found = False
    native_ok = 0
    managed_anycpu = 0
    mismatches = []

    for root, _, files in os.walk(args.dir):
        for name in sorted(files):
            lower = name.lower()
            if not (lower.endswith(".exe") or lower.endswith(".dll")):
                continue

            full_path = os.path.join(root, name)
            rel_path = os.path.relpath(full_path, args.dir)
            info = inspect_pe(full_path)
            if info is None:
                continue

            machine = info["machine"]
            machine_name = MACHINE_NAMES.get(machine, f"Unknown (0x{machine:04X})")

            if lower == "rdpdeck.exe":
                apphost_found = True
                sub_name = SUBSYSTEM_NAMES.get(info["subsystem"], f"0x{info['subsystem']:04X}")
                print(f"  [AppHost]  {rel_path}: {machine_name}, Subsystem={sub_name}")
                if machine != expected_machine:
                    mismatches.append(f"{rel_path}: expected {expected_name}, got {machine_name}")
                else:
                    native_ok += 1
                continue

            if info["is_managed_anycpu"]:
                managed_anycpu += 1
                continue

            # Architecture-specific binary (native DLL, ReadyToRun managed DLL, or native EXE)
            if machine != expected_machine:
                mismatches.append(f"{rel_path}: expected {expected_name}, got {machine_name}")
            else:
                native_ok += 1

    print(
        f"Verification summary ({args.expected} -> {args.dir}): "
        f"native/arch-specific OK={native_ok}, managed AnyCPU (ILOnly)={managed_anycpu}, mismatches={len(mismatches)}"
    )

    if not apphost_found:
        print("ERROR: RDPDeck.exe apphost not found in publish output.", file=sys.stderr)
        return 1

    if mismatches:
        print("ERROR: Architecture mismatches detected:", file=sys.stderr)
        for m in mismatches:
            print(f"  - {m}", file=sys.stderr)
        return 1

    print(f"PASS: All architecture-specific binaries match {expected_name}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
