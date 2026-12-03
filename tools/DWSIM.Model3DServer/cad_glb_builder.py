#!/usr/bin/env python3
"""
Parametric CAD-grade glTF 2.0 (.glb) chemical engineering equipment generator.

Generates clean, smooth-normal, multi-material PBR .glb meshes for LOCAL-DWSIM's 3D Flow
explorer (compatible with Blender, Three.js, Godot, and LOCAL-DWSIM's built-in GLB engine).
Uses only Python stdlib + numpy.
"""

import argparse
import json
import math
import os
import struct
from typing import List, Tuple

import numpy as np


class GlbMeshBuilder:
    """Accumulates multi-material 3D primitives and exports a valid glTF 2.0 binary (.glb)."""

    def __init__(self):
        self.materials: List[dict] = []
        self.mat_map: dict = {}
        self.primitives: List[Tuple[np.ndarray, np.ndarray, np.ndarray, int]] = []

    def add_material(self, name: str, rgba: Tuple[float, float, float, float],
                     metallic: float = 0.65, roughness: float = 0.35) -> int:
        key = (name, rgba, metallic, roughness)
        if key in self.mat_map:
            return self.mat_map[key]
        idx = len(self.materials)
        self.materials.append({
            "name": name,
            "pbrMetallicRoughness": {
                "baseColorFactor": [float(c) for c in rgba],
                "metallicFactor": float(metallic),
                "roughnessFactor": float(roughness),
            },
        })
        self.mat_map[key] = idx
        return idx

    def _add_raw(self, verts: np.ndarray, norms: np.ndarray, indices: np.ndarray, mat_idx: int):
        v = np.asarray(verts, dtype=np.float32)
        n = np.asarray(norms, dtype=np.float32)
        lens = np.linalg.norm(n, axis=1, keepdims=True)
        n = np.divide(n, np.where(lens > 1e-8, lens, 1.0))
        idx = np.asarray(indices, dtype=np.uint32)
        self.primitives.append((v, n, idx, mat_idx))

    def add_box(self, cx: float, cy: float, cz: float,
                sx: float, sy: float, sz: float, mat_idx: int):
        hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
        faces = [
            ((0, 1, 0), [(-hx, hy, -hz), (-hx, hy, hz), (hx, hy, hz), (hx, hy, -hz)]),
            ((0, -1, 0), [(-hx, -hy, hz), (-hx, -hy, -hz), (hx, -hy, -hz), (hx, -hy, hz)]),
            ((0, 0, 1), [(-hx, -hy, hz), (hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz)]),
            ((0, 0, -1), [(hx, -hy, -hz), (-hx, -hy, -hz), (-hx, hy, -hz), (hx, hy, -hz)]),
            ((1, 0, 0), [(hx, -hy, hz), (hx, -hy, -hz), (hx, hy, -hz), (hx, hy, hz)]),
            ((-1, 0, 0), [(-hx, -hy, -hz), (-hx, -hy, hz), (-hx, hy, hz), (-hx, hy, -hz)]),
        ]
        verts, norms, idx = [], [], []
        for normal, quad in faces:
            base = len(verts)
            for px, py, pz in quad:
                verts.append((cx + px, cy + py, cz + pz))
                norms.append(normal)
            idx.extend([base, base + 1, base + 2, base, base + 2, base + 3])
        self._add_raw(verts, norms, idx, mat_idx)

    def add_lathe_y(self, cx: float, cz: float, profile: List[Tuple[float, float]],
                    mat_idx: int, segs: int = 24, cap_bottom: bool = True, cap_top: bool = True):
        """Revolves a list of (radius, y) points around the vertical Y axis with smooth normals."""
        angles = np.linspace(0.0, 2.0 * math.pi, segs, endpoint=False)
        cos_a = np.cos(angles)
        sin_a = np.sin(angles)

        # Compute smooth profile normals in (r, y) plane
        prof_n = []
        m = len(profile)
        for i in range(m):
            r0, y0 = profile[max(0, i - 1)]
            r1, y1 = profile[min(m - 1, i + 1)]
            dr, dy = r1 - r0, y1 - y0
            nr, ny = dy, -dr
            ln = math.hypot(nr, ny)
            if ln < 1e-8:
                nr, ny = 1.0, 0.0
            else:
                nr, ny = nr / ln, ny / ln
            prof_n.append((nr, ny))

        verts, norms, idx = [], [], []
        for i, (r, y) in enumerate(profile):
            nr, ny = prof_n[i]
            for s in range(segs):
                verts.append((cx + r * cos_a[s], y, cz + r * sin_a[s]))
                norms.append((nr * cos_a[s], ny, nr * sin_a[s]))

        for i in range(m - 1):
            row0 = i * segs
            row1 = (i + 1) * segs
            for s in range(segs):
                sn = (s + 1) % segs
                idx.extend([row0 + s, row0 + sn, row1 + sn, row0 + s, row1 + sn, row1 + s])

        if cap_bottom and profile[0][0] > 1e-5:
            r0, y0 = profile[0]
            center = len(verts)
            verts.append((cx, y0, cz))
            norms.append((0.0, -1.0, 0.0))
            ring = len(verts)
            for s in range(segs):
                verts.append((cx + r0 * cos_a[s], y0, cz + r0 * sin_a[s]))
                norms.append((0.0, -1.0, 0.0))
            for s in range(segs):
                sn = (s + 1) % segs
                idx.extend([center, ring + sn, ring + s])

        if cap_top and profile[-1][0] > 1e-5:
            r1, y1 = profile[-1]
            center = len(verts)
            verts.append((cx, y1, cz))
            norms.append((0.0, 1.0, 0.0))
            ring = len(verts)
            for s in range(segs):
                verts.append((cx + r1 * cos_a[s], y1, cz + r1 * sin_a[s]))
                norms.append((0.0, 1.0, 0.0))
            for s in range(segs):
                sn = (s + 1) % segs
                idx.extend([center, ring + s, ring + sn])

        self._add_raw(verts, norms, idx, mat_idx)

    def add_cylinder_y(self, cx: float, y0: float, y1: float, cz: float,
                       r0: float, r1: float, mat_idx: int, segs: int = 24,
                       cap_bottom: bool = True, cap_top: bool = True):
        self.add_lathe_y(cx, cz, [(r0, y0), (r1, y1)], mat_idx, segs=segs,
                         cap_bottom=cap_bottom, cap_top=cap_top)

    def add_cylinder_x(self, x0: float, x1: float, cy: float, cz: float,
                       r0: float, r1: float, mat_idx: int, segs: int = 24,
                       cap_left: bool = True, cap_right: bool = True):
        """Horizontal cylinder along X axis with smooth cylindrical normals."""
        angles = np.linspace(0.0, 2.0 * math.pi, segs, endpoint=False)
        cos_a = np.cos(angles)
        sin_a = np.sin(angles)
        verts, norms, idx = [], [], []
        for x, r in ((x0, r0), (x1, r1)):
            for s in range(segs):
                verts.append((x, cy + r * sin_a[s], cz + r * cos_a[s]))
                norms.append((0.0, sin_a[s], cos_a[s]))
        for s in range(segs):
            sn = (s + 1) % segs
            idx.extend([s, segs + s, segs + sn, s, segs + sn, sn])

        if cap_left and r0 > 1e-5:
            c = len(verts)
            verts.append((x0, cy, cz))
            norms.append((-1.0, 0.0, 0.0))
            ring = len(verts)
            for s in range(segs):
                verts.append((x0, cy + r0 * sin_a[s], cz + r0 * cos_a[s]))
                norms.append((-1.0, 0.0, 0.0))
            for s in range(segs):
                sn = (s + 1) % segs
                idx.extend([c, ring + s, ring + sn])

        if cap_right and r1 > 1e-5:
            c = len(verts)
            verts.append((x1, cy, cz))
            norms.append((1.0, 0.0, 0.0))
            ring = len(verts)
            for s in range(segs):
                verts.append((x1, cy + r1 * sin_a[s], cz + r1 * cos_a[s]))
                norms.append((1.0, 0.0, 0.0))
            for s in range(segs):
                sn = (s + 1) % segs
                idx.extend([c, ring + sn, ring + s])

        self._add_raw(verts, norms, idx, mat_idx)

    def add_cylinder_z(self, cx: float, cy: float, z0: float, z1: float,
                       r: float, mat_idx: int, segs: int = 18):
        angles = np.linspace(0.0, 2.0 * math.pi, segs, endpoint=False)
        cos_a = np.cos(angles)
        sin_a = np.sin(angles)
        verts, norms, idx = [], [], []
        for z in (z0, z1):
            for s in range(segs):
                verts.append((cx + r * cos_a[s], cy + r * sin_a[s], z))
                norms.append((cos_a[s], sin_a[s], 0.0))
        for s in range(segs):
            sn = (s + 1) % segs
            idx.extend([s, sn, segs + sn, s, segs + sn, segs + s])
        for z, nz, flip in ((z0, -1.0, True), (z1, 1.0, False)):
            c = len(verts)
            verts.append((cx, cy, z))
            norms.append((0.0, 0.0, nz))
            ring = len(verts)
            for s in range(segs):
                verts.append((cx + r * cos_a[s], cy + r * sin_a[s], z))
                norms.append((0.0, 0.0, nz))
            for s in range(segs):
                sn = (s + 1) % segs
                if flip:
                    idx.extend([c, ring + sn, ring + s])
                else:
                    idx.extend([c, ring + s, ring + sn])
        self._add_raw(verts, norms, idx, mat_idx)

    def add_dished_head_y(self, cx: float, y_base: float, cz: float,
                          radius: float, height: float, mat_idx: int, up: bool = True, segs: int = 24):
        pts = []
        steps = 8
        for i in range(steps + 1):
            t = (i / steps) * (math.pi * 0.5)
            r = radius * math.cos(t)
            y = y_base + (height * math.sin(t) if up else -height * math.sin(t))
            pts.append((max(1e-4, r), y))
        if not up:
            pts.reverse()
        self.add_lathe_y(cx, cz, pts, mat_idx, segs=segs, cap_bottom=False, cap_top=False)

    def add_torus_y(self, cx: float, cy: float, cz: float,
                    major_r: float, minor_r: float, mat_idx: int,
                    major_segs: int = 24, minor_segs: int = 10):
        verts, norms, idx = [], [], []
        for i in range(major_segs):
            u = i * 2.0 * math.pi / major_segs
            cu, su = math.cos(u), math.sin(u)
            for j in range(minor_segs):
                v = j * 2.0 * math.pi / minor_segs
                cv, sv = math.cos(v), math.sin(v)
                r = major_r + minor_r * cv
                verts.append((cx + r * cu, cy + minor_r * sv, cz + r * su))
                norms.append((cv * cu, sv, cv * su))
        for i in range(major_segs):
            inext = (i + 1) % major_segs
            for j in range(minor_segs):
                jnext = (j + 1) % minor_segs
                a = i * minor_segs + j
                b = inext * minor_segs + j
                c = inext * minor_segs + jnext
                d = i * minor_segs + jnext
                idx.extend([a, b, c, a, c, d])
        self._add_raw(verts, norms, idx, mat_idx)

    def add_nozzle_x(self, x_start: float, x_end: float, cy: float, cz: float,
                     r: float, pipe_mat: int, flange_mat: int):
        self.add_cylinder_x(min(x_start, x_end), max(x_start, x_end), cy, cz, r, r, pipe_mat, segs=16)
        fx = x_end
        dx = 0.045 if x_end >= x_start else -0.045
        self.add_cylinder_x(min(fx - dx, fx), max(fx - dx, fx), cy, cz, r * 1.48, r * 1.48, flange_mat, segs=18)

    def add_nozzle_y(self, cx: float, y_start: float, y_end: float, cz: float,
                     r: float, pipe_mat: int, flange_mat: int):
        self.add_cylinder_y(cx, min(y_start, y_end), max(y_start, y_end), cz, r, r, pipe_mat, segs=16)
        fy = y_end
        dy = 0.045 if y_end >= y_start else -0.045
        self.add_cylinder_y(cx, min(fy - dy, fy), max(fy - dy, fy), cz, r * 1.48, r * 1.48, flange_mat, segs=18)

    def export_glb(self) -> bytes:
        # Merge primitives by material index for compact, efficient GLB
        grouped: dict = {}
        for v, n, idx, mat in self.primitives:
            grouped.setdefault(mat, []).append((v, n, idx))

        bin_chunks = bytearray()
        buffer_views = []
        accessors = []
        gltf_prims = []

        def append_buffer(raw_bytes: bytes, target: int) -> int:
            while len(bin_chunks) % 4 != 0:
                bin_chunks.append(0)
            offset = len(bin_chunks)
            bin_chunks.extend(raw_bytes)
            bv_idx = len(buffer_views)
            buffer_views.append({
                "buffer": 0,
                "byteOffset": offset,
                "byteLength": len(raw_bytes),
                "target": target,
            })
            return bv_idx

        for mat_idx, items in grouped.items():
            all_v, all_n, all_i = [], [], []
            v_off = 0
            for v, n, idx in items:
                all_v.append(v)
                all_n.append(n)
                all_i.append(idx + v_off)
                v_off += len(v)
            verts = np.concatenate(all_v, axis=0).astype(np.float32)
            norms = np.concatenate(all_n, axis=0).astype(np.float32)
            indices = np.concatenate(all_i, axis=0).astype(np.uint32)

            v_bv = append_buffer(verts.tobytes(), 34962)
            n_bv = append_buffer(norms.tobytes(), 34962)
            i_bv = append_buffer(indices.tobytes(), 34963)

            v_acc = len(accessors)
            accessors.append({
                "bufferView": v_bv,
                "componentType": 5126,
                "count": int(len(verts)),
                "type": "VEC3",
                "min": [float(x) for x in verts.min(axis=0)],
                "max": [float(x) for x in verts.max(axis=0)],
            })
            n_acc = len(accessors)
            accessors.append({
                "bufferView": n_bv,
                "componentType": 5126,
                "count": int(len(norms)),
                "type": "VEC3",
            })
            i_acc = len(accessors)
            accessors.append({
                "bufferView": i_bv,
                "componentType": 5125,
                "count": int(len(indices)),
                "type": "SCALAR",
            })

            gltf_prims.append({
                "attributes": {"POSITION": v_acc, "NORMAL": n_acc},
                "indices": i_acc,
                "material": mat_idx,
            })

        while len(bin_chunks) % 4 != 0:
            bin_chunks.append(0)

        gltf = {
            "asset": {"version": "2.0", "generator": "LOCAL-DWSIM CAD GLB Builder"},
            "scene": 0,
            "scenes": [{"nodes": [0]}],
            "nodes": [{"mesh": 0, "name": "Equipment"}],
            "meshes": [{"name": "EquipmentMesh", "primitives": gltf_prims}],
            "materials": self.materials,
            "buffers": [{"byteLength": len(bin_chunks)}],
            "bufferViews": buffer_views,
            "accessors": accessors,
        }

        json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
        while len(json_bytes) % 4 != 0:
            json_bytes += b" "

        total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_chunks)
        header = struct.pack("<4sII", b"glTF", 2, total_len)
        json_chunk = struct.pack("<I4s", len(json_bytes), b"JSON") + json_bytes
        bin_chunk = struct.pack("<I4s", len(bin_chunks), b"BIN\x00") + bytes(bin_chunks)
        return header + json_chunk + bin_chunk


