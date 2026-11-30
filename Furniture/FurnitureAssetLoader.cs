using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace Phoney.Furniture;

internal static class FurnitureAssetLoader
{
    private const uint MagicLmsh = 0x48534D4C; // "LMSH" little-endian

    internal static Mesh LoadMesh(string resourceName, string meshName)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new InvalidOperationException($"Missing embedded mesh resource: {resourceName}");
        }

        using var reader = new BinaryReader(stream);
        uint magic = reader.ReadUInt32();
        if (magic != MagicLmsh)
        {
            throw new InvalidDataException($"Invalid .lmesh header in '{resourceName}': 0x{magic:X8}");
        }

        int vertCount = checked((int)reader.ReadUInt32());
        int idxCount = checked((int)reader.ReadUInt32());

        var vertices = new Vector3[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        var normals = new Vector3[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        var uvs = new Vector2[vertCount];
        for (int i = 0; i < vertCount; i++)
        {
            uvs[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
        }

        var triangles = new int[idxCount];
        for (int i = 0; i < idxCount; i++)
        {
            triangles[i] = reader.ReadInt32();
        }

        var mesh = new Mesh
        {
            name = meshName,
            hideFlags = HideFlags.HideAndDontSave,
            indexFormat = vertCount > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
        };
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();
        mesh.RecalculateTangents();
        return mesh;
    }

    internal static Texture2D LoadTexture(string resourceName, string textureName)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new InvalidOperationException($"Missing embedded texture resource: {resourceName}");
        }

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] bytes = ms.ToArray();

        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true)
        {
            name = textureName,
            hideFlags = HideFlags.HideAndDontSave,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        if (!ImageConversion.LoadImage(tex, bytes, markNonReadable: true))
        {
            throw new InvalidDataException($"Failed to decode PNG texture resource: {resourceName}");
        }
        return tex;
    }
}
