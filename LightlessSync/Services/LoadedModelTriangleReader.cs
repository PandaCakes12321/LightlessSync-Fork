using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using LightlessSync.FileFormats;
using LightlessSync.PlayerData.Pairs;
using System.Buffers;
using System.Text;

namespace LightlessSync.Services
{
    internal sealed class LoadedModelTriangleReader
    {
        private readonly List<ModelSample> _models = [];
        private int _modelIndex;
        private PairTriangleMetrics? _counts;

        private readonly record struct ModelState(nint Model, nint Resource, nint Data, uint ResourceId,
            ulong Length, ulong NameLength, nint DrawObject);
        private readonly record struct ModelSample(ModelState State, uint Mask, string Path, ModelTriangleData? Data,
            ModelTriangleSource? Source, PairTriangleMetrics? Counts);

        internal void Reset()
        {
            _models.Clear();
            _counts = null;
        }

        internal void UpdateSources(IReadOnlyDictionary<string, ModelTriangleSource> sources)
        {
            for (int index = 0; index < _models.Count; ++index)
            {
                ModelSample sample = _models[index];
                ModelTriangleSource? source = sources.TryGetValue(sample.Path, out ModelTriangleSource value) ? value : null;
                if (sample.Source != source)
                    _models[index] = sample with { Source = source, Counts = CountModel(sample.Data, source, sample.Mask) };
            }
        }

        internal unsafe bool TryRead(CharacterBase* character, IReadOnlyDictionary<string, ModelTriangleSource> sources,
            LoadedModelTriangleMetadata metadata, out PairTriangleMetrics? counts)
        {
            counts = null;
            _modelIndex = 0;
            long active = 0;
            long? original = 0;
            if (!TryAddModels(character, sources, metadata, ref active, ref original))
                return false;

            int children = 0;
            foreach (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* child in character->DrawObject.Object.ChildObjects)
            {
                if (++children > 64)
                    return false;

                if (child->GetObjectType() != ObjectType.CharacterBase)
                    continue;

                CharacterBase* attached = (CharacterBase*)child;
                if (attached->GetModelType() == CharacterBase.ModelType.Weapon
                    && !TryAddModels(attached, sources, metadata, ref active, ref original))
                    return false;
            }

            if (_modelIndex < _models.Count)
                _models.RemoveRange(_modelIndex, _models.Count - _modelIndex);

            if (_counts == null || _counts.Active != active || _counts.BeforeDecimation != original)
                _counts = new PairTriangleMetrics(active, original);

            counts = _counts;
            return true;
        }

        internal static string NormalizePath(string path)
        {
            // penumbra resource names can carry collection data as |data|path
            if (path.StartsWith('|'))
            {
                int separator = path.IndexOf('|', 1);
                if (separator < 0)
                    return string.Empty;

                path = path[(separator + 1)..];
            }

            return path.Replace('\\', '/');
        }

        private unsafe bool TryAddModels(CharacterBase* character, IReadOnlyDictionary<string, ModelTriangleSource> sources,
            LoadedModelTriangleMetadata metadata, ref long active, ref long? original)
        {
            if (character->SlotCount is < 0 or > 64 || (character->SlotCount > 0 && character->Models == null))
                return false;

            for (int slot = 0; slot < character->SlotCount; ++slot)
            {
                FFXIVClientStructs.FFXIV.Client.Graphics.Render.Model* model = character->Models[slot];
                if (model == null)
                    continue;

                ModelResourceHandle* resource = model->ModelResourceHandle;
                if (resource == null)
                    return false;

                if (resource->FileName.Length is 0 or > 4096)
                    return false;

                ulong length = resource->GetLength();
                ModelState state = new((nint)model, (nint)resource, (nint)resource->ModelData, resource->Id,
                    length, resource->FileName.Length, (nint)character);
                uint mask = model->EnabledAttributeIndexMask;
                ModelSample sample;
                if (_modelIndex < _models.Count && _models[_modelIndex].State == state
                    && _models[_modelIndex].Counts is not null)
                {
                    sample = _models[_modelIndex];
                    if (sample.Mask != mask)
                    {
                        sample = sample with { Mask = mask, Counts = CountModel(sample.Data, sample.Source, mask) };
                        _models[_modelIndex] = sample;
                    }
                }
                else
                {
                    sample = ReadModel(resource, sources, metadata, state, mask);
                    if (_modelIndex < _models.Count)
                        _models[_modelIndex] = sample;
                    else
                        _models.Add(sample);
                }

                ++_modelIndex;
                PairTriangleMetrics? modelCounts = sample.Counts;
                if (modelCounts == null)
                    return false;

                active += modelCounts.Active;
                original += modelCounts.BeforeDecimation;
            }

            return true;
        }

