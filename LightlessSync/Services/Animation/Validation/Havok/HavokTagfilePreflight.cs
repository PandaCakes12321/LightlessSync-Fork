using System.Buffers.Binary;
using System.Text;

namespace LightlessSync.Services.Animation;

internal sealed partial class HavokTagfilePreflight(ReadOnlyMemory<byte> data)
{
    private static ReadOnlySpan<byte> Magic => [0x1e, 0x0d, 0xb0, 0xca, 0xce, 0xfa, 0x11, 0xd0];

    private AnimationRejectionKind _failureKind;
    private sealed record Field(string Name, int Type, int Tuple = 0, string Class = "");
    private sealed record Schema(string Name, int Version, Field[] Fields, string Parent = "");
    private sealed record Reference(int Id);
    private sealed record Sequence(int Count, object?[]? Values, long[]? Integers = null, int DataOffset = -1, int CountOffset = -1,
        int ElementBytes = 1, int CountEndOffset = -1, int EndOffset = -1);
    private sealed record Node(string Class, Dictionary<string, object?> Fields);
    private enum SchemaShape { Unresearched, ParentMismatch, VersionMismatch, FieldMismatch, Current, LegacyBinding, LegacyIgnoredFields, LegacyDeclaration }
    private enum ReferenceShape { Compatible, Incompatible, Unresearched }
    private readonly List<string> _strings = ["", ""];
    private readonly List<Schema> _schemas = [new("void", 0, [])];
    private readonly Dictionary<string, int> _classes = new(StringComparer.Ordinal);
    private readonly List<Node?> _objects = [null];
    private int _at;
    private int _work;
    private long _remainingDecodedValues = AnimationGuardPolicy.MaximumCodecWork;
    private int _depth;

    internal static AnimationRejection? Validate(ReadOnlyMemory<byte> bytes)
        => Inspect(bytes, false, out _);

    internal static AnimationRejection? Prepare(ReadOnlyMemory<byte> bytes, out byte[]? repaired, int maximumBindingIndex = -1)
        => Inspect(bytes, true, out repaired, maximumBindingIndex);

    private static AnimationRejection? Inspect(ReadOnlyMemory<byte> bytes, bool allowRepair, out byte[]? repaired, int maximumBindingIndex = -1)
    {
        repaired = null;

        if (bytes.Length > AnimationGuardPolicy.MaximumPapBytes)
            return new(AnimationRejectionKind.LimitExceeded, "Havok payload exceeds the validation byte budget");

        if (bytes.Length < 8)
            return new(AnimationRejectionKind.Malformed, "Havok payload is truncated");

        if (!bytes.Span[..8].SequenceEqual(Magic))
            return new(AnimationRejectionKind.Unsupported, "Only binary Havok tagfiles have construction checks");

        HavokTagfilePreflight reader = new(bytes);
        try
        {
            reader.Read();
            List<HavokArrayTailRepair.Edit> edits = [];
            AnimationRejection? rejection = reader.CheckConstruction(allowRepair, edits);
            rejection ??= reader.CheckBindingIndex(maximumBindingIndex);

            if (rejection != null)
                return rejection;

            foreach (Node? node in reader._objects)
            {
                if (node?.Class is not "hkaSplineCompressedAnimation")
                    continue;

                rejection = reader.CheckSpline(node, out int padding);

                if (rejection != null)
                    return rejection;

                if (padding == 0)
                    continue;

                if (!allowRepair)
                    return new(AnimationRejectionKind.Malformed, "Spline rotation data needs readable tail padding");

                Sequence payload = (Sequence)node.Fields["data"]!;
                edits.Add(new(payload.CountOffset, payload.CountEndOffset, payload.EndOffset, payload.Count, padding));
            }

            if (edits.Count == 0)
                return null;

            edits.Sort(static (left, right) => left.CountOffset.CompareTo(right.CountOffset));
            rejection = HavokArrayTailRepair.Apply(bytes.Span, edits, out byte[]? candidate);

            if (rejection != null)
                return rejection;

            rejection = Inspect(candidate!, false, out _, maximumBindingIndex);

            if (rejection == null)
                repaired = candidate;

            return rejection;
        }
        catch (InvalidDataException exception)
        {
            return new(reader._failureKind, exception.Message);
        }
    }