# ── Equipment Builders ─────────────────────────────────────────────────────────────────────

def _palette(b: GlbMeshBuilder):
    return {
        "stainless": b.add_material("StainlessSteel", (0.76, 0.81, 0.86, 1.0), metallic=0.80, roughness=0.28),
        "cladding": b.add_material("AlumCladding", (0.83, 0.86, 0.90, 1.0), metallic=0.72, roughness=0.34),
        "steel": b.add_material("StructuralSteel", (0.28, 0.34, 0.42, 1.0), metallic=0.60, roughness=0.48),
        "dark": b.add_material("DarkBaseSteel", (0.17, 0.21, 0.28, 1.0), metallic=0.55, roughness=0.52),
        "flange": b.add_material("SteelFlange", (0.58, 0.64, 0.72, 1.0), metallic=0.85, roughness=0.25),
        "blue": b.add_material("ProcessBlue", (0.14, 0.46, 0.78, 1.0), metallic=0.35, roughness=0.38),
        "teal": b.add_material("IndustrialTeal", (0.08, 0.56, 0.54, 1.0), metallic=0.40, roughness=0.36),
        "amber": b.add_material("ThermalAmber", (0.85, 0.44, 0.14, 1.0), metallic=0.50, roughness=0.34),
        "copper": b.add_material("CopperBrass", (0.82, 0.60, 0.28, 1.0), metallic=0.88, roughness=0.24),
        "rail": b.add_material("SafetyYellow", (0.92, 0.74, 0.18, 1.0), metallic=0.30, roughness=0.42),
        "reactor": b.add_material("ReactorCoat", (0.36, 0.42, 0.56, 1.0), metallic=0.55, roughness=0.34),
    }


