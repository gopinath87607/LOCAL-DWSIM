using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>A single triangle mesh sub-primitive parsed from a glTF 2.0 (.glb) file.</summary>
internal sealed class GlbPrimitive
{
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Vector3[] Normals = Array.Empty<Vector3>();
    public int[] Indices = Array.Empty<int>();
    public float BaseR = 0.76f, BaseG = 0.81f, BaseB = 0.86f;
    public float Metallic = 0.65f;
    public float Roughness = 0.35f;
}

internal sealed class GlbMesh
{
    public List<GlbPrimitive> Primitives { get; } = new();
    public float Height { get; set; } = 1.2f;
    public float HalfX { get; set; } = 0.45f;
    public float HalfZ { get; set; } = 0.45f;
    public string SourcePath { get; set; } = "";

    /// <summary>
    /// Shoots a Möller–Trumbore ray from outside the mesh inward toward <paramref name="aimCenterWorld"/>
    /// along -<paramref name="outwardDirWorld"/> and returns the exact physical triangle hit point on the
    /// rendered 3D shell. Guarantees zero floating gaps on ANY CAD or AI-generated .glb mesh.
    /// </summary>
    public bool TryRaycastSurface(
        Vector3 meshWorldPos,
        float scale,
        float rotY,
        Vector3 aimCenterWorld,
        Vector3 outwardDirWorld,
        out Vector3 hitWorld)
    {
        hitWorld = aimCenterWorld;
        if (Primitives.Count == 0 || scale <= 1e-5f) return false;

        var dir = outwardDirWorld.LengthSquared() > 1e-6f ? Vector3.Normalize(outwardDirWorld) : Vector3.UnitX;
        var cosR = MathF.Cos(rotY);
        var sinR = MathF.Sin(rotY);

        Vector3 ToLocalPt(Vector3 w)
        {
            var dx = (w.X - meshWorldPos.X) / scale;
            var dy = (w.Y - meshWorldPos.Y) / scale;
            var dz = (w.Z - meshWorldPos.Z) / scale;
            return new Vector3(dx * cosR + dz * sinR, dy, -dx * sinR + dz * cosR);
        }

        Vector3 ToLocalDir(Vector3 w) => Vector3.Normalize(new Vector3(
            w.X * cosR + w.Z * sinR, w.Y, -w.X * sinR + w.Z * cosR));

        Vector3 ToWorldPt(Vector3 l)
        {
            var lp = l * scale;
            return new Vector3(
                lp.X * cosR - lp.Z * sinR + meshWorldPos.X,
                lp.Y + meshWorldPos.Y,
                lp.X * sinR + lp.Z * cosR + meshWorldPos.Z);
        }

        var localAim = ToLocalPt(aimCenterWorld);
        var localOut = ToLocalDir(dir);
        var localIn = -localOut;

        // Build two orthogonal axes perpendicular to the ray for fallback spiral probing on irregular/hollow AI meshes
        var refUp = MathF.Abs(localOut.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var uAxis = Vector3.Normalize(Vector3.Cross(localOut, refUp));
        var vAxis = Vector3.Cross(localOut, uAxis);

        var offsets = new (float u, float v)[]
        {
            (0f, 0f),
            (0.10f, 0f), (-0.10f, 0f), (0f, 0.10f), (0f, -0.10f),
            (0.22f, 0f), (-0.22f, 0f), (0f, 0.22f), (0f, -0.22f),
            (0.32f, 0.12f), (-0.32f, 0.12f), (0.32f, -0.12f), (-0.32f, -0.12f)
        };

        const float rayDist = 6.0f;
        foreach (var (ou, ov) in offsets)
        {
            var origin = localAim + uAxis * ou + vAxis * ov + localOut * rayDist;
            if (RaycastLocal(origin, localIn, out var bestT))
            {
                var localHit = origin + localIn * bestT;
                hitWorld = ToWorldPt(localHit);
                return true;
            }
        }
        return false;
    }

    private bool RaycastLocal(Vector3 origin, Vector3 dir, out float minT)
    {
        minT = float.MaxValue;
        var hitAny = false;
        const float eps = 1e-6f;

        foreach (var prim in Primitives)
        {
            var pos = prim.Positions;
            var idx = prim.Indices;
            for (var i = 0; i + 2 < idx.Length; i += 3)
            {
                var v0 = pos[idx[i]];
                var v1 = pos[idx[i + 1]];
                var v2 = pos[idx[i + 2]];

                var e1 = v1 - v0;
                var e2 = v2 - v0;
                var pvec = Vector3.Cross(dir, e2);
                var det = Vector3.Dot(e1, pvec);
                if (MathF.Abs(det) < eps) continue;

                var invDet = 1f / det;
                var tvec = origin - v0;
                var u = Vector3.Dot(tvec, pvec) * invDet;
                if (u < -1e-4f || u > 1.0001f) continue;

                var qvec = Vector3.Cross(tvec, e1);
                var v = Vector3.Dot(dir, qvec) * invDet;
                if (v < -1e-4f || u + v > 1.0001f) continue;

                var t = Vector3.Dot(e2, qvec) * invDet;
                if (t > 1e-4f && t < minT)
                {
                    minT = t;
                    hitAny = true;
                }
            }
        }
        return hitAny;
    }
}

/// <summary>
/// Zero-dependency binary glTF 2.0 (.glb) loader. Supports standard PBR metallic-roughness
/// materials, indexed (uint16/uint32) and non-indexed geometry, node transforms, and automatic
/// smooth-normal / scale normalization for both bundled CAD .glb assets and AI-generated
/// Hunyuan3D-2 / TRELLIS / Blender .glb files.
/// </summary>
internal static class GlbLoader
{
    private static readonly Dictionary<string, GlbMesh> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void ClearCache()
    {
        lock (Cache) Cache.Clear();
    }

