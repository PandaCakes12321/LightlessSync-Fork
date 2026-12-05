using Lumina.Data.Parsing;
using Penumbra.GameData.Files.Models;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.FileFormats
{
    internal static class ModelTriangleReader
    {
        private const int MaxMetadataBytes = 16 * 1024 * 1024;

        internal static bool TryReadFile(Stream stream, out ModelTriangleData? result)
        {
            result = null;
            Span<byte> header = stackalloc byte[(int)MdlFile.FileHeaderSize];
            if (stream.Length < header.Length)
                return false;

            stream.ReadExactly(header);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint stackSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            uint runtimeSize = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            ushort declarations = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
            long declarationBytes = declarations * MdlFile.NumVertices * 8L;
            if (version is not (MdlFile.V5 or MdlFile.V6) || stackSize != declarationBytes
                || runtimeSize is 0 or > MaxMetadataBytes
                || header.Length + declarationBytes + runtimeSize > stream.Length)
                return false;

            // skip vertex declarations and never read the vertex or index buffers
            stream.Position = header.Length + declarationBytes;
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)runtimeSize);
            try
            {
                Span<byte> metadata = buffer.AsSpan(0, (int)runtimeSize);
                stream.ReadExactly(metadata);
                return TryReadRuntime(metadata, out result);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        internal static bool TryReadRuntime(ReadOnlySpan<byte> data, out ModelTriangleData? result)
        {
            result = null;
            if (!MdlRuntimeTables.TryRead(data, out MdlRuntimeTables tables))
                return false;

            ModelHeader header = tables.Header;
            MdlStructs.LodStruct lod = tables.Lod;
            if (lod.MeshIndex + lod.MeshCount > tables.Meshes.Length)
                return false;

            uint validMask = header.AttributeCount == 32 ? uint.MaxValue : (1u << header.AttributeCount) - 1;
            Dictionary<uint, long> triangles = [];
            foreach (MeshStruct mesh in tables.Meshes.Slice(lod.MeshIndex, lod.MeshCount))
            {
                if (mesh.IndexCount % 3 != 0 || mesh.SubMeshIndex + mesh.SubMeshCount > tables.Parts.Length)
                    return false;

                ulong end = (ulong)mesh.StartIndex + mesh.IndexCount;
                if (end > uint.MaxValue)
                    return false;

                ulong previousEnd = mesh.StartIndex;
                long assignedIndices = 0;
                foreach (MdlStructs.SubmeshStruct part in tables.Parts.Slice(mesh.SubMeshIndex, mesh.SubMeshCount))
                {
                    if (part.IndexCount % 3 != 0 || (part.AttributeIndexMask & ~validMask) != 0)
                        return false;

                    if (part.IndexCount == 0)
                        continue;

                    ulong partEnd = (ulong)part.IndexOffset + part.IndexCount;
                    if (part.IndexOffset < previousEnd || partEnd > end)
                        return false;

                    previousEnd = partEnd;
                    assignedIndices += part.IndexCount;
                    AddTriangles(triangles, part.AttributeIndexMask, part.IndexCount / 3);
                }

                AddTriangles(triangles, 0, (mesh.IndexCount - assignedIndices) / 3);
            }

            ImmutableArray<string>.Builder attributes = ImmutableArray.CreateBuilder<string>(tables.AttributeOffsets.Length);
            foreach (uint offset in tables.AttributeOffsets)
            {
                if (!MdlRuntimeTables.TryReadName(tables.Strings, offset, out ReadOnlySpan<byte> name))
                    return false;
                attributes.Add(Encoding.UTF8.GetString(name));
            }

            result = new ModelTriangleData(attributes.MoveToImmutable(), triangles
                .OrderBy(static entry => entry.Key)
                .Select(static entry => new ModelTrianglePart(entry.Key, entry.Value)).ToImmutableArray());
            return true;
        }

        internal static bool TryGetRuntimeMetadataLength(ReadOnlySpan<byte> data, out int metadataLength)
        {
            metadataLength = 0;
            if (!MdlRuntimeTables.TryRead(data, out MdlRuntimeTables tables))
                return false;
            metadataLength = tables.TableLayout.End;
            return true;
        }

        private static void AddTriangles(Dictionary<uint, long> counts, uint mask, long triangles)
        {
            if (triangles > 0)
                counts[mask] = counts.GetValueOrDefault(mask) + triangles;
        }
    }
}