def build_column() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Anchor base ring + tapered support skirt
    b.add_cylinder_y(0, 0.0, 0.07, 0, 0.58, 0.58, m["dark"], segs=24)
    b.add_cylinder_y(0, 0.07, 0.46, 0, 0.49, 0.44, m["steel"], segs=24)
    # Main insulated distillation tower
    b.add_cylinder_y(0, 0.46, 2.38, 0, 0.44, 0.44, m["cladding"], segs=28)
    b.add_dished_head_y(0, 2.38, 0, 0.44, 0.24, m["stainless"], up=True, segs=28)
    # Overhead vapor nozzle + flange
    b.add_nozzle_y(0, 2.58, 2.84, 0, 0.10, m["stainless"], m["flange"])
    # Welded section flange collars (solid steel rings flush on shell)
    for y in (0.48, 1.12, 1.76, 2.36):
        b.add_cylinder_y(0, y - 0.025, y + 0.025, 0, 0.465, 0.465, m["flange"], segs=28)
    # Two circular service platforms + safety yellow handrails
    for py in (1.16, 2.02):
        b.add_cylinder_y(0, py - 0.025, py + 0.025, 0, 0.66, 0.66, m["steel"], segs=24)
        b.add_torus_y(0, py + 0.22, 0, 0.64, 0.018, m["rail"], major_segs=24, minor_segs=8)
        for k in range(6):
            a = k * 2.0 * math.pi / 6.0
            b.add_cylinder_y(0.64 * math.cos(a), py, py + 0.22, 0.64 * math.sin(a), 0.015, 0.015, m["rail"], segs=8)
    # Caged vertical ladder along +Z side
    for lx in (-0.09, 0.09):
        b.add_cylinder_y(lx, 0.07, 2.24, 0.54, 0.015, 0.015, m["rail"], segs=8)
    for ry in np.linspace(0.24, 2.18, 11):
        b.add_cylinder_x(-0.09, 0.09, float(ry), 0.54, 0.010, 0.010, m["rail"], segs=8)
    # Side feed & reboiler nozzles
    b.add_nozzle_x(-0.42, -0.68, 1.44, 0.0, 0.085, m["stainless"], m["flange"])
    b.add_nozzle_x(0.42, 0.68, 0.72, 0.0, 0.095, m["amber"], m["flange"])
    return b.export_glb()