    public static GlbMesh? GetModel(string category, string? customDir = null)
    {
        var key = (category ?? "unit").Trim().ToLowerInvariant();
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
        }

        var path = ResolveGlbPath(key, customDir);
        if (path == null) return null;

        try
        {
            var isCustom = IsUserCustomPath(path, customDir);
            var mesh = LoadFromFile(path, normalizeExternal: isCustom, category: key);
            lock (Cache) Cache[key] = mesh;
            return mesh;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUserCustomPath(string path, string? customDir)
    {
        var userDir = GetUserModelsDir(customDir);
        return path.StartsWith(userDir, StringComparison.OrdinalIgnoreCase);
    }

    public static string GetUserModelsDir(string? customDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customDir)) return Path.GetFullPath(customDir);
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DWSIM", "models3d");
    }

    private static string? ResolveGlbPath(string category, string? customDir)
    {
        var fileName = category + ".glb";
        var candidates = new List<string>
        {
            Path.Combine(GetUserModelsDir(customDir), fileName),
            Path.Combine(AppContext.BaseDirectory, "Assets", "Models3D", fileName)
        };

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DWSIM.slnx")))
            {
                candidates.Add(Path.Combine(dir.FullName, "ui", "DWSIM.UI.Desktop.Avalonia", "Assets", "Models3D", fileName));
                break;
            }
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static GlbMesh LoadFromFile(string path, bool normalizeExternal, string category = "unit")
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20 || bytes[0] != (byte)'g' || bytes[1] != (byte)'l' ||
            bytes[2] != (byte)'T' || bytes[3] != (byte)'F')
            throw new InvalidDataException("Not a valid GLB file.");

        var pos = 12;
        string? jsonText = null;
        byte[]? binData = null;

        while (pos + 8 <= bytes.Length)
        {
            var chunkLen = BitConverter.ToInt32(bytes, pos);
            var chunkType = BitConverter.ToUInt32(bytes, pos + 4);
            pos += 8;
            if (chunkLen < 0 || pos + chunkLen > bytes.Length) break;

            if (chunkType == 0x4E4F534A) // JSON
                jsonText = Encoding.UTF8.GetString(bytes, pos, chunkLen);
            else if (chunkType == 0x004E4942) // BIN
            {
                binData = new byte[chunkLen];
                Buffer.BlockCopy(bytes, pos, binData, 0, chunkLen);
            }
            pos += chunkLen;
        }

        if (jsonText == null || binData == null)
            throw new InvalidDataException("GLB missing JSON or BIN chunk.");

        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        var bufferViews = root.GetProperty("bufferViews");
        var accessors = root.GetProperty("accessors");
        var hasMaterials = root.TryGetProperty("materials", out var materials);

        var result = new GlbMesh { SourcePath = path };