    private AnimationRejection? CheckBindingIndex(int maximum)
    {
        if (maximum < 0) return null;

        if (_objects[1]!.Fields.GetValueOrDefault("namedVariants") is Sequence { Values: not null } variants)
        {
            foreach (object? value in variants.Values)
            {
                Node variant = (Node)value!;
                Node? target = variant.Fields.GetValueOrDefault("variant") is Reference reference ? _objects[reference.Id] : null;
                string name = target?.Class ?? variant.Fields.GetValueOrDefault("className") as string ?? "";
                ReadOnlySpan<char> nativeName = name.AsSpan();
                int terminator = nativeName.IndexOf('\0');

                if (terminator >= 0) nativeName = nativeName[..terminator];

                if (!nativeName.SequenceEqual("hkaAnimationContainer")) continue;

                Sequence? bindings = target?.Fields.GetValueOrDefault("bindings") as Sequence;
                int count = bindings?.Count ?? 0;

                if (maximum >= count)
                    return new(AnimationRejectionKind.Malformed, $"PAP binding index {maximum} exceeds the selected container's {count} slots");
                int animationCount = (target?.Fields.GetValueOrDefault("animations") as Sequence)?.Count ?? 0;

                if (maximum >= animationCount)
                    return new(AnimationRejectionKind.Malformed, $"PAP binding index {maximum} exceeds the selected container's {animationCount} animation slots");

                return null;
            }
        }
        return new(AnimationRejectionKind.Malformed, "PAP binding lookup has no selected animation container");
    }

    private AnimationRejection? CheckSpline(Node animation, out int padding)
    {
        padding = 0;
        int frames = Integer("numFrames"), blocks = Integer("numBlocks"), perBlock = Integer("maxFramesPerBlock");
        int tracks = Integer("numberOfTransformTracks"), floats = Integer("numberOfFloatTracks"), mask = Integer("maskAndQuantizationSize");

        if (frames < 2 || perBlock <= 1 || blocks <= 0 || tracks < 0 || floats < 0 || mask < 0 || mask < (long)tracks * 4 + floats)

            return new(AnimationRejectionKind.Malformed, "Spline frame, track or mask counts cannot fit native sampling");
        if (floats != 0)
            return new(AnimationRejectionKind.Unsupported, "Spline float tracks do not have payload validation");

        Sequence payload = Array("data"), offsets = Array("blockOffsets"), floatOffsets = Array("floatBlockOffsets");

        if (offsets.Count < blocks || floatOffsets.Count < blocks || offsets.Integers == null || floatOffsets.Integers == null)
            return new(AnimationRejectionKind.Malformed, "Spline block offset table is too short");

        for (int i = 0; i < blocks; ++i)
        {
            long start = offsets.Integers[i];
            long end = i + 1 < blocks ? offsets.Integers[i + 1] : payload.Count;
            if (start < 0 || end < start || end > payload.Count || mask > end - start
                || floatOffsets.Integers[i] < 0 || floatOffsets.Integers[i] > end - start)
                return new(AnimationRejectionKind.Malformed, "Spline block or float offsets leave their payload");
        }

        int maximumSampleFrame = animation.Fields.GetValueOrDefault("duration") is float animationDuration && animationDuration > 0
            ? frames - 1 : 0;
        SplinePayloadValidator.Result result = SplinePayloadValidator.Inspect(
            payload.Count == 0 ? [] : data.Span.Slice(payload.DataOffset, payload.Count),
            offsets.Integers, floatOffsets.Integers, blocks, tracks, mask,
            animation.Fields.GetValueOrDefault("frameDuration") is float duration ? duration : 0, maximumSampleFrame, perBlock - 1,
            (int)Math.Min(2_000_000, _remainingDecodedValues));
        _remainingDecodedValues -= result.WorkUsed;
        padding = result.RequiredTailPadding;
        return result.Reason == null ? null : new(result.Kind, result.Reason);

        int Integer(string name) => animation.Fields.GetValueOrDefault(name) is long value ? unchecked((int)value) : 0;
        Sequence Array(string name) => animation.Fields.GetValueOrDefault(name) as Sequence ?? new(0, null);
    }