def build_vessel() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Four structural legs with footplates
    for a in (0.6, 2.2, 3.8, 5.4):
        lx, lz = 0.42 * math.cos(a), 0.42 * math.sin(a)
        b.add_box(lx, 0.03, lz, 0.14, 0.06, 0.14, m["dark"])
        b.add_cylinder_y(lx, 0.06, 0.58, lz, 0.045, 0.045, m["steel"], segs=12)
    # Bottom & top dished heads + main stainless pressure shell
    b.add_dished_head_y(0, 0.54, 0, 0.52, 0.24, m["stainless"], up=False, segs=28)
    b.add_cylinder_y(0, 0.54, 1.46, 0, 0.52, 0.52, m["stainless"], segs=28)
    b.add_dished_head_y(0, 1.46, 0, 0.52, 0.26, m["stainless"], up=True, segs=28)
    # Center weld seam & reinforcing collar
    b.add_cylinder_y(0, 0.98, 1.04, 0, 0.545, 0.545, m["blue"], segs=28)
    # Top gas nozzle, bottom liquid outlet, side feed nozzle, bolted manway
    b.add_nozzle_y(0, 1.68, 1.94, 0, 0.10, m["stainless"], m["flange"])
    b.add_nozzle_y(0, 0.34, 0.12, 0, 0.09, m["stainless"], m["flange"])
    b.add_nozzle_x(-0.50, -0.76, 1.08, 0.0, 0.09, m["stainless"], m["flange"])
    b.add_cylinder_z(0.0, 0.85, 0.48, 0.64, 0.14, m["flange"], segs=18)
    return b.export_glb()


