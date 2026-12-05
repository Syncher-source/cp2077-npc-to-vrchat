// A small reader for the .glb files WolvenKit exports (glTF 2.0 binary, one buffer): just what those files use.
// It returns raw glTF values; the conversion to Unity's left-handed space is in GltfSpace (below) so every caller
// converts the same way: glTF is right-handed, +Y up; WolvenKit's characters look along -Z. Unity = the same with
// Z negated: +Y up, looking along +Z, the character's left at -X.
using System;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Cp2077
{
    public class Glb
    {
        public JObject Json;
        public byte[] Bin;
        public string Path;

        public static Glb Load(string path)
        {
            byte[] d = File.ReadAllBytes(path);
            if (d.Length < 20 || BitConverter.ToUInt32(d, 0) != 0x46546C67) throw new IOException("not a glb file: " + path);
            var g = new Glb { Path = path };
            int pos = 12;
            while (pos + 8 <= d.Length)
            {
                int len = (int)BitConverter.ToUInt32(d, pos);
                uint type = BitConverter.ToUInt32(d, pos + 4);
                pos += 8;
                if (type == 0x4E4F534A) g.Json = JObject.Parse(Encoding.UTF8.GetString(d, pos, len));        // JSON
                else if (type == 0x004E4942 && g.Bin == null) { g.Bin = new byte[len]; Buffer.BlockCopy(d, pos, g.Bin, 0, len); }  // BIN
                pos += len;
            }
            if (g.Json == null) throw new IOException("glb without a JSON chunk: " + path);
            return g;
        }

        static int Components(string type)
        {
            switch (type)
            {
                case "SCALAR": return 1;
                case "VEC2": return 2;
                case "VEC3": return 3;
                case "VEC4": return 4;
                case "MAT4": return 16;
                default: throw new NotSupportedException("accessor type " + type);
            }
        }

        static int ByteSize(int componentType)
        {
            switch (componentType)
            {
                case 5120: case 5121: return 1;     // byte, unsigned byte
                case 5122: case 5123: return 2;     // short, unsigned short
                case 5125: case 5126: return 4;     // unsigned int, float
                default: throw new NotSupportedException("component type " + componentType);
            }
        }

        // every component of the accessor as a float (normalized integers divided as glTF says)
        public float[] Floats(int accessor, out int comps)
        {
            int count, ct, offset, stride; bool norm;
            Locate(accessor, out count, out comps, out ct, out offset, out stride, out norm);
            var r = new float[count * comps];
            int size = ByteSize(ct);
            for (int i = 0; i < count; i++)
            {
                int p = offset + i * stride;
                for (int c = 0; c < comps; c++, p += size)
                {
                    float v;
                    switch (ct)
                    {
                        case 5126: v = BitConverter.ToSingle(Bin, p); break;
                        case 5121: v = norm ? Bin[p] / 255f : Bin[p]; break;
                        case 5123: { ushort u = BitConverter.ToUInt16(Bin, p); v = norm ? u / 65535f : u; break; }
                        case 5120: { sbyte s = (sbyte)Bin[p]; v = norm ? Mathf.Max(s / 127f, -1f) : s; break; }
                        case 5122: { short s = BitConverter.ToInt16(Bin, p); v = norm ? Mathf.Max(s / 32767f, -1f) : s; break; }
                        case 5125: v = BitConverter.ToUInt32(Bin, p); break;
                        default: throw new NotSupportedException("component type " + ct);
                    }
                    r[i * comps + c] = v;
                }
            }
            return r;
        }

        public int[] Ints(int accessor, out int comps)
        {
            int count, ct, offset, stride; bool norm;
            Locate(accessor, out count, out comps, out ct, out offset, out stride, out norm);
            var r = new int[count * comps];
            int size = ByteSize(ct);
            for (int i = 0; i < count; i++)
            {
                int p = offset + i * stride;
                for (int c = 0; c < comps; c++, p += size)
                {
                    switch (ct)
                    {
                        case 5121: r[i * comps + c] = Bin[p]; break;
                        case 5123: r[i * comps + c] = BitConverter.ToUInt16(Bin, p); break;
                        case 5125: r[i * comps + c] = (int)BitConverter.ToUInt32(Bin, p); break;
                        default: throw new NotSupportedException("integer component type " + ct);
                    }
                }
            }
            return r;
        }

        void Locate(int accessor, out int count, out int comps, out int ct, out int offset, out int stride, out bool norm)
        {
            var a = (JObject)Json["accessors"][accessor];
            if (a["sparse"] != null) throw new NotSupportedException("sparse accessors");
            count = (int)a["count"];
            comps = Components((string)a["type"]);
            ct = (int)a["componentType"];
            norm = a["normalized"] != null && (bool)a["normalized"];
            if (a["bufferView"] == null) throw new NotSupportedException("accessor without a buffer view");
            var v = (JObject)Json["bufferViews"][(int)a["bufferView"]];
            if (v["buffer"] != null && (int)v["buffer"] != 0) throw new NotSupportedException("more than one buffer");
            offset = (v["byteOffset"] != null ? (int)v["byteOffset"] : 0) + (a["byteOffset"] != null ? (int)a["byteOffset"] : 0);
            stride = v["byteStride"] != null ? (int)v["byteStride"] : comps * ByteSize(ct);
        }
    }

    // glTF (right-handed) -> Unity (left-handed): Z negated. A mirror, so triangles change winding and the tangent's
    // handedness sign flips.
    public static class GltfSpace
    {
        public static Vector3 Point(float[] a, int i) { return new Vector3(a[i], a[i + 1], -a[i + 2]); }
        public static Vector4 Tangent(float[] a, int i) { return new Vector4(a[i], a[i + 1], -a[i + 2], -a[i + 3]); }
        public static Vector2 Uv(float[] a, int i) { return new Vector2(a[i], 1f - a[i + 1]); }     // glTF's V runs down

        // glTF matrices are column-major; mirrored: S * M * S with S = diag(1, 1, -1, 1)
        public static Matrix4x4 Matrix(float[] a, int i)
        {
            var m = new Matrix4x4();
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++)
                    m[r, c] = ((r == 2) != (c == 2)) ? -a[i + c * 4 + r] : a[i + c * 4 + r];
            return m;
        }
    }
}