    private AnimationRejection? CheckConstruction(bool allowRepair, List<HavokArrayTailRepair.Edit> edits)
    {
        foreach (Schema schema in _schemas.Skip(1))
        {
            int parent = schema.Parent is "void" ? 0 : _classes[schema.Parent];
            SchemaShape shape = NativeSchemaShapes.ContainsKey(schema.Name)
                ? CheckNativeSchemaShape(schema, _schemas[parent].Fields.Length)
                : CheckUnusedSchemaShape(schema, _schemas[parent].Fields.Length);

            if (shape is not (SchemaShape.Current or SchemaShape.LegacyBinding or SchemaShape.LegacyIgnoredFields or SchemaShape.LegacyDeclaration))
                return new(AnimationRejectionKind.Unsupported, $"Havok schema {schema.Name} does not match its supported native layout ({shape})");
        }
        AnimationRejection? referenceRejection = CheckNativeReferences();

        if (referenceRejection != null)
            return referenceRejection;

        foreach (Node? node in _objects)
        {
            if (node == null)
                continue;

            if (node.Class is "hkaDefaultAnimatedReferenceFrame")
            {
                Sequence? samples = node.Fields.GetValueOrDefault("referenceFrameSamples") as Sequence;
                float duration = node.Fields.GetValueOrDefault("duration") is float storedDuration ? storedDuration : 0;
                AnimationRejection? rejection = ReferenceFrameSamplingBounds.Validate(samples?.Count ?? 0, duration);

                if (rejection == null && duration > 0)
                    rejection = ReferenceFrameSamplingBounds.ValidateSamples(
                        data.Span.Slice(samples!.DataOffset, samples.Count * samples.ElementBytes), samples.ElementBytes);

                if (rejection != null) return rejection;
            }

            if (node.Class is "hkBaseObject" or "hkReferencedObject" or "hkResourceBase" or "hkResourceContainer"
                or "hkResourceHandle" or "hkaAnimation" or "hkaAnimatedReferenceFrame")
                return new(AnimationRejectionKind.Unsupported, $"Havok base class {node.Class} is not supported as a concrete object");

            int expected = node.Class switch
            {
                "hkaInterleavedUncompressedAnimation" => 1,
                "hkaSplineCompressedAnimation" => 3,
                "hkaQuantizedAnimation" => 4,
                "hkaPredictiveCompressedAnimation" => 5,
                _ => 0,
            };

            if (expected == 0)
                continue;

            int type = node.Fields.GetValueOrDefault("type") is long value ? unchecked((int)value) : 0;

            if (type != expected)
                return new(AnimationRejectionKind.Malformed, "Serialized animation type does not match its native class");

            if (node.Class is "hkaInterleavedUncompressedAnimation")
            {
                int tracks = node.Fields.GetValueOrDefault("numberOfTransformTracks") is long transforms ? unchecked((int)transforms) : 0;
                int floatTracks = node.Fields.GetValueOrDefault("numberOfFloatTracks") is long floats ? unchecked((int)floats) : 0;
                Sequence transformData = node.Fields.GetValueOrDefault("transforms") as Sequence ?? new(0, null);
                Sequence floatData = node.Fields.GetValueOrDefault("floats") as Sequence ?? new(0, null);
                AnimationRejection? values = InterleavedPayloadValidator.Validate(
                    transformData.Count == 0 ? [] : data.Span.Slice(transformData.DataOffset, transformData.Count * 48), tracks,
                    floatData.Count == 0 ? [] : data.Span.Slice(floatData.DataOffset, floatData.Count * 4), floatTracks);

                if (values != null) return values;
            }

            if (node.Class is "hkaSplineCompressedAnimation" or "hkaQuantizedAnimation"
                && node.Fields.GetValueOrDefault("endian") is long endian && unchecked((uint)endian) != 0)
                return new(AnimationRejectionKind.Unsupported, "Havok endian conversion is not supported by construction checks");

            if (node.Class is "hkaPredictiveCompressedAnimation")
            {
                long[] offsets = (node.Fields.GetValueOrDefault("intArrayOffsets") as Sequence)?.Integers ?? [];
                int count = (node.Fields.GetValueOrDefault("intData") as Sequence)?.Count ?? 0;
                int start = offsets.Length > 0 ? unchecked((int)offsets[0]) : 0;
                int end = offsets.Length > 1 ? unchecked((int)offsets[1]) : 0;

                if (start < 0 || end < start || end > count || ((end - start) & 1) != 0)
                    return new(AnimationRejectionKind.Malformed, "Predictive constructor frame pairs leave the integer array");

                Sequence compressed = node.Fields.GetValueOrDefault("compressedData") as Sequence ?? new(0, null);
                Sequence floats = node.Fields.GetValueOrDefault("floatData") as Sequence ?? new(0, null);
                PredictivePayloadValidator.Result result = PredictivePayloadValidator.Inspect(
                    Integer("numFrames"), compressed.Count == 0 ? [] : data.Span.Slice(compressed.DataOffset, compressed.Count),
                    (node.Fields.GetValueOrDefault("intData") as Sequence)?.Integers ?? [],
                    offsets.Length == 0 ? new long[9] : offsets,
                    Integer("numBones"), floats.Count == 0 ? [] : data.Span.Slice(floats.DataOffset, floats.Count * 4),
                    (node.Fields.GetValueOrDefault("floatArrayOffsets") as Sequence)?.Integers ?? new long[3],
                    Integer("numFloatSlots"), Integer("firstFloatBlockScaleAndOffsetIndex"), ref _remainingDecodedValues);

                if (result.RequiredIntegerPadding > 0 && allowRepair)
                {
                    Sequence integers = (Sequence)node.Fields["intData"]!;
                    edits.Add(new(integers.CountOffset, integers.CountEndOffset, integers.EndOffset,
                        integers.Count, result.RequiredIntegerPadding));
                }
                else if (result.Rejection != null) return result.Rejection;

                int Integer(string name) => node.Fields.GetValueOrDefault(name) is long number ? unchecked((int)number) : 0;
            }
            if (node.Class is "hkaQuantizedAnimation")
            {
                Sequence payload = node.Fields.GetValueOrDefault("data") as Sequence ?? new(0, null);
                AnimationRejection? rejection = QuantizedPayloadValidator.Validate(
                    payload.Count == 0 ? [] : data.Span.Slice(payload.DataOffset, payload.Count), ref _remainingDecodedValues);

                if (rejection != null) return rejection;
            }
        }
        return null;
    }