def build_reactor() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Support skirt + anchor ring
    b.add_cylinder_y(0, 0.0, 0.07, 0, 0.60, 0.60, m["dark"], segs=24)
    b.add_cylinder_y(0, 0.07, 0.36, 0, 0.52, 0.50, m["steel"], segs=24)
    # Main vessel + thermal jacket band
    b.add_cylinder_y(0, 0.36, 1.56, 0, 0.50, 0.50, m["stainless"], segs=28)
    b.add_cylinder_y(0, 0.54, 1.32, 0, 0.54, 0.54, m["reactor"], segs=28)
    b.add_dished_head_y(0, 1.56, 0, 0.50, 0.26, m["stainless"], up=True, segs=28)
    # Top agitator gearbox + vertical drive motor
    b.add_cylinder_y(0, 1.78, 1.92, 0, 0.20, 0.18, m["flange"], segs=18)
    b.add_box(0, 2.02, 0, 0.28, 0.20, 0.28, m["steel"])
    b.add_cylinder_y(0, 2.12, 2.46, 0, 0.14, 0.14, m["teal"], segs=18)
    # Process nozzles
    b.add_nozzle_x(-0.50, -0.76, 1.38, 0.0, 0.085, m["stainless"], m["flange"])
    b.add_nozzle_x(0.50, 0.76, 0.62, 0.0, 0.085, m["stainless"], m["flange"])
    return b.export_glb()


