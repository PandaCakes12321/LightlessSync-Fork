using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Container.String;
using FFXIVClientStructs.Havok.Common.Base.Types;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Services.Animation;

internal sealed unsafe class PapAnimationReplacement : IDisposable
{
    private readonly hkaAnimationContainer* _container;
    private readonly hkArray<hkRefPtr<hkaAnimation>> _originalAnimations;
    private readonly Dictionary<nint, (nint Animation, hkStringPtr SkeletonName)> _originalBindings = [];
    private readonly HashSet<nint> _sources = [];
    private readonly HashSet<nint> _replaced = [];

    internal PapAnimationReplacement(hkaAnimationContainer* container)
    {
        _container = container;
        _originalAnimations = container->Animations;
        for (int i = 0; i < container->Animations.Length; ++i)
            _sources.Add((nint)container->Animations[i].ptr);
        for (int i = 0; i < container->Bindings.Length; ++i)
        {
            hkaAnimationBinding* binding = container->Bindings[i].ptr;
            if (binding != null)
                _originalBindings.TryAdd((nint)binding, ((nint)binding->Animation.ptr, binding->OriginalSkeletonName));
        }
    }

    internal bool TryReplace(hkaAnimationBinding* binding, hkaAnimation* replacement, out string reason)
    {
        reason = string.Empty;
        if (replacement == null || !_originalBindings.TryGetValue((nint)binding, out var original)
            || original.Animation == 0 || !_sources.Contains(original.Animation))
        {
            reason = "Binding animation pointer was not present in the animation container";
            return false;
        }
        _replaced.Add(original.Animation);
        binding->Animation.ptr = replacement;
        return true;
    }

    internal void RenameSkeleton(hkaAnimationBinding* binding, string name, PapRebuildAllocations allocations)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name + '\0');
        nint buffer = allocations.Allocate(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        binding->OriginalSkeletonName = new() { StringAndFlag = (byte*)buffer };
    }

    internal void Apply(PapRebuildAllocations allocations)
    {
        if (_replaced.Count == 0)
            return;

        List<nint> animations = new(_originalAnimations.Length);
        HashSet<nint> listed = [];
        for (int i = 0; i < _originalAnimations.Length; ++i)
        {
            nint source = (nint)_originalAnimations[i].ptr;
            hkaAnimationBinding* binding = i < _container->Bindings.Length ? _container->Bindings[i].ptr : null;
            if (_replaced.Contains(source) && binding != null
                && _originalBindings[(nint)binding].Animation == source)
                source = (nint)binding->Animation.ptr;
            animations.Add(source);
            listed.Add(source);
        }
        foreach (var (binding, original) in _originalBindings)
        {
            nint output = (nint)((hkaAnimationBinding*)binding)->Animation.ptr;
            if (_replaced.Contains(original.Animation) && listed.Add(output))
                animations.Add(output);
        }

        hkRefPtr<hkaAnimation>* data = (hkRefPtr<hkaAnimation>*)allocations.Allocate(
            checked(animations.Count * sizeof(hkRefPtr<hkaAnimation>)));
        for (int i = 0; i < animations.Count; ++i)
            data[i].ptr = (hkaAnimation*)animations[i];
        _container->Animations = new()
        {
            Data = data,
            Length = animations.Count,
            CapacityAndFlags = animations.Count | unchecked((int)hkArray<hkRefPtr<hkaAnimation>>.hkArrayFlags.DontDeallocate),
        };
    }

    public void Dispose()
    {
        foreach (var (binding, original) in _originalBindings)
        {
            ((hkaAnimationBinding*)binding)->Animation.ptr = (hkaAnimation*)original.Animation;
            ((hkaAnimationBinding*)binding)->OriginalSkeletonName = original.SkeletonName;
        }
        _container->Animations = _originalAnimations;
    }
}