    private void Read()
    {
        Take(8);
        if (Number() != 1) throw Bad("Missing file info");

        int version = Count(5);

        if (version is not (3 or 4 or 5)) throw Bad("Unsupported tagfile version", AnimationRejectionKind.Unsupported);

        string versionName = version >= 4 ? Text() : "unspecified";

        if (version >= 4 && versionName is not ("hk_2014.1.0-r1" or "hk_2014.2.5-r1")) throw Bad("Unsupported Havok version", AnimationRejectionKind.Unsupported);

        if (version == 5)
        {
            Take(2);
            int predicates = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            if (predicates > 256) throw Bad("Predicate budget exceeded", AnimationRejectionKind.LimitExceeded);
            Take(predicates * 2);
        }

        bool dataStarted = false;
        while (true)
        {
            int tag = Count(7);

            if (tag == 7) break;

            if (tag == 2 && !dataStarted) ReadSchema();

            else if (tag == 4)
            {
                dataStarted = true;

                if (_objects.Count >= 32768) throw Bad("Object budget exceeded", AnimationRejectionKind.LimitExceeded);

                _objects.Add(ReadNode(Count(_schemas.Count - 1)));
            }
            else throw Bad($"Unsupported stream tag {tag}");
        }
        int trailingBytes = data.Length - _at;

        if (Take(trailingBytes).ContainsAnyExcept((byte)0))
            throw Bad("Unexpected trailing bytes");

        foreach (Node? node in _objects.Skip(1)) CheckReferences(node!);

        if (_objects.Count < 2 || _objects[1]?.Class is not "hkRootLevelContainer") throw Bad("Missing root container");
    }