def build_exchanger(accent: str = "blue") -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Twin support saddles
    for sx in (-0.42, 0.42):
        b.add_box(sx, 0.03, 0.0, 0.22, 0.06, 0.64, m["dark"])
        b.add_box(sx, 0.20, 0.0, 0.14, 0.32, 0.52, m["steel"])
    # Horizontal shell barrel
    b.add_cylinder_x(-0.62, 0.62, 0.56, 0.0, 0.34, 0.34, m["cladding"], segs=28)
    # Bolted heavy channel flanges + front/rear bonnets
    b.add_cylinder_x(-0.68, -0.60, 0.56, 0.0, 0.41, 0.41, m["flange"], segs=28)
    b.add_cylinder_x(0.60, 0.68, 0.56, 0.0, 0.41, 0.41, m["flange"], segs=28)
    b.add_cylinder_x(-0.88, -0.68, 0.56, 0.0, 0.34, 0.34, m[accent], segs=28)
    b.add_cylinder_x(0.68, 0.84, 0.56, 0.0, 0.34, 0.22, m[accent], segs=28)
    # Top/bottom shell nozzles + end tube nozzles
    b.add_nozzle_y(-0.34, 0.86, 1.12, 0.0, 0.08, m["stainless"], m["flange"])
    b.add_nozzle_y(0.34, 0.86, 1.12, 0.0, 0.08, m["stainless"], m["flange"])
    b.add_nozzle_x(-0.86, -1.04, 0.68, 0.0, 0.07, m["stainless"], m["flange"])
    b.add_nozzle_x(-0.86, -1.04, 0.44, 0.0, 0.07, m["stainless"], m["flange"])
    return b.export_glb()