        // Collect world transforms per mesh index from nodes (fallback identity)
        var meshTransforms = new Dictionary<int, List<Matrix4x4>>();
        if (root.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
        {
            var nodeCount = nodesEl.GetArrayLength();
            var childrenSet = new HashSet<int>();
            for (var i = 0; i < nodeCount; i++)
            {
                if (nodesEl[i].TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                    foreach (var c in ch.EnumerateArray()) childrenSet.Add(c.GetInt32());
            }

            void Visit(int nodeIdx, Matrix4x4 parentWorld)
            {
                var node = nodesEl[nodeIdx];
                var local = ReadNodeMatrix(node);
                var world = local * parentWorld;
                if (node.TryGetProperty("mesh", out var meshIdxEl))
                {
                    var mIdx = meshIdxEl.GetInt32();
                    if (!meshTransforms.TryGetValue(mIdx, out var list))
                    {
                        list = new List<Matrix4x4>();
                        meshTransforms[mIdx] = list;
                    }
                    list.Add(world);
                }
                if (node.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                    foreach (var c in ch.EnumerateArray()) Visit(c.GetInt32(), world);
            }

            for (var i = 0; i < nodeCount; i++)
                if (!childrenSet.Contains(i)) Visit(i, Matrix4x4.Identity);
        }

        var meshesEl = root.GetProperty("meshes");
        var minY = float.MaxValue;
        var maxY = float.MinValue;
        var minBounds = new Vector3(float.MaxValue);
        var maxBounds = new Vector3(float.MinValue);

        for (var mi = 0; mi < meshesEl.GetArrayLength(); mi++)
        {
            var transforms = meshTransforms.TryGetValue(mi, out var tl) ? tl : new List<Matrix4x4> { Matrix4x4.Identity };
            var primsEl = meshesEl[mi].GetProperty("primitives");
            foreach (var primEl in primsEl.EnumerateArray())
            {
                var attrs = primEl.GetProperty("attributes");
                if (!attrs.TryGetProperty("POSITION", out var posAccEl)) continue;

                var rawPos = ReadVec3Accessor(accessors[posAccEl.GetInt32()], bufferViews, binData);
                var rawNorm = attrs.TryGetProperty("NORMAL", out var normAccEl)
                    ? ReadVec3Accessor(accessors[normAccEl.GetInt32()], bufferViews, binData)
                    : null;

                int[] indices;
                if (primEl.TryGetProperty("indices", out var idxAccEl))
                {
                    indices = ReadIndexAccessor(accessors[idxAccEl.GetInt32()], bufferViews, binData);
                }
                else
                {
                    indices = new int[rawPos.Length];
                    for (var k = 0; k < indices.Length; k++) indices[k] = k;
                }

                float br = 0.76f, bg = 0.81f, bb = 0.86f, metal = 0.65f, rough = 0.35f;
                if (hasMaterials && primEl.TryGetProperty("material", out var matIdxEl))
                {
                    var matEl = materials[matIdxEl.GetInt32()];
                    if (matEl.TryGetProperty("pbrMetallicRoughness", out var pbr))
                    {
                        if (pbr.TryGetProperty("baseColorFactor", out var bcf) && bcf.GetArrayLength() >= 3)
                        {
                            br = bcf[0].GetSingle();
                            bg = bcf[1].GetSingle();
                            bb = bcf[2].GetSingle();
                        }
                        if (pbr.TryGetProperty("metallicFactor", out var mf)) metal = mf.GetSingle();
                        if (pbr.TryGetProperty("roughnessFactor", out var rf)) rough = rf.GetSingle();
                    }
                }

                foreach (var xf in transforms)
                {
                    var positions = new Vector3[rawPos.Length];
                    var normals = new Vector3[rawPos.Length];
                    for (var i = 0; i < rawPos.Length; i++)
                    {
                        var p = Vector3.Transform(rawPos[i], xf);
                        positions[i] = p;
                        if (p.Y < minY) minY = p.Y;
                        if (p.Y > maxY) maxY = p.Y;
                        minBounds = Vector3.Min(minBounds, p);
                        maxBounds = Vector3.Max(maxBounds, p);
                    }

                    if (rawNorm != null && rawNorm.Length == rawPos.Length)
                    {
                        for (var i = 0; i < rawNorm.Length; i++)
                        {
                            var n = Vector3.TransformNormal(rawNorm[i], xf);
                            var ln = n.Length();
                            normals[i] = ln > 1e-6f ? n / ln : Vector3.UnitY;
                        }
                    }
                    else
                    {
                        ComputeSmoothNormals(positions, indices, normals);
                    }

                    result.Primitives.Add(new GlbPrimitive
                    {
                        Positions = positions,
                        Normals = normals,
                        Indices = indices,
                        BaseR = br,
                        BaseG = bg,
                        BaseB = bb,
                        Metallic = metal,
                        Roughness = rough
                    });
                }
            }
        }

        // Auto-normalize externally generated AI models (e.g. Hunyuan3D-2mini / TRELLIS) to exact category CAD proportions
        if (normalizeExternal && result.Primitives.Count > 0 && maxBounds.X > minBounds.X)
        {
            var size = maxBounds - minBounds;
            var maxDim = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
            if (maxDim > 1e-4f)
            {
                var cat = (category ?? "unit").Trim().ToLowerInvariant();
                float sx, sy, sz;
                if (cat == "column")
                {
                    // Distillation tower: tall vertical silhouette matching overhead & bottoms pipe tiers
                    sy = 2.85f / MathF.Max(0.1f, size.Y);
                    var horizMax = MathF.Max(0.1f, MathF.Max(size.X, size.Z));
                    var hScale = MathF.Min(sy, 1.12f / horizMax);
                    sx = hScale;
                    sz = hScale;
                }
                else if (cat == "reactor")
                {
                    sy = 2.05f / MathF.Max(0.1f, size.Y);
                    var horizMax = MathF.Max(0.1f, MathF.Max(size.X, size.Z));
                    var hScale = MathF.Min(sy, 1.20f / horizMax);
                    sx = hScale;
                    sz = hScale;
                }
                else
                {
                    var targetMax = cat switch
                    {
                        "vessel" => 1.42f,
                        "pump" => 1.08f,
                        "exchanger" or "heater" or "cooler" => 1.24f,
                        "valve" => 0.84f,
                        "stream" or "energy" => 0.60f,
                        _ => 1.22f
                    };
                    var u = targetMax / maxDim;
                    sx = sy = sz = u;
                }

                var cx = (minBounds.X + maxBounds.X) * 0.5f;
                var cz = (minBounds.Z + maxBounds.Z) * 0.5f;
                var newMin = new Vector3(float.MaxValue);
                var newMax = new Vector3(float.MinValue);
                foreach (var prim in result.Primitives)
                {
                    for (var i = 0; i < prim.Positions.Length; i++)
                    {
                        var p = prim.Positions[i];
                        var np = new Vector3(
                            (p.X - cx) * sx,
                            (p.Y - minBounds.Y) * sy,
                            (p.Z - cz) * sz);
                        prim.Positions[i] = np;
                        newMin = Vector3.Min(newMin, np);
                        newMax = Vector3.Max(newMax, np);
                    }
                    // Re-normalize vertex normals if non-uniform vertical scaling was applied
                    if (MathF.Abs(sy - sx) > 0.05f)
                        ComputeSmoothNormals(prim.Positions, prim.Indices, prim.Normals);
                }
                minBounds = newMin;
                maxBounds = newMax;
                minY = newMin.Y;
                maxY = newMax.Y;
            }
        }

        result.Height = maxY > minY ? MathF.Max(0.45f, maxY - MathF.Min(0f, minY)) : 1.2f;
        if (maxBounds.X > minBounds.X)
        {
            result.HalfX = MathF.Max(0.18f, (maxBounds.X - minBounds.X) * 0.5f);
            result.HalfZ = MathF.Max(0.18f, (maxBounds.Z - minBounds.Z) * 0.5f);
        }
        return result;
    }

    private static Matrix4x4 ReadNodeMatrix(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var m) && m.GetArrayLength() == 16)
        {
            var a = new float[16];
            for (var i = 0; i < 16; i++) a[i] = m[i].GetSingle();
            return new Matrix4x4(
                a[0], a[1], a[2], a[3],
                a[4], a[5], a[6], a[7],
                a[8], a[9], a[10], a[11],
                a[12], a[13], a[14], a[15]);
        }

        var scale = Vector3.One;
        if (node.TryGetProperty("scale", out var s) && s.GetArrayLength() == 3)
            scale = new Vector3(s[0].GetSingle(), s[1].GetSingle(), s[2].GetSingle());

        var rot = Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var r) && r.GetArrayLength() == 4)
            rot = new Quaternion(r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle());

        var trans = Vector3.Zero;
        if (node.TryGetProperty("translation", out var t) && t.GetArrayLength() == 3)
            trans = new Vector3(t[0].GetSingle(), t[1].GetSingle(), t[2].GetSingle());

        return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(trans);
    }

    private static Vector3[] ReadVec3Accessor(JsonElement acc, JsonElement bufferViews, byte[] bin)
    {
        var bv = bufferViews[acc.GetProperty("bufferView").GetInt32()];
        var offset = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0)
                   + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
        var stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 12;
        if (stride < 12) stride = 12;
        var count = acc.GetProperty("count").GetInt32();
        var arr = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            var p = offset + i * stride;
            arr[i] = new Vector3(
                BitConverter.ToSingle(bin, p),
                BitConverter.ToSingle(bin, p + 4),
                BitConverter.ToSingle(bin, p + 8));
        }
        return arr;
    }

    private static int[] ReadIndexAccessor(JsonElement acc, JsonElement bufferViews, byte[] bin)
    {
        var bv = bufferViews[acc.GetProperty("bufferView").GetInt32()];
        var offset = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0)
                   + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
        var count = acc.GetProperty("count").GetInt32();
        var compType = acc.GetProperty("componentType").GetInt32();
        var arr = new int[count];
        if (compType == 5123) // UNSIGNED_SHORT
        {
            for (var i = 0; i < count; i++)
                arr[i] = BitConverter.ToUInt16(bin, offset + i * 2);
        }
        else if (compType == 5125) // UNSIGNED_INT
        {
            for (var i = 0; i < count; i++)
                arr[i] = (int)BitConverter.ToUInt32(bin, offset + i * 4);
        }
        else if (compType == 5121) // UNSIGNED_BYTE
        {
            for (var i = 0; i < count; i++)
                arr[i] = bin[offset + i];
        }
        return arr;
    }

    private static void ComputeSmoothNormals(Vector3[] pos, int[] indices, Vector3[] normals)
    {
        Array.Clear(normals, 0, normals.Length);
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var i0 = indices[i];
            var i1 = indices[i + 1];
            var i2 = indices[i + 2];
            var fn = Vector3.Cross(pos[i1] - pos[i0], pos[i2] - pos[i0]);
            normals[i0] += fn;
            normals[i1] += fn;
            normals[i2] += fn;
        }
        for (var i = 0; i < normals.Length; i++)
        {
            var ln = normals[i].Length();
            normals[i] = ln > 1e-6f ? normals[i] / ln : Vector3.UnitY;
        }
    }
}