    private static readonly Dictionary<string, (int Version, string Parent, Field[] Fields)> NativeSchemaShapes = new(StringComparer.Ordinal)
    {
        ["hkBaseObject"] = (0, "void", []),
        ["hkReferencedObject"] = (0, "hkBaseObject", [new("memSizeAndRefCount", 0)]),
        ["hkResourceBase"] = (0, "hkReferencedObject", []),
        ["hkResourceContainer"] = (0, "hkResourceBase", []),
        ["hkMemoryResourceContainer"] = (1, "hkResourceContainer", [new("name", 10), new("parent", 0),
            new("resourceHandles", 24, Class: "hkMemoryResourceHandle"), new("children", 24, Class: "hkMemoryResourceContainer")]),
        ["hkResourceHandle"] = (0, "hkResourceBase", []),
        ["hkMemoryResourceHandle"] = (3, "hkResourceHandle", [new("variant", 8, Class: "hkReferencedObject"),
            new("name", 10), new("references", 25, Class: "hkMemoryResourceHandleExternalLink")]),
        ["hkMemoryResourceHandleExternalLink"] = (1, "void", [new("memberName", 10), new("externalId", 10)]),
        ["hkRootLevelContainer"] = (0, "void", [new("namedVariants", 25, Class: "hkRootLevelContainerNamedVariant")]),
        ["hkRootLevelContainerNamedVariant"] = (1, "void", [new("name", 10), new("className", 10),
            new("variant", 8, Class: "hkReferencedObject")]),
        ["hkxEnvironment"] = (1, "hkReferencedObject", [new("variables", 25, Class: "hkxEnvironmentVariable")]),
        ["hkxEnvironmentVariable"] = (0, "void", [new("name", 10), new("value", 10)]),
        ["hkaAnimationContainer"] = (1, "hkReferencedObject", [new("skeletons", 24, Class: "hkaSkeleton"),
            new("animations", 24, Class: "hkaAnimation"), new("bindings", 24, Class: "hkaAnimationBinding"),
            new("attachments", 24, Class: "hkaBoneAttachment"), new("skins", 24, Class: "hkaMeshBinding")]),
        ["hkaAnnotationTrack"] = (0, "void", [new("trackName", 10), new("annotations", 25, Class: "hkaAnnotationTrackAnnotation")]),
        ["hkaAnnotationTrackAnnotation"] = (0, "void", [new("time", 3), new("text", 10)]),
        ["hkaAnimatedReferenceFrame"] = (0, "hkReferencedObject", [new("frameType", 0)]),
        ["hkaDefaultAnimatedReferenceFrame"] = (0, "hkaAnimatedReferenceFrame", [new("up", 4), new("forward", 4),
            new("duration", 3), new("referenceFrameSamples", 20)]),
        ["hkaAnimation"] = (3, "hkReferencedObject", [new("type", 2), new("duration", 3),
            new("numberOfTransformTracks", 2), new("numberOfFloatTracks", 2),
            new("extractedMotion", 8, Class: "hkaAnimatedReferenceFrame"), new("annotationTracks", 25, Class: "hkaAnnotationTrack")]),
        ["hkaAnimationBinding"] = (3, "hkReferencedObject", [new("originalSkeletonName", 10),
            new("animation", 8, Class: "hkaAnimation"), new("transformTrackToBoneIndices", 18),
            new("floatTrackToFloatSlotIndices", 18), new("partitionIndices", 18), new("blendHint", 2)]),
        ["hkaInterleavedUncompressedAnimation"] = (0, "hkaAnimation", [new("transforms", 22), new("floats", 19)]),
        ["hkaQuantizedAnimation"] = (0, "hkaAnimation", [new("data", 17), new("endian", 2), new("skeleton", 0)]),
        ["hkaSplineCompressedAnimation"] = (0, "hkaAnimation", [new("numFrames", 2), new("numBlocks", 2),
            new("maxFramesPerBlock", 2), new("maskAndQuantizationSize", 2), new("blockDuration", 3),
            new("blockInverseDuration", 3), new("frameDuration", 3), new("blockOffsets", 18),
            new("floatBlockOffsets", 18), new("transformOffsets", 18), new("floatOffsets", 18),
            new("data", 17), new("endian", 2)]),
        ["hkaPredictiveCompressedAnimation"] = (1, "hkaAnimation", [new("compressedData", 17), new("intData", 18),
            new("intArrayOffsets", 34, 9), new("floatData", 19), new("floatArrayOffsets", 34, 3), new("numBones", 2),
            new("numFloatSlots", 2), new("numFrames", 2), new("firstFloatBlockScaleAndOffsetIndex", 2),
            new("skeleton", 0), new("maxCompressedBytesPerFrame", 0)]),
    };

    private static SchemaShape CheckNativeSchemaShape(Schema schema, int inheritedFields)
    {
        if (!NativeSchemaShapes.TryGetValue(schema.Name, out var expected)) return SchemaShape.Unresearched;

        if (!string.Equals(schema.Parent, expected.Parent, StringComparison.Ordinal)) return SchemaShape.ParentMismatch;

        bool oldBinding = schema.Name is "hkaAnimationBinding" && schema.Version is 1 or 2;

        if (schema.Version != expected.Version && !oldBinding) return SchemaShape.VersionMismatch;

        Field[] fields = oldBinding ? expected.Fields.Where(f => f.Name is not "partitionIndices").ToArray() : expected.Fields;

        if (oldBinding && schema.Version == 2) fields = [.. fields, new("segmentName", 10)];

        if (inheritedFields < 0 || inheritedFields > schema.Fields.Length)
            return SchemaShape.FieldMismatch;

        ReadOnlySpan<Field> declared = schema.Fields.AsSpan(inheritedFields);

        if (schema.Name is "hkReferencedObject" && SameFields(declared, [new("memSizeAndFlags", 0), new("referenceCount", 0)]))
            return SchemaShape.LegacyIgnoredFields;

        if (schema.Name is "hkaAnimatedReferenceFrame" && declared.IsEmpty)
            return SchemaShape.LegacyIgnoredFields;

        if (!SameFields(declared, fields)) return SchemaShape.FieldMismatch;

        return oldBinding ? SchemaShape.LegacyBinding : SchemaShape.Current;

    }