def build_pump() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Heavy welded skid baseplate
    b.add_box(0.0, 0.05, 0.0, 1.24, 0.10, 0.62, m["dark"])
    # Finned electric drive motor (left)
    b.add_cylinder_x(-0.52, -0.02, 0.38, 0.0, 0.24, 0.24, m["steel"], segs=24)
    for fx in np.linspace(-0.46, -0.08, 6):
        b.add_cylinder_x(float(fx) - 0.012, float(fx) + 0.012, 0.38, 0.0, 0.275, 0.275, m["flange"], segs=20)
    b.add_box(-0.28, 0.64, 0.0, 0.18, 0.12, 0.18, m["dark"])  # terminal box
    # Shaft coupling guard
    b.add_cylinder_x(-0.02, 0.16, 0.38, 0.0, 0.11, 0.11, m["rail"], segs=16)
    # Centrifugal volute casing (right) + suction & discharge nozzles
    b.add_cylinder_x(0.16, 0.44, 0.42, 0.0, 0.31, 0.29, m["teal"], segs=24)
    b.add_nozzle_x(0.42, 0.66, 0.42, 0.0, 0.10, m["stainless"], m["flange"])
    b.add_nozzle_y(0.30, 0.68, 0.98, 0.0, 0.095, m["stainless"], m["flange"])
    return b.export_glb()


def build_valve() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Horizontal flanged pipe body + central globe bulge
    b.add_cylinder_x(-0.50, 0.50, 0.34, 0.0, 0.12, 0.12, m["stainless"], segs=20)
    b.add_cylinder_x(-0.52, -0.44, 0.34, 0.0, 0.24, 0.24, m["flange"], segs=20)
    b.add_cylinder_x(0.44, 0.52, 0.34, 0.0, 0.24, 0.24, m["flange"], segs=20)
    b.add_cylinder_y(0, 0.18, 0.52, 0, 0.22, 0.22, m["steel"], segs=20)
    # Bonnet + twin yoke pillars + actuator diaphragm dome + handwheel
    b.add_cylinder_y(0, 0.52, 0.72, 0, 0.11, 0.09, m["flange"], segs=16)
    b.add_cylinder_y(-0.11, 0.66, 0.98, 0, 0.025, 0.025, m["steel"], segs=10)
    b.add_cylinder_y(0.11, 0.66, 0.98, 0, 0.025, 0.025, m["steel"], segs=10)
    b.add_cylinder_y(0, 0.98, 1.12, 0, 0.30, 0.30, m["blue"], segs=24)
    b.add_dished_head_y(0, 1.12, 0, 0.30, 0.12, m["blue"], up=True, segs=24)
    b.add_torus_y(0, 1.28, 0, 0.19, 0.025, m["rail"], major_segs=20, minor_segs=8)
    return b.export_glb()


def build_manifold() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Twin brackets + horizontal process header + 3 flanged branches
    for sx in (-0.32, 0.32):
        b.add_box(sx, 0.16, 0.0, 0.10, 0.32, 0.32, m["dark"])
    b.add_cylinder_x(-0.52, 0.52, 0.42, 0.0, 0.18, 0.18, m["stainless"], segs=22)
    b.add_cylinder_x(-0.56, -0.49, 0.42, 0.0, 0.24, 0.24, m["flange"], segs=22)
    b.add_cylinder_x(0.49, 0.56, 0.42, 0.0, 0.24, 0.24, m["flange"], segs=22)
    for bx in (-0.24, 0.0, 0.24):
        b.add_nozzle_y(bx, 0.56, 0.80, 0.0, 0.075, m["blue"], m["flange"])
    return b.export_glb()