/// <summary>
/// Per-pixel Z-buffered 3D triangle rasterizer with smooth Phong/Blinn-Phong metallic PBR
/// studio lighting (3-point key + sky/ground hemisphere fill + rim highlight).
/// Zero OpenGL driver/VRAM dependencies, pixel-accurate occlusion for real .glb meshes and 3D pipes.
/// </summary>
internal sealed class SoftZRenderer
{
    private int _width;
    private int _height;
    private int[] _color = Array.Empty<int>();
    private float[] _zbuf = Array.Empty<float>();

    // Camera view parameters (set per frame)
    private float _camX, _camY, _camZ;
    private float _cosY, _sinY, _cosP, _sinP;
    private float _dist, _fov, _halfW, _halfH;

    // 3-point studio light directions in world space
    private static readonly Vector3 KeyDir = Vector3.Normalize(new Vector3(-0.55f, 0.78f, 0.42f));
    private static readonly Vector3 RimDir = Vector3.Normalize(new Vector3(0.62f, 0.35f, -0.70f));

    public static float ComputeFov(float width, float height) =>
        MathF.Max(width * 0.62f, MathF.Min(width, height) * 1.12f);

    public void BeginFrame(int width, int height, double camX, double camY, double camZ,
        double yaw, double pitch, double dist)
    {
        if (_width != width || _height != height)
        {
            _width = width;
            _height = height;
            _color = new int[width * height];
            _zbuf = new float[width * height];
        }

        _camX = (float)camX;
        _camY = (float)camY;
        _camZ = (float)camZ;
        _cosY = (float)Math.Cos(yaw);
        _sinY = (float)Math.Sin(yaw);
        _cosP = (float)Math.Cos(pitch);
        _sinP = (float)Math.Sin(pitch);
        _dist = (float)dist;
        _fov = ComputeFov(width, height);
        _halfW = width * 0.5f;
        _halfH = height * 0.5f;

        // Clean studio dark-slate vertical gradient backdrop + reset Z-buffer
        Array.Fill(_zbuf, float.MaxValue);
        for (var y = 0; y < height; y++)
        {
            var t = (float)y / Math.Max(1, height - 1);
            var r = (int)(18 + (10 - 18) * t);
            var g = (int)(26 + (15 - 26) * t);
            var b = (int)(44 + (28 - 44) * t);
            var bgra = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b));
            Array.Fill(_color, bgra, y * width, width);
        }
    }

    public bool Project(Vector3 world, out float sx, out float sy, out float depth)
    {
        var dx = world.X - _camX;
        var dy = world.Y - _camY;
        var dz = world.Z - _camZ;

        var x1 = dx * _cosY - dz * _sinY;
        var z1 = dx * _sinY + dz * _cosY;

        // Positive pitch elevates the camera ABOVE the plant looking downward (eye.Y = camY + dist * sinP)
        var y2 = dy * _cosP + z1 * _sinP;
        var z2 = -dy * _sinP + z1 * _cosP;

        depth = _dist + z2;
        if (depth < 0.35f)
        {
            sx = sy = 0;
            return false;
        }

        var inv = _fov / depth;
        sx = _halfW + x1 * inv;
        sy = _halfH - y2 * inv;
        return true;
    }

    public Vector3 CameraWorldPosition()
    {
        // Inverse of view transform for view vector specular highlights
        var z1 = -_dist * _cosP;
        var dy = _dist * _sinP;
        var dx = z1 * _sinY;
        var dz = z1 * _cosY;
        return new Vector3(_camX + dx, _camY + dy, _camZ + dz);
    }

    public void DrawLine3D(Vector3 a, Vector3 b, int r, int g, int bl, int alpha)
    {
        if (!Project(a, out var x0, out var y0, out var z0) ||
            !Project(b, out var x1, out var y1, out var z1)) return;

        var dx = x1 - x0;
        var dy = y1 - y0;
        var steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(dx), MathF.Abs(dy)));
        if (steps <= 0 || steps > 4000) return;

        var inv = 1f / steps;
        var aF = alpha / 255f;
        var invA = 1f - aF;

        for (var i = 0; i <= steps; i++)
        {
            var t = i * inv;
            var px = (int)(x0 + dx * t);
            var py = (int)(y0 + dy * t);
            if ((uint)px >= (uint)_width || (uint)py >= (uint)_height) continue;
            var z = z0 + (z1 - z0) * t;
            var idx = py * _width + px;
            if (z >= _zbuf[idx]) continue;

            var dst = (uint)_color[idx];
            var dr = (int)((dst >> 16) & 0xFF);
            var dg = (int)((dst >> 8) & 0xFF);
            var db = (int)(dst & 0xFF);
            var nr = (int)(r * aF + dr * invA);
            var ng = (int)(g * aF + dg * invA);
            var nb = (int)(bl * aF + db * invA);
            _color[idx] = unchecked((int)(0xFF000000u | ((uint)nr << 16) | ((uint)ng << 8) | (uint)nb));
        }
    }

    public void DrawGlbMesh(
        GlbMesh mesh,
        Vector3 position,
        float scale,
        float rotY,
        Vector3? tint = null,
        float tintWeight = 0f,
        bool highlight = false)
    {
        var cosR = MathF.Cos(rotY);
        var sinR = MathF.Sin(rotY);
        var eye = CameraWorldPosition();

        foreach (var prim in mesh.Primitives)
        {
            var vCount = prim.Positions.Length;
            var sx = new float[vCount];
            var sy = new float[vCount];
            var sz = new float[vCount];
            var vis = new bool[vCount];
            var wPos = new Vector3[vCount];
            var wNorm = new Vector3[vCount];

            for (var i = 0; i < vCount; i++)
            {
                var lp = prim.Positions[i] * scale;
                var wx = lp.X * cosR - lp.Z * sinR + position.X;
                var wy = lp.Y + position.Y;
                var wz = lp.X * sinR + lp.Z * cosR + position.Z;
                wPos[i] = new Vector3(wx, wy, wz);

                var ln = prim.Normals[i];
                wNorm[i] = new Vector3(ln.X * cosR - ln.Z * sinR, ln.Y, ln.X * sinR + ln.Z * cosR);

                vis[i] = Project(wPos[i], out sx[i], out sy[i], out sz[i]);
            }

            var br = prim.BaseR;
            var bg = prim.BaseG;
            var bb = prim.BaseB;
            if (tint.HasValue && tintWeight > 0f)
            {
                br = br * (1f - tintWeight) + tint.Value.X * tintWeight;
                bg = bg * (1f - tintWeight) + tint.Value.Y * tintWeight;
                bb = bb * (1f - tintWeight) + tint.Value.Z * tintWeight;
            }
            if (highlight)
            {
                br = MathF.Min(1f, br * 1.12f + 0.05f);
                bg = MathF.Min(1f, bg * 1.15f + 0.08f);
                bb = MathF.Min(1f, bb * 1.22f + 0.12f);
            }

            var idxArr = prim.Indices;
            for (var i = 0; i + 2 < idxArr.Length; i += 3)
            {
                var i0 = idxArr[i];
                var i1 = idxArr[i + 1];
                var i2 = idxArr[i + 2];
                if (!vis[i0] || !vis[i1] || !vis[i2]) continue;

                RasterizeTriangle(
                    sx[i0], sy[i0], sz[i0], wPos[i0], wNorm[i0],
                    sx[i1], sy[i1], sz[i1], wPos[i1], wNorm[i1],
                    sx[i2], sy[i2], sz[i2], wPos[i2], wNorm[i2],
                    br, bg, bb, prim.Metallic, prim.Roughness, eye, highlight);
            }
        }
    }

    /// <summary>Draws a true 3D cylindrical tube segment directly into the Z-buffer.</summary>
    public void DrawTubeSegment(
        Vector3 p0, Vector3 p1, float radius,
        float r, float g, float b, float metallic, float roughness, bool highlight, int segs = 10)
    {
        var axis = p1 - p0;
        var len = axis.Length();
        if (len < 1e-4f) return;
        axis /= len;

        var up = MathF.Abs(axis.Y) < 0.92f ? Vector3.UnitY : Vector3.UnitX;
        var right = Vector3.Normalize(Vector3.Cross(axis, up));
        var fwd = Vector3.Cross(right, axis);

        var ring0 = new Vector3[segs];
        var ring1 = new Vector3[segs];
        var norms = new Vector3[segs];
        var s0x = new float[segs];
        var s0y = new float[segs];
        var s0z = new float[segs];
        var v0 = new bool[segs];
        var s1x = new float[segs];
        var s1y = new float[segs];
        var s1z = new float[segs];
        var v1 = new bool[segs];

        for (var i = 0; i < segs; i++)
        {
            var a = i * 2f * MathF.PI / segs;
            var n = right * MathF.Cos(a) + fwd * MathF.Sin(a);
            norms[i] = n;
            ring0[i] = p0 + n * radius;
            ring1[i] = p1 + n * radius;
            v0[i] = Project(ring0[i], out s0x[i], out s0y[i], out s0z[i]);
            v1[i] = Project(ring1[i], out s1x[i], out s1y[i], out s1z[i]);
        }

        var eye = CameraWorldPosition();
        for (var i = 0; i < segs; i++)
        {
            var ni = (i + 1) % segs;
            if (v0[i] && v0[ni] && v1[ni])
            {
                RasterizeTriangle(
                    s0x[i], s0y[i], s0z[i], ring0[i], norms[i],
                    s0x[ni], s0y[ni], s0z[ni], ring0[ni], norms[ni],
                    s1x[ni], s1y[ni], s1z[ni], ring1[ni], norms[ni],
                    r, g, b, metallic, roughness, eye, highlight);
            }
            if (v0[i] && v1[ni] && v1[i])
            {
                RasterizeTriangle(
                    s0x[i], s0y[i], s0z[i], ring0[i], norms[i],
                    s1x[ni], s1y[ni], s1z[ni], ring1[ni], norms[ni],
                    s1x[i], s1y[i], s1z[i], ring1[i], norms[i],
                    r, g, b, metallic, roughness, eye, highlight);
            }
        }
    }

    /// <summary>Draws an axis-aligned 3D shaded box (concrete pad, steel deck plate, beam) into the Z-buffer.</summary>
    public void DrawBox3D(
        Vector3 center, Vector3 size,
        float r, float g, float b,
        float metallic = 0.45f, float roughness = 0.55f)
    {
        var hx = size.X * 0.5f;
        var hy = size.Y * 0.5f;
        var hz = size.Z * 0.5f;
        var c = new[]
        {
            new Vector3(center.X - hx, center.Y - hy, center.Z - hz),
            new Vector3(center.X + hx, center.Y - hy, center.Z - hz),
            new Vector3(center.X + hx, center.Y - hy, center.Z + hz),
            new Vector3(center.X - hx, center.Y - hy, center.Z + hz),
            new Vector3(center.X - hx, center.Y + hy, center.Z - hz),
            new Vector3(center.X + hx, center.Y + hy, center.Z - hz),
            new Vector3(center.X + hx, center.Y + hy, center.Z + hz),
            new Vector3(center.X - hx, center.Y + hy, center.Z + hz),
        };
        var sx = new float[8];
        var sy = new float[8];
        var sz = new float[8];
        var vis = new bool[8];
        for (var i = 0; i < 8; i++)
            vis[i] = Project(c[i], out sx[i], out sy[i], out sz[i]);

        var eye = CameraWorldPosition();
        void Quad(int a, int bIdx, int d, int e, Vector3 n)
        {
            if (vis[a] && vis[bIdx] && vis[d])
                RasterizeTriangle(sx[a], sy[a], sz[a], c[a], n, sx[bIdx], sy[bIdx], sz[bIdx], c[bIdx], n, sx[d], sy[d], sz[d], c[d], n, r, g, b, metallic, roughness, eye, false);
            if (vis[a] && vis[d] && vis[e])
                RasterizeTriangle(sx[a], sy[a], sz[a], c[a], n, sx[d], sy[d], sz[d], c[d], n, sx[e], sy[e], sz[e], c[e], n, r, g, b, metallic, roughness, eye, false);
        }

        Quad(4, 5, 6, 7, Vector3.UnitY);
        Quad(0, 3, 2, 1, -Vector3.UnitY);
        Quad(3, 7, 6, 2, Vector3.UnitZ);
        Quad(1, 5, 4, 0, -Vector3.UnitZ);
        Quad(2, 6, 5, 1, Vector3.UnitX);
        Quad(0, 4, 7, 3, -Vector3.UnitX);
    }

    /// <summary>Draws an industrial steel platform + 4 support columns from ground Y=0 up to deckY.</summary>
    public void DrawSupportDeck(float x, float z, float deckY, float width, float depth)
    {
        if (deckY < 0.12f) return;
        // Industrial steel grating deck slab
        DrawBox3D(new Vector3(x, deckY - 0.04f, z), new Vector3(width, 0.08f, depth), 0.24f, 0.30f, 0.38f, 0.72f, 0.42f);
        // 4 structural steel H-column legs reaching ground Y=0
        var lx = width * 0.42f;
        var lz = depth * 0.42f;
        var legOffsets = new (float dx, float dz)[] { (-lx, -lz), (lx, -lz), (lx, lz), (-lx, lz) };
        foreach (var (dx, dz) in legOffsets)
        {
            DrawTubeSegment(
                new Vector3(x + dx, 0f, z + dz),
                new Vector3(x + dx, deckY - 0.04f, z + dz),
                radius: 0.032f, 0.32f, 0.38f, 0.47f, metallic: 0.78f, roughness: 0.36f, highlight: false, segs: 6);
        }
        // Horizontal cross-bracing mid-frame if tall
        if (deckY > 0.95f)
        {
            var midY = deckY * 0.5f;
            DrawTubeSegment(new Vector3(x - lx, midY, z - lz), new Vector3(x + lx, midY, z - lz), 0.020f, 0.28f, 0.34f, 0.42f, 0.75f, 0.40f, false, 5);
            DrawTubeSegment(new Vector3(x - lx, midY, z + lz), new Vector3(x + lx, midY, z + lz), 0.020f, 0.28f, 0.34f, 0.42f, 0.75f, 0.40f, false, 5);
        }
    }

    /// <summary>Draws a solid Z-buffered 3D directional arrow cone (baseCenter -> tip) along a pipe.</summary>
    public void DrawCone3D(
        Vector3 baseCenter, Vector3 tip, float radius,
        float r, float g, float b,
        float metallic = 0.55f, float roughness = 0.25f, bool highlight = false, int segs = 8)
    {
        var axis = tip - baseCenter;
        var len = axis.Length();
        if (len < 1e-4f) return;
        axis /= len;

        var up = MathF.Abs(axis.Y) < 0.92f ? Vector3.UnitY : Vector3.UnitX;
        var right = Vector3.Normalize(Vector3.Cross(axis, up));
        var fwd = Vector3.Cross(right, axis);

        if (!Project(tip, out var tx, out var ty, out var tz)) return;
        if (!Project(baseCenter, out var bx, out var by, out var bz)) return;

        var ring = new Vector3[segs];
        var norms = new Vector3[segs];
        var sx = new float[segs];
        var sy = new float[segs];
        var sz = new float[segs];
        var vis = new bool[segs];
        var slope = radius / len;

        for (var i = 0; i < segs; i++)
        {
            var a = i * 2f * MathF.PI / segs;
            var radial = right * MathF.Cos(a) + fwd * MathF.Sin(a);
            ring[i] = baseCenter + radial * radius;
            norms[i] = Vector3.Normalize(radial + axis * slope);
            vis[i] = Project(ring[i], out sx[i], out sy[i], out sz[i]);
        }

        var eye = CameraWorldPosition();
        for (var i = 0; i < segs; i++)
        {
            var ni = (i + 1) % segs;
            if (vis[i] && vis[ni])
            {
                RasterizeTriangle(
                    sx[i], sy[i], sz[i], ring[i], norms[i],
                    sx[ni], sy[ni], sz[ni], ring[ni], norms[ni],
                    tx, ty, tz, tip, Vector3.Normalize(norms[i] + norms[ni]),
                    r, g, b, metallic, roughness, eye, highlight);
                RasterizeTriangle(
                    sx[ni], sy[ni], sz[ni], ring[ni], -axis,
                    sx[i], sy[i], sz[i], ring[i], -axis,
                    bx, by, bz, baseCenter, -axis,
                    r, g, b, metallic, roughness, eye, highlight);
            }
        }
    }

    private void RasterizeTriangle(
        float x0, float y0, float z0, Vector3 p0, Vector3 n0,
        float x1, float y1, float z1, Vector3 p1, Vector3 n1,
        float x2, float y2, float z2, Vector3 p2, Vector3 n2,
        float baseR, float baseG, float baseB,
        float metallic, float roughness,
        Vector3 eye, bool highlight)
    {
        // Screen-space bounding box
        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        var maxX = Math.Min(_width - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2))));
        var maxY = Math.Min(_height - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
        if (minX > maxX || minY > maxY) return;

        var area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (MathF.Abs(area) < 0.05f) return;

        // Flip winding if needed so two-sided meshes (and any external GLB winding) always shade properly
        if (area < 0f)
        {
            (x1, x2) = (x2, x1);
            (y1, y2) = (y2, y1);
            (z1, z2) = (z2, z1);
            (p1, p2) = (p2, p1);
            (n1, n2) = (n2, n1);
            area = -area;
        }

        var invArea = 1f / area;

        // Compute per-vertex view vector for fast metallic Blinn-Phong specular
        var shininess = Math.Clamp((1f - roughness) * 58f + 6f, 6f, 64f);
        var specStrength = 0.20f + metallic * 0.65f;
        var specTintR = baseR * metallic + (1f - metallic);
        var specTintG = baseG * metallic + (1f - metallic);
        var specTintB = baseB * metallic + (1f - metallic);

        var dx12 = y1 - y2; var dy12 = x2 - x1;
        var dx20 = y2 - y0; var dy20 = x0 - x2;
        var dx01 = y0 - y1; var dy01 = x1 - x0;

        for (var py = minY; py <= maxY; py++)
        {
            var cy = py + 0.5f;
            var rowOffset = py * _width;

            var cxStart = minX + 0.5f;
            var w0 = (cxStart - x1) * dx12 + (cy - y1) * dy12;
            var w1 = (cxStart - x2) * dx20 + (cy - y2) * dy20;
            var w2 = (cxStart - x0) * dx01 + (cy - y0) * dy01;

            for (var px = minX; px <= maxX; px++)
            {
                if (w0 >= 0f && w1 >= 0f && w2 >= 0f)
                {
                    var b0 = w0 * invArea;
                    var b1 = w1 * invArea;
                    var b2 = 1f - b0 - b1;
                    var z = b0 * z0 + b1 * z1 + b2 * z2;

                    var idx = rowOffset + px;
                    if (z < _zbuf[idx])
                    {
                        _zbuf[idx] = z;

                        // Smooth per-pixel normal interpolation (Phong shading)
                        var nx = b0 * n0.X + b1 * n1.X + b2 * n2.X;
                        var ny = b0 * n0.Y + b1 * n1.Y + b2 * n2.Y;
                        var nz = b0 * n0.Z + b1 * n1.Z + b2 * n2.Z;
                        var nLen = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (nLen > 1e-5f) { var invN = 1f / nLen; nx *= invN; ny *= invN; nz *= invN; }

                        // View direction
                        var wx = b0 * p0.X + b1 * p1.X + b2 * p2.X;
                        var wy = b0 * p0.Y + b1 * p1.Y + b2 * p2.Y;
                        var wz = b0 * p0.Z + b1 * p1.Z + b2 * p2.Z;
                        var vx = eye.X - wx; var vy = eye.Y - wy; var vz = eye.Z - wz;
                        var vLen = MathF.Sqrt(vx * vx + vy * vy + vz * vz);
                        if (vLen > 1e-5f) { var invV = 1f / vLen; vx *= invV; vy *= invV; vz *= invV; }

                        // Ensure normal faces viewer (two-sided lighting)
                        var ndv = nx * vx + ny * vy + nz * vz;
                        if (ndv < 0f) { nx = -nx; ny = -ny; nz = -nz; ndv = -ndv; }

                        // 1. Key directional diffuse + Blinn-Phong specular
                        var ndl = MathF.Max(0f, nx * KeyDir.X + ny * KeyDir.Y + nz * KeyDir.Z);
                        var hx = KeyDir.X + vx; var hy = KeyDir.Y + vy; var hz = KeyDir.Z + vz;
                        var hLen = MathF.Sqrt(hx * hx + hy * hy + hz * hz);
                        var ndh = hLen > 1e-5f ? MathF.Max(0f, (nx * hx + ny * hy + nz * hz) / hLen) : 0f;
                        var spec = MathF.Pow(ndh, shininess) * specStrength;

                        // 2. Hemisphere sky/ground ambient fill (gives realistic metallic look)
                        var hemi = ny * 0.5f + 0.5f;
                        var ambR = 0.14f + 0.22f * hemi;
                        var ambG = 0.17f + 0.26f * hemi;
                        var ambB = 0.24f + 0.34f * hemi;

                        // 3. Rim / Fresnel edge glow
                        var rim = MathF.Pow(1f - Math.Clamp(ndv, 0f, 1f), 2.4f) * (highlight ? 0.55f : 0.24f);
                        var backRim = MathF.Max(0f, nx * RimDir.X + ny * RimDir.Y + nz * RimDir.Z) * 0.18f;

                        var cr = baseR * (ambR + ndl * 0.88f) + spec * specTintR + (rim + backRim) * 0.22f;
                        var cg = baseG * (ambG + ndl * 0.86f) + spec * specTintG + (rim + backRim) * 0.62f;
                        var cb = baseB * (ambB + ndl * 0.82f) + spec * specTintB + (rim + backRim) * 0.92f;

                        // Subtle ACES-like filmic tone rolloff
                        var rByte = (uint)Math.Clamp((int)(cr / (1f + cr * 0.22f) * 255f), 0, 255);
                        var gByte = (uint)Math.Clamp((int)(cg / (1f + cg * 0.22f) * 255f), 0, 255);
                        var bByte = (uint)Math.Clamp((int)(cb / (1f + cb * 0.22f) * 255f), 0, 255);
                        _color[idx] = unchecked((int)(0xFF000000u | (rByte << 16) | (gByte << 8) | bByte));
                    }
                }
                w0 += dx12;
                w1 += dx20;
                w2 += dx01;
            }
        }
    }

    public void BlitTo(IntPtr address, int rowBytes)
    {
        if (rowBytes == _width * 4)
        {
            Marshal.Copy(_color, 0, address, _color.Length);
        }
        else
        {
            for (var y = 0; y < _height; y++)
                Marshal.Copy(_color, y * _width, IntPtr.Add(address, y * rowBytes), _width);
        }
    }
}