        private static unsafe ModelSample ReadModel(ModelResourceHandle* resource,
            IReadOnlyDictionary<string, ModelTriangleSource> sources, LoadedModelTriangleMetadata metadata, ModelState state, uint mask)
        {
            string path = NormalizePath(Encoding.UTF8.GetString(resource->FileName.AsSpan()));
            if (!sources.TryGetValue(path, out ModelTriangleSource source))
                return new ModelSample(state, mask, path, null, null, PairTriangleMetrics.Empty);

            metadata.TryRead(state.Resource, state.Data, state.ResourceId, state.Length, out ModelTriangleData? data);

            return new ModelSample(state, mask, path, data, source, CountModel(data, source, mask));
        }

        private static PairTriangleMetrics? CountModel(ModelTriangleData? data, ModelTriangleSource? source, uint mask)
        {
            if (source is null)
                return PairTriangleMetrics.Empty;
            if (data is null)
                return null;

            long active = data.CountActive(mask);
            long? original = source.Value.IsOriginal ? active
                : source.Value.Original is { } baseline && baseline.HasSameAttributes(data) ? baseline.CountActive(mask)
                : null;
            return new PairTriangleMetrics(active, original >= active ? original : null);
        }
    }

    internal sealed class LoadedModelTriangleMetadata : IDisposable
    {
        private const int MaxEntries = 256;
        private const int MaxMetadataBytes = 16 * 1024 * 1024;
        private const int MaxMetadataSampleBytes = MaxMetadataBytes / MaxEntries;

        private readonly Dictionary<(nint Resource, nint Data, uint Id, ulong Length), MetadataSample?> _samples = [];
        private int _metadataBytes;

        private readonly record struct MetadataSample(byte[] Bytes, int Length, ModelTriangleData Data);

        internal void Clear()
        {
            foreach (MetadataSample? sample in _samples.Values)
            {
                if (sample.HasValue)
                    ArrayPool<byte>.Shared.Return(sample.Value.Bytes);
            }

            _samples.Clear();
            _metadataBytes = 0;
        }

        public void Dispose()
        {
            Clear();
        }

        internal unsafe bool TryRead(nint resource, nint data, uint id, ulong length, out ModelTriangleData? result)
        {
            result = null;

            if (data == nint.Zero || length is 0 or > int.MaxValue)
                return false;

            ReadOnlySpan<byte> runtime = new((void*)data, (int)length);
            (nint Resource, nint Data, uint Id, ulong Length) key = (resource, data, id, length);

            if (!_samples.TryGetValue(key, out MetadataSample? cached))
            {
                bool parsed = ModelTriangleReader.TryReadRuntime(runtime, out result);
                if (parsed && _samples.Count < MaxEntries)
                    _samples.Add(key, null);
                return parsed;
            }

            if (cached is MetadataSample sample)
            {
                if (runtime[..sample.Length].SequenceEqual(sample.Bytes.AsSpan(0, sample.Length)))
                {
                    result = sample.Data;
                    return true;
                }

                _samples[key] = null;
                _metadataBytes -= sample.Bytes.Length;
                ArrayPool<byte>.Shared.Return(sample.Bytes);
            }

            if (_metadataBytes >= MaxMetadataBytes)
                return ModelTriangleReader.TryReadRuntime(runtime, out result);

            if (!ModelTriangleReader.TryGetRuntimeMetadataLength(runtime, out int metadataLength))
                return false;

            if (metadataLength > MaxMetadataSampleBytes || metadataLength > MaxMetadataBytes - _metadataBytes)
                return ModelTriangleReader.TryReadRuntime(runtime, out result);

            byte[] bytes = ArrayPool<byte>.Shared.Rent(metadataLength);
            bool retained = false;
            try
            {
                if (bytes.Length > MaxMetadataSampleBytes || bytes.Length > MaxMetadataBytes - _metadataBytes)
                    return ModelTriangleReader.TryReadRuntime(runtime, out result);

                runtime[..metadataLength].CopyTo(bytes);
                if (!ModelTriangleReader.TryReadRuntime(bytes.AsSpan(0, metadataLength), out result))
                    return false;

                _samples[key] = new MetadataSample(bytes, metadataLength, result!);
                _metadataBytes += bytes.Length;
                retained = true;
                return true;
            }
            finally
            {
                if (!retained)
                    ArrayPool<byte>.Shared.Return(bytes);
            }
        }
    }

    internal readonly record struct ModelTriangleSource(bool IsOriginal, ModelTriangleData? Original);
}