def build_unit() -> bytes:
    b = GlbMeshBuilder()
    m = _palette(b)
    # Industrial process skid / control module (replaces plain grey cube!)
    b.add_box(0.0, 0.05, 0.0, 0.96, 0.10, 0.78, m["dark"])
    b.add_box(0.0, 0.42, 0.0, 0.78, 0.64, 0.58, m["steel"])
    b.add_box(0.0, 0.76, 0.0, 0.84, 0.06, 0.64, m["flange"])
    # Twin process cylinders + top gauge dome
    b.add_cylinder_y(-0.22, 0.79, 1.06, 0.0, 0.14, 0.14, m["stainless"], segs=18)
    b.add_cylinder_y(0.22, 0.79, 1.06, 0.0, 0.14, 0.14, m["blue"], segs=18)
    b.add_nozzle_x(-0.39, -0.58, 0.44, 0.0, 0.07, m["stainless"], m["flange"])
    b.add_nozzle_x(0.39, 0.58, 0.44, 0.0, 0.07, m["stainless"], m["flange"])
    return b.export_glb()


def build_stream() -> bytes:
    """Compact metallic flanged pipe-junction / flow sensor collar (clean CAD node, no candy ball)."""
    b = GlbMeshBuilder()
    m = _palette(b)
    b.add_cylinder_x(-0.22, 0.22, 0.0, 0.0, 0.11, 0.11, m["stainless"], segs=20)
    b.add_cylinder_x(-0.24, -0.18, 0.0, 0.0, 0.17, 0.17, m["flange"], segs=20)
    b.add_cylinder_x(0.18, 0.24, 0.0, 0.0, 0.17, 0.17, m["flange"], segs=20)
    # Pointed directional flow cone inside
    b.add_cylinder_x(-0.08, 0.14, 0.0, 0.0, 0.15, 0.02, m["blue"], segs=18)
    return b.export_glb()


def build_energy() -> bytes:
    """Compact brushed-copper thermal/electrical transfer coil node (replaces Sims diamond)."""
    b = GlbMeshBuilder()
    m = _palette(b)
    b.add_cylinder_y(0, -0.18, 0.18, 0, 0.12, 0.12, m["dark"], segs=18)
    b.add_torus_y(0, -0.09, 0, 0.16, 0.036, m["copper"], major_segs=20, minor_segs=10)
    b.add_torus_y(0, 0.0, 0, 0.17, 0.036, m["amber"], major_segs=20, minor_segs=10)
    b.add_torus_y(0, 0.09, 0, 0.16, 0.036, m["copper"], major_segs=20, minor_segs=10)
    return b.export_glb()


BUILDERS = {
    "column": build_column,
    "vessel": build_vessel,
    "reactor": build_reactor,
    "exchanger": lambda: build_exchanger("blue"),
    "heater": lambda: build_exchanger("amber"),
    "cooler": lambda: build_exchanger("teal"),
    "pump": build_pump,
    "valve": build_valve,
    "manifold": build_manifold,
    "unit": build_unit,
    "stream": build_stream,
    "energy": build_energy,
}


def build_category_glb(category: str) -> bytes:
    key = (category or "unit").strip().lower()
    fn = BUILDERS.get(key) or BUILDERS["unit"]
    return fn()


def main():
    parser = argparse.ArgumentParser(description="Generate CAD-grade .glb equipment models for LOCAL-DWSIM")
    parser.add_argument("--out", required=True, help="Output directory for .glb files")
    args = parser.parse_args()
    os.makedirs(args.out, exist_ok=True)
    for name, fn in BUILDERS.items():
        data = fn()
        path = os.path.join(args.out, f"{name}.glb")
        with open(path, "wb") as f:
            f.write(data)
        print(f"wrote {path} ({len(data):,} bytes)")


if __name__ == "__main__":
    main()