    private static bool SameFields(ReadOnlySpan<Field> actual, ReadOnlySpan<Field> expected)
    {
        if (actual.Length != expected.Length) return false;

        foreach (Field field in expected)
            if (!actual.Contains(field)) return false;

        return true;
    }

    private bool HasResearchedSchemaShape(string name)
    {
        if (!NativeSchemaShapes.ContainsKey(name)) return false;

        while (NativeSchemaShapes.ContainsKey(name))
        {
            if (!_classes.TryGetValue(name, out int index)) return false;

            Schema schema = _schemas[index];
            int parent = 0;

            if (schema.Parent is not "void" && !_classes.TryGetValue(schema.Parent, out parent)) return false;

            if (CheckNativeSchemaShape(schema, _schemas[parent].Fields.Length)
                is not (SchemaShape.Current or SchemaShape.LegacyBinding or SchemaShape.LegacyIgnoredFields)) return false;

            name = schema.Parent;
        }
        return name is "void";
    }

    private AnimationRejection? CheckNativeReferences()
    {
        for (int i = 1; i < _objects.Count; ++i)
        {
            AnimationRejection? rejection = Inspect(_objects[i]!, i);

            if (rejection != null)
                return rejection;
        }
        return null;

        AnimationRejection? Inspect(Node source, int objectIndex)
        {
            if (!HasResearchedSchemaShape(source.Class))
                return new(AnimationRejectionKind.Unsupported, $"Havok object {objectIndex} uses unsupported schema {source.Class}");

            foreach (Field field in _schemas[_classes[source.Class]].Fields)
            {
                if ((field.Type & 15) is not (8 or 9) || !source.Fields.TryGetValue(field.Name, out object? value))
                    continue;

                if (value is Sequence { Values: not null } array)
                {
                    foreach (object? item in array.Values)
                    {
                        AnimationRejection? rejection = Check(item, source.Class, field, objectIndex);

                        if (rejection != null)
                            return rejection;
                    }
                }
                else if (Check(value, source.Class, field, objectIndex) is { } rejection)
                    return rejection;
            }
            return null;
        }

        AnimationRejection? Check(object? value, string sourceClass, Field field, int objectIndex)
        {
            Node? target = value switch { Reference reference => _objects[reference.Id], Node nested => nested, _ => null };

            if (target == null)
                return sourceClass is "hkMemoryResourceContainer" && field.Name is "children"
                    ? new(AnimationRejectionKind.Malformed, $"Havok object {objectIndex} has a null resource child")
                    : null;

            ReferenceShape status = CheckNativeReferenceType(target.Class, field.Class);

            if (status != ReferenceShape.Compatible)
                return new(status == ReferenceShape.Unresearched ? AnimationRejectionKind.Unsupported : AnimationRejectionKind.Malformed,
                    $"Havok object {objectIndex} {field.Name}: expected {field.Class}, found {target.Class}");

            return value is Node ? Inspect(target, objectIndex) : null;
        }
    }

    private static ReferenceShape CheckNativeReferenceType(string actual, string expected)
    {
        while (actual is not "void")
        {
            if (string.Equals(actual, expected, StringComparison.Ordinal)) return ReferenceShape.Compatible;

            if (!NativeSchemaShapes.TryGetValue(actual, out var schema)) return ReferenceShape.Unresearched;

            actual = schema.Parent;
        }
        return ReferenceShape.Incompatible;
    }

