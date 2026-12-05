using LightlessSync.FileFormats;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files.Models;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.Services.ModelDecimation
{
    internal sealed class MdlPreservedMetadata(
        ReadOnlyMemory<byte> data, int runtimeOffset, MdlRuntimeTables.Layout layout)
    {
        private static readonly UTF8Encoding NameEncoding = new(false, true);

        public static bool TryRead(byte[] source, out MdlFile model, out MdlPreservedMetadata metadata, out string? reason)
            => TryRead(source, true, out model, out metadata, out _, out reason);

        public static bool TryValidate(byte[] source, out string? reason)
            => TryValidate(source, out _, out reason);

        public static bool TryValidate(byte[] source, out MdlValidationRanges ranges, out string? reason)
            => TryRead(source, false, out _, out _, out ranges, out reason);

        private static bool TryRead(byte[] source, bool includeGeometry, out MdlFile model, out MdlPreservedMetadata metadata,
            out MdlValidationRanges ranges, out string? reason)
        {
            model = null!;
            metadata = null!;
            reason = null;
            ranges = new MdlValidationRanges(Math.Min(source.Length, (int)MdlFile.FileHeaderSize), 0, 0);
            try
            {
                metadata = Read(source, includeGeometry, out model, ref ranges);
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or OverflowException or IndexOutOfRangeException)
            {
                model = null!;
                reason = $"Model metadata could not be read: {ex.Message}";
                return false;
            }
        }

        private static MdlPreservedMetadata Read(byte[] source, bool includeGeometry, out MdlFile model, ref MdlValidationRanges ranges)
        {
            if (source.Length < MdlFile.FileHeaderSize)
                throw new InvalidDataException("The model file header is incomplete.");

            uint stackSize = BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(4));
            uint runtimeSize = BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(8));
            ushort declarations = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(12));
            long metadataEnd = MdlFile.FileHeaderSize + (long)stackSize + runtimeSize;
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(source);
            if (version is not (MdlFile.V5 or MdlFile.V6) || source[64] != 1
                || stackSize != declarations * MdlFile.NumVertices * 8L
                || metadataEnd > source.Length || runtimeSize < 8)
                throw new InvalidDataException("The model metadata range is invalid.");

            ranges = ranges with { PrefixLength = (int)metadataEnd };
            int runtimeOffset = checked((int)(MdlFile.FileHeaderSize + stackSize));
            ReadOnlySpan<byte> runtime = source.AsSpan(runtimeOffset, (int)runtimeSize);
            if (!MdlRuntimeTables.TryRead(runtime, out MdlRuntimeTables tables))
                throw new InvalidDataException("The model geometry tables are incomplete.");
            for (int i = 0; i < declarations; ++i)
            {
                bool terminated = false;
                for (int element = 0; element < MdlFile.NumVertices; ++element)
                {
                    if (source[(int)MdlFile.FileHeaderSize + i * (int)MdlFile.NumVertices * 8 + element * 8] == byte.MaxValue)
                    {
                        terminated = true;
                        break;
                    }
                }
                if (!terminated)
                    throw new InvalidDataException("A vertex declaration has no terminator.");
            }

            ReadOnlySpan<byte> strings = tables.Strings;
            ModelHeader header = tables.Header;
            if (header.LodCount != 1 || header.MaterialCount != BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(14)))
                throw new InvalidDataException("The model metadata counts are inconsistent.");
            if (header.NeckMorphCount != 0 || BinaryPrimitives.ReadUInt32LittleEndian(runtime[(tables.TableLayout.ModelHeader + 0x30)..]) != 0)
                throw new InvalidDataException("The model contains unsupported auxiliary deformation.");

            string[] attributes = ReadNames(strings, tables.AttributeOffsets);
            int materials = tables.TableLayout.End + header.TerrainShadowSubmeshCount * Unsafe.SizeOf<MdlStructs.TerrainShadowSubmeshStruct>();
            string[] names = ReadNames(strings, ReadNameOffsets(runtime, materials, header.MaterialCount));
            string[] bones = ReadNames(strings, ReadNameOffsets(runtime, materials + header.MaterialCount * sizeof(uint), header.BoneCount));
            for (int i = 0; i < names.Length; ++i)
            {
                int slash = names[i].LastIndexOf('/');
                if (slash < 0 || slash == names[i].Length - 1)
                    throw new InvalidDataException($"Material {i} has no valid filename.");
            }
            byte[] preserved = source.AsSpan(0, (int)metadataEnd).ToArray();
            model = new MdlFile(preserved);
            if (!model.Valid || model.RemainingData.Length != 0)
                throw new InvalidDataException("The model tables extend beyond the declared runtime data.");
            if (model.Shapes.Length > 0 || model.ShapeMeshes.Length > 0 || model.ShapeValues.Length > 0 || model.NeckMorphs.Length > 0)
                throw new InvalidDataException("The model contains shape or morph data.");
            if (model.EnableEdgeGeometry || model.TerrainShadowMeshes.Length > 0 || model.TerrainShadowSubMeshes.Length > 0)
                throw new InvalidDataException("The model contains unsupported edge or terrain geometry.");
            if (model.VertexDeclarations.Length < model.Meshes.Length)
                throw new InvalidDataException("A mesh has no vertex declaration.");
            if (model.Meshes.Length == 0 || model.Lods[0].MeshCount == 0
                || model.Lods[0].MeshIndex + model.Lods[0].MeshCount > model.Meshes.Length)
                throw new InvalidDataException("The model LOD mesh range is invalid.");
            foreach (MeshStruct mesh in model.Meshes)
            {
                if (mesh.MaterialIndex >= names.Length)
                    throw new InvalidDataException("A mesh references an invalid material index.");
            }
            ReadOnlySpan<byte> geometry = source.AsSpan((int)metadataEnd);
            ValidateGeometry(model, geometry, ref ranges);

            model.Materials = names;
            model.Attributes = attributes;
            model.Bones = bones;
            if (includeGeometry)
                model.RemainingData = geometry.ToArray();
            return new MdlPreservedMetadata(preserved, runtimeOffset, tables.TableLayout);
        }

        public ModelTriangleData? ReadTriangles()
            => ModelTriangleReader.TryReadRuntime(data.Span[runtimeOffset..], out ModelTriangleData? triangles) ? triangles : null;

        public byte[] Write(MdlFile model)
        {
            int headerOffset = runtimeOffset + layout.ModelHeader;
            int subMeshOffset = runtimeOffset + layout.SubMeshes;
            ModelHeader header = MemoryMarshal.Read<ModelHeader>(data.Span[headerOffset..]);
            if (model.LodCount != 1 || model.Meshes.Length != header.MeshCount || model.SubMeshes.Length > ushort.MaxValue)
                throw new InvalidDataException("The assembled geometry does not match the source metadata.");

            int oldSubMeshBytes = header.SubmeshCount * Unsafe.SizeOf<MdlStructs.SubmeshStruct>();
            ReadOnlySpan<byte> subMeshes = MemoryMarshal.AsBytes(model.SubMeshes.AsSpan());
            int metadataLength = checked(data.Length + subMeshes.Length - oldSubMeshBytes);
            byte[] result = new byte[checked(metadataLength + model.RemainingData.Length)];
            Span<byte> metadata = result.AsSpan(0, metadataLength);
            data.Span[..subMeshOffset].CopyTo(metadata);
            subMeshes.CopyTo(metadata[subMeshOffset..]);
            data.Span[(subMeshOffset + oldSubMeshBytes)..].CopyTo(metadata[(subMeshOffset + subMeshes.Length)..]);
            MemoryMarshal.AsBytes(model.Meshes.AsSpan()).CopyTo(metadata[(runtimeOffset + layout.Meshes)..]);
            header.SubmeshCount = (ushort)model.SubMeshes.Length;
            MemoryMarshal.Write(metadata[headerOffset..], in header);
            uint stackSize = BinaryPrimitives.ReadUInt32LittleEndian(metadata[4..]);
            BinaryPrimitives.WriteUInt32LittleEndian(metadata[8..], checked((uint)(metadataLength - MdlFile.FileHeaderSize - stackSize)));
            for (int i = 0; i < 3; ++i)
            {
                MdlStructs.LodStruct lod = model.Lods[i];
                lod.VertexDataOffset = i == 0 ? (uint)metadataLength : 0;
                lod.IndexDataOffset = i == 0 ? checked((uint)metadataLength + model.IndexOffset[0]) : 0;
                MemoryMarshal.Write(metadata[(runtimeOffset + layout.Lods + i * Unsafe.SizeOf<MdlStructs.LodStruct>())..], in lod);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[(16 + i * 4)..], lod.VertexDataOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[(28 + i * 4)..], lod.IndexDataOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[(40 + i * 4)..], model.VertexBufferSize[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[(52 + i * 4)..], model.IndexBufferSize[i]);
            }
            model.RemainingData.CopyTo(result, metadataLength);
            return result;
        }

        private static ReadOnlySpan<uint> ReadNameOffsets(ReadOnlySpan<byte> runtime, int offset, int count)
        {
            if (offset > runtime.Length || count > (runtime.Length - offset) / sizeof(uint))
                throw new InvalidDataException("The model name table is incomplete.");
            return MemoryMarshal.Cast<byte, uint>(runtime.Slice(offset, count * sizeof(uint)));
        }

        private static string[] ReadNames(ReadOnlySpan<byte> strings, ReadOnlySpan<uint> offsets)
        {
            string[] names = new string[offsets.Length];
            Dictionary<uint, string> decoded = [];
            for (int i = 0; i < names.Length; ++i)
            {
                uint offset = offsets[i];
                if (!decoded.TryGetValue(offset, out string? name))
                {
                    name = NameEncoding.GetString(ReadName(strings, offset));
                    decoded.Add(offset, name);
                }
                names[i] = name;
            }
            return names;
        }

        private static void ValidateGeometry(MdlFile model, ReadOnlySpan<byte> geometry, ref MdlValidationRanges ranges)
        {
            long vertexBytes = model.VertexBufferSize[0];
            long indexBytes = model.IndexBufferSize[0];
            MdlStructs.LodStruct lod = model.Lods[0];
            if (lod.VertexDataOffset != model.VertexOffset[0] || lod.IndexDataOffset != model.IndexOffset[0]
                || lod.VertexBufferSize != vertexBytes || lod.IndexBufferSize != indexBytes)
                throw new InvalidDataException("The model LOD buffers do not match the file header.");

            if (model.VertexOffset[0] + vertexBytes > geometry.Length
                || model.IndexOffset[0] + indexBytes > geometry.Length)
                throw new InvalidDataException("The model buffer range is outside the file.");

            ranges = ranges with { IndexOffset = checked(ranges.PrefixLength + (int)model.IndexOffset[0]), IndexLength = (int)indexBytes };
            foreach (MeshStruct mesh in model.Meshes)
            {
                if (mesh.VertexStreamCount > 3 || mesh.VertexCount != 0 && mesh.VertexStreamCount == 0)
                    throw new InvalidDataException("A mesh vertex stream count is invalid.");
                for (int stream = 0; stream < 3; ++stream)
                {
                    int stride = mesh.VertexBufferStride(stream);
                    if (stride != 0 && mesh.VertexBufferOffset(stream) + (long)stride * mesh.VertexCount > vertexBytes)
                        throw new InvalidDataException("A mesh vertex stream is outside its declared buffer.");
                }

                long indexEnd = (long)mesh.StartIndex + mesh.IndexCount;
                if (indexEnd * sizeof(ushort) > indexBytes || mesh.IndexCount % 3 != 0
                    || mesh.SubMeshIndex + mesh.SubMeshCount > model.SubMeshes.Length)
                    throw new InvalidDataException("A mesh index or submesh range is invalid.");

                ReadOnlySpan<byte> indices = geometry.Slice(
                    checked((int)(model.IndexOffset[0] + (long)mesh.StartIndex * sizeof(ushort))),
                    checked((int)((long)mesh.IndexCount * sizeof(ushort))));
                for (int offset = 0; offset < indices.Length; offset += sizeof(ushort))
                {
                    if (BinaryPrimitives.ReadUInt16LittleEndian(indices[offset..]) >= mesh.VertexCount)
                        throw new InvalidDataException("A mesh index references a missing vertex.");
                }

                long previousEnd = mesh.StartIndex;
                uint validAttributes = model.Attributes.Length == 32 ? uint.MaxValue : (1u << model.Attributes.Length) - 1;
                foreach (MdlStructs.SubmeshStruct part in model.SubMeshes.AsSpan(mesh.SubMeshIndex, mesh.SubMeshCount))
                {
                    if (part.IndexOffset < mesh.StartIndex || (long)part.IndexOffset + part.IndexCount > indexEnd
                        || part.IndexCount % 3 != 0 || (part.AttributeIndexMask & ~validAttributes) != 0
                        || part.IndexCount != 0 && part.IndexOffset < previousEnd)
                        throw new InvalidDataException("A submesh index range or attribute mask is invalid.");
                    if (part.IndexCount != 0)
                        previousEnd = (long)part.IndexOffset + part.IndexCount;
                }
            }
        }

        private static ReadOnlySpan<byte> ReadName(ReadOnlySpan<byte> strings, uint offset)
        {
            if (!MdlRuntimeTables.TryReadName(strings, offset, out ReadOnlySpan<byte> name))
                throw new InvalidDataException("A model name points outside the terminated string region.");
            return name;
        }
    }

    internal readonly record struct MdlValidationRanges(int PrefixLength, int IndexOffset, int IndexLength);
}