    private void ReadSchema()
    {
        if (_schemas.Count >= 512) throw Bad("Schema budget exceeded", AnimationRejectionKind.LimitExceeded);

        string name = Text();
        int version = Count(65535), parent = Count(_schemas.Count - 1), count = Count(256);
        List<Field> fields = [.. _schemas[parent].Fields];

        for (int i = 0; i < count; ++i)
        {
            string fieldName = Text();
            int type = Count(63);

            if ((type & 48) == 48 || (type & 15) > 10) throw Bad("Unsupported field type", AnimationRejectionKind.Unsupported);

            int tuple = (type & 32) != 0 ? Count(32768) : 0;
            string target = (type & 15) is 8 or 9 ? Text() : "";

            if (fields.Any(f => string.Equals(f.Name, fieldName, StringComparison.Ordinal))) throw Bad("Duplicate inherited field");

            fields.Add(new(fieldName, type, tuple, target));
        }

        if (fields.Count > 256 || !_classes.TryAdd(name, _schemas.Count)) throw Bad("Ambiguous or oversized schema");

        _schemas.Add(new(name, version, fields.ToArray(), _schemas[parent].Name));
    }

    private Node ReadNode(int type)
    {
        Charge(1);

        if (++_depth > 32 || type <= 0 || type >= _schemas.Count) throw Bad("Invalid or deeply nested type");

        Schema schema = _schemas[type];
        ReadOnlySpan<byte> bitmap = Take((schema.Fields.Length + 7) / 8);
        Dictionary<string, object?> fields = new(StringComparer.Ordinal);

        for (int i = 0; i < schema.Fields.Length; ++i)
            if ((bitmap[i / 8] & (1 << (i % 8))) != 0)
                fields.Add(schema.Fields[i].Name, ReadField(schema.Fields[i]));
        --_depth;

        return new(schema.Name, fields);
    }

    private object? ReadField(Field field)
    {
        if ((field.Type & 48) == 0) return ReadScalar(field, 4);

        int countOffset = _at;
        int count = (field.Type & 16) != 0 ? Count(data.Length) : field.Tuple;
        int countEnd = _at;
        Sequence result = ReadArray(field, count);

        return field.Type is 17 or 18
            ? result with { CountOffset = countOffset, CountEndOffset = countEnd, EndOffset = _at } : result;
    }

    private Sequence ReadArray(Field field, int count, bool retainValues = false)
    {
        if (++_depth > 32) throw Bad("Array nesting budget exceeded", AnimationRejectionKind.LimitExceeded);

        int kind = field.Type & 15;
        object?[]? values = null;
        long[]? integers = null;
        int dataOffset = -1;
        int elementBytes = 1;

        if (retainValues && kind is >= 1 and <= 7)
        {
            if (count > 32768) throw Bad("Column value budget exceeded", AnimationRejectionKind.LimitExceeded);

            Charge(count);
            values = new object?[count];
        }
        if (kind == 1)
        {
            dataOffset = _at;
            Take(count);

            if (values != null)
                for (int i = 0; i < count; ++i) values[i] = data.Span[dataOffset + i];
        }
        else if (kind is 3 or 4 or 5 or 6 or 7)
        {
            int width = kind switch { 3 => 1, 4 => Count(4), 5 => 8, 6 => 12, _ => 16 };

            if (width == 0 || (long)count * width * 4 > data.Length - _at) throw Bad("Truncated float array");

            dataOffset = _at;
            elementBytes = width * 4;
            Take(count * width * 4);

            if (values != null)
            {
                for (int i = 0; i < count; ++i)
                {
                    int offset = dataOffset + i * elementBytes;

                    if (kind == 3) values[i] = BinaryPrimitives.ReadSingleLittleEndian(data.Span.Slice(offset, 4));
                    else values[i] = new Sequence(1, null, DataOffset: offset, ElementBytes: elementBytes);
                }
            }
        }
        else if (kind == 9)
        {
            if (count > 32768) throw Bad("Struct array budget exceeded", AnimationRejectionKind.LimitExceeded);

            Charge(count);
            int type = field.Class.Length == 0 ? Count(_schemas.Count - 1) : FindClass(field.Class);

            if (type == 0) throw Bad("Missing struct array type");

            Schema schema = _schemas[type];
            ReadOnlySpan<byte> bitmap = Take((schema.Fields.Length + 7) / 8);
            values = new object?[count];

            for (int i = 0; i < count; ++i) values[i] = new Node(schema.Name, new(StringComparer.Ordinal));

            for (int member = 0; member < schema.Fields.Length; ++member)
            {
                if ((bitmap[member / 8] & (1 << (member % 8))) == 0) continue;

                Field column = schema.Fields[member];

                if ((column.Type & 48) != 0)
                {
                    for (int i = 0; i < count; ++i)
                        ((Node)values[i]!).Fields.Add(column.Name, ReadField(column));
                }
                else
                {
                    Sequence decoded = ReadArray(column, count, retainValues: true);

                    for (int i = 0; i < count; ++i)
                        ((Node)values[i]!).Fields.Add(column.Name, decoded.Values?[i]);
                }
            }
        }
        else
        {
            if (kind == 2 && Count(8) != 4) throw Bad("Unsupported integer array width", AnimationRejectionKind.Unsupported);

            if (kind == 2 && count > 0 && field.Name is "intData" or "intArrayOffsets" or "floatArrayOffsets" or "blockOffsets" or "floatBlockOffsets")
            {
                Charge(count);
                integers = new long[count];
            }
            if (kind is 8 or 10)
            {
                if (count > 32768) throw Bad("Reference array budget exceeded", AnimationRejectionKind.LimitExceeded);

                Charge(count);
                values = new object?[count];
            }

            if (count > data.Length - _at) throw Bad("Truncated value array");

            for (int i = 0; i < count; ++i)
            {
                if (kind == 2)
                {
                    int integer = Number32();

                    if (values != null) values[i] = (long)integer;

                    if (integers != null) integers[i] = integer;
                }
                else
                {
                    object? value = ReadScalar(field, 4);

                    if (values != null) values[i] = value;
                }
            }
        }

        --_depth;
        return new(count, values, integers, dataOffset, ElementBytes: elementBytes);
    }

    private int Number32()
    {
        Charge(1);
        int start = _at;
        long value = Number();

        if (_at - start > 5) throw Bad("Integer array encoding exceeds researched 32-bit profile", AnimationRejectionKind.Unsupported);

        return unchecked((int)value);
    }

    private object? ReadScalar(Field field, int vectorWidth)
    {
        Charge(1);

        switch (field.Type & 15)
        {
            case 1: return Take(1)[0];
            case 2: return Number();
            case 3: return BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            case 4: Take(vectorWidth * 4); return null;
            case 5: Take(32); return null;
            case 6: Take(48); return null;
            case 7: Take(64); return null;
            case 8: return new Reference(Count(32767));
            case 9: return ReadNode(field.Class.Length == 0 ? Count(_schemas.Count - 1) : FindClass(field.Class));
            case 10: return Text();
            default: throw Bad("Unknown scalar type");
        }
    }

    private void CheckReferences(Node node)
    {
        foreach (object? value in node.Fields.Values) Check(value);

        void Check(object? value)
        {
            if (value is Reference reference && reference.Id >= _objects.Count) throw Bad("Unresolved object reference");

            if (value is Node nested) CheckReferences(nested);

            if (value is Sequence { Values: not null } sequence)
                foreach (object? item in sequence.Values) Check(item);
        }
    }

    private int FindClass(string name)
        => _classes.TryGetValue(name, out int index) ? index : throw Bad("Unknown struct class");

    private void Charge(int count)
    {
        if (count > 2_000_000 - _work) throw Bad("Value budget exceeded", AnimationRejectionKind.LimitExceeded);

        _work += count;
    }

    private int Count(int maximum)
    {
        long value = Number();

        return value >= 0 && value <= maximum ? (int)value : throw Bad($"Count or index {value} outside 0..{maximum}");
    }

    private long Number()
    {
        byte part = Take(1)[0];
        bool negative = (part & 1) != 0;
        ulong value = (ulong)((part & 126) >> 1);
        int shift = 6;

        while ((part & 128) != 0)
        {
            if (shift > 62) throw Bad("Variable integer overflow");

            part = Take(1)[0];
            ulong bits = (ulong)(part & 127);

            if (bits > (ulong.MaxValue >> shift)) throw Bad("Variable integer overflow");

            value |= bits << shift;
            shift += 7;
        }

        if (value > long.MaxValue) throw Bad("Variable integer outside signed range");

        return negative ? -(long)value : (long)value;
    }

    private string Text()
    {
        long length = Number();

        if (length <= 0)
            return -length < _strings.Count ? _strings[(int)-length] : throw Bad("Invalid string reference");

        if (length > 4096 || _strings.Count >= 32768) throw Bad("String budget exceeded", AnimationRejectionKind.LimitExceeded);

        string text = Encoding.UTF8.GetString(Take((int)length));
        _strings.Add(text);

        return text;
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > data.Length - _at) throw Bad("Truncated tagfile");

        ReadOnlySpan<byte> result = data.Span.Slice(_at, count);
        _at += count;

        return result;
    }

    private InvalidDataException Bad(string reason, AnimationRejectionKind kind = AnimationRejectionKind.Malformed)
    {
        _failureKind = kind;

        return new($"{reason} at HKX offset {_at}");
    }
}


